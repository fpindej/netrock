using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Reads and writes completed exchanges only. A single-tenant user owns the entire conversation.
/// The encrypted data authenticates its owner and location, including the approved destination.
/// A workspace request goes to <see cref="WorkspaceAssistantHistoryService"/>, which keeps history per membership;
/// every other scope is unavailable. No question, answer or title is written to application logs or audit events.
/// </summary>
internal sealed class AssistantHistoryService(
    MyProjectDbContext db,
    IUserContext user,
    ITenantContext tenant,
    IAssistantSettingsService settings,
    IOptions<AssistantHistoryOptions> history,
    IOptions<AssistantOptions> options,
    [FromKeyedServices("AssistantHistory")] ISecretEncryptionService encryption,
    TimeProvider clock,
    WorkspaceAssistantHistoryService? workspace = null) : IAssistantHistoryService
{
    internal const int MaxConversations = 50;
    internal const int MaxTurns = 50;
    internal const int MaxContextTurns = 6;
    internal const int MaxContextCharacters = 12_000;
    private const int MaxTitleLength = 100;

    private readonly AssistantHistoryCodec _codec = new(encryption);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private DateTime Cutoff => Now.AddDays(-history.Value.RetentionDays);

    private async Task<Result<Guid>> OwnerAsync(CancellationToken ct)
    {
        if (tenant.Current.Kind != TenantScopeKind.SingleTenant || user.UserId is not Guid owner || owner == Guid.Empty)
        {
            return Unavailable<Guid>();
        }

        if (!user.HasPermission(AppPermissions.Assistant.Use) || !user.HasPermission(AppPermissions.Assistant.History))
        {
            return Result<Guid>.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
        }

        return history.Value.Enabled && (await settings.GetStatusAsync(ct)).IsAvailable
            ? Result<Guid>.Success(owner)
            : Unavailable<Guid>();
    }

    private IQueryable<AssistantConversation> Owned(Guid owner) =>
        db.Set<AssistantConversation>().AsNoTracking().Where(x => x.UserId == owner && x.UpdatedAt > Cutoff);

    private string Seal<T>(AssistantConversation row, T value, int sequence = 0) =>
        _codec.SealLegacy(row.UserId, row.Id, sequence, value);

    private T? Open<T>(AssistantConversation row, string ciphertext, int sequence = 0) where T : class =>
        _codec.OpenLegacy<T>(row.UserId, row.Id, sequence, ciphertext);

    private AssistantHistoryLegacyMetadata? ReadMetadata(AssistantConversation row)
    {
        var metadata = Open<AssistantHistoryLegacyMetadata>(row, row.EncryptedMetadata);
        if (metadata?.Content is { } content && content.TurnCount != row.TurnCount)
        {
            return null;
        }
        // An empty chat has no provider binding. Never let replaying that title reset an
        // existing chat's destination and expose earlier messages to a different provider.
        return (metadata?.Target is null) == (row.TurnCount == 0) ? metadata : null;
    }

    private static AssistantConversationSummary Summary(AssistantConversation row, AssistantHistoryLegacyMetadata metadata) =>
        new(row.Id, metadata.Title, row.UpdatedAt, row.TurnCount, metadata.Target?.Provider, metadata.Target?.Model, metadata.Target?.Personal ?? false);

    private bool IsWorkspace => tenant.Current.Kind == TenantScopeKind.Tenant;

    public async Task<Result<AssistantHistoryList>> ListAsync(CancellationToken ct)
    {
        if (IsWorkspace)
        {
            return workspace is { } scoped ? await scoped.ListAsync(ct) : Unavailable<AssistantHistoryList>();
        }

        var owner = await OwnerAsync(ct);
        if (!owner.IsSuccess)
        {
            return Denied<AssistantHistoryList>(owner);
        }

        var rows = await Owned(owner.Value).OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id).Take(MaxConversations).ToListAsync(ct);
        var conversations = new List<AssistantConversationSummary>(rows.Count);
        foreach (var row in rows)
        {
            // Keep unreadable rows deletable by the owner without exposing a broken title.
            var metadata = ReadMetadata(row) ?? new AssistantHistoryLegacyMetadata(string.Empty, null);
            conversations.Add(Summary(row, metadata));
        }

        return Result<AssistantHistoryList>.Success(new(history.Value.RetentionDays, conversations));
    }

    public async Task<Result<AssistantConversationOutput>> CreateAsync(CancellationToken ct)
    {
        if (IsWorkspace)
        {
            return workspace is { } scoped ? await scoped.CreateAsync(ct) : Unavailable<AssistantConversationOutput>();
        }

        var owner = await OwnerAsync(ct);
        if (!owner.IsSuccess)
        {
            return Denied<AssistantConversationOutput>(owner);
        }

        var rows = await db.Set<AssistantConversation>().AsNoTracking().Where(x => x.UserId == owner.Value).ToListAsync(ct);
        var cutoff = Cutoff;
        var slots = rows.Where(x => x.UpdatedAt > cutoff).Select(x => x.Slot).ToHashSet();
        if (slots.Count >= MaxConversations)
        {
            return Result<AssistantConversationOutput>.Failure(ErrorMessages.Assistant.HistoryLimit);
        }

        var row = new AssistantConversation
        {
            Id = Guid.NewGuid(),
            UserId = owner.Value,
            Slot = Enumerable.Range(0, MaxConversations).First(x => !slots.Contains(x)),
            UpdatedAt = Now,
            Revision = Guid.NewGuid(),
            EncryptedMetadata = string.Empty
        };
        var metadata = new AssistantHistoryLegacyMetadata(string.Empty, null);
        row.EncryptedMetadata = Seal(row, metadata);
        db.RemoveRange(rows.Where(x => x.UpdatedAt <= cutoff));
        db.Add(row);
        var saved = await SaveAsync(ct);
        return saved.IsSuccess
            ? Result<AssistantConversationOutput>.Success(new(Summary(row, metadata), []))
            : Conflict<AssistantConversationOutput>();
    }

    public async Task<Result<AssistantConversationOutput>> GetAsync(Guid id, CancellationToken ct)
    {
        if (IsWorkspace)
        {
            return workspace is { } scoped ? await scoped.GetAsync(id, ct) : Unavailable<AssistantConversationOutput>();
        }

        var owner = await OwnerAsync(ct);
        if (!owner.IsSuccess)
        {
            return Denied<AssistantConversationOutput>(owner);
        }

        var row = await Owned(owner.Value).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (row is null || ReadMetadata(row) is not { } metadata)
        {
            return Unavailable<AssistantConversationOutput>();
        }

        var turns = await ReadTurnsAsync(row, forPrompt: false, ct);
        return turns is null
            ? Unavailable<AssistantConversationOutput>()
            : Result<AssistantConversationOutput>.Success(new(Summary(row, metadata), turns));
    }

    public async Task<Result> DeleteAsync(Guid id, CancellationToken ct)
    {
        if (IsWorkspace)
        {
            return workspace is { } scoped ? await scoped.DeleteAsync(id, ct) : Unavailable();
        }

        var owner = await OwnerAsync(ct);
        if (!owner.IsSuccess)
        {
            return owner;
        }

        var row = await Owned(owner.Value).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
        {
            return Unavailable();
        }
        db.Remove(row);
        return await SaveAsync(ct);
    }

    public async Task<Result> RenameAsync(Guid id, string title, CancellationToken ct)
    {
        if (IsWorkspace)
        {
            return workspace is { } scoped ? await scoped.RenameAsync(id, title, ct) : Unavailable();
        }

        var owner = await OwnerAsync(ct);
        if (!owner.IsSuccess)
        {
            return owner;
        }

        var row = await Owned(owner.Value).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (row is null || ReadMetadata(row) is not { } metadata)
        {
            return Unavailable();
        }
        db.Attach(row);
        row.EncryptedMetadata = Seal(row, metadata with
        {
            Title = title.Trim(),
            Content = metadata.Content ?? new AssistantHistoryContentVersion(row.Revision, row.TurnCount)
        });
        row.Revision = Guid.NewGuid();
        return await SaveAsync(ct);
    }

    private AssistantHistoryDestination? Resolve(string provider, string model, bool personal) =>
        options.Value.Catalog().TryGetValue(provider, out var destination) && destination.Models.Contains(model)
            ? new AssistantHistoryDestination(provider, model, destination.BaseUrl, destination.Protocol, personal)
            : null;

    public async Task<Result<AssistantHistoryContext>> PrepareAsync(Guid id, string provider, string model, bool personal, CancellationToken ct)
    {
        if (IsWorkspace)
        {
            return workspace is { } scoped
                ? await scoped.PrepareAsync(id, provider, model, personal, ct)
                : Unavailable<AssistantHistoryContext>();
        }

        var owner = await OwnerAsync(ct);
        if (!owner.IsSuccess)
        {
            return Denied<AssistantHistoryContext>(owner);
        }

        var row = await Owned(owner.Value).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (row is null || ReadMetadata(row) is not { } metadata)
        {
            return Unavailable<AssistantHistoryContext>();
        }
        var target = Resolve(provider, model, personal);
        if (target is null || (metadata.Target is not null && metadata.Target != target))
        {
            return Conflict<AssistantHistoryContext>();
        }
        if (row.TurnCount >= MaxTurns)
        {
            return Result<AssistantHistoryContext>.Failure(ErrorMessages.Assistant.HistoryLimit);
        }

        var turns = await ReadTurnsAsync(row, forPrompt: true, ct);
        return turns is null
            ? Unavailable<AssistantHistoryContext>()
            : Result<AssistantHistoryContext>.Success(new(row.Id, owner.Value,
                metadata.Content?.Revision ?? row.Revision, provider, model, personal, turns));
    }

    private async Task<List<AssistantHistoryTurn>?> ReadTurnsAsync(AssistantConversation row, bool forPrompt, CancellationToken ct)
    {
        var limit = forPrompt ? MaxContextTurns : MaxTurns;
        var exchanges = await db.Set<AssistantExchange>().AsNoTracking()
            .Where(x => x.ConversationId == row.Id && x.Sequence <= row.TurnCount)
            .OrderByDescending(x => x.Sequence).Take(limit).ToListAsync(ct);
        if (exchanges.Count != Math.Min(row.TurnCount, limit))
        {
            return null;
        }

        var turns = new List<AssistantHistoryTurn>(exchanges.Count);
        var remaining = MaxContextCharacters;
        foreach (var exchange in exchanges)
        {
            if (exchange.Sequence != row.TurnCount - turns.Count
                || Open<AssistantHistoryTurn>(row, exchange.EncryptedTurn, exchange.Sequence) is not { } turn)
            {
                return null;
            }

            remaining -= turn.Question.Length + turn.Answer.Length;
            if (forPrompt && remaining < 0)
            {
                break;
            }
            turns.Add(turn);
        }

        turns.Reverse();
        return turns;
    }

    public Task<Result> AppendAsync(AssistantHistoryContext context, string question, AssistantAnswerOutput output, CancellationToken ct) =>
        IsWorkspace
            ? workspace?.AppendAsync(context, question, output, ct) ?? Task.FromResult(Unavailable())
            : AppendAsync(context, question, output, retryRename: true, ct);

    private async Task<Result> AppendAsync(AssistantHistoryContext context, string question, AssistantAnswerOutput output,
        bool retryRename, CancellationToken ct)
    {
        var owner = await OwnerAsync(ct);
        if (!owner.IsSuccess)
        {
            return owner;
        }
        if (owner.Value != context.OwnerId)
        {
            return Unavailable();
        }

        var row = await Owned(owner.Value).SingleOrDefaultAsync(x => x.Id == context.Id, ct);
        var target = Resolve(context.Provider, context.Model, context.Personal);
        if (row is null || row.TurnCount >= MaxTurns || ReadMetadata(row) is not { } metadata
            || (metadata.Content?.Revision ?? row.Revision) != context.Revision || target is null
            || (metadata.Target is not null && metadata.Target != target))
        {
            return Conflict();
        }

        var title = metadata.Title.Length == 0 ? TitleFrom(question) : metadata.Title;

        db.Attach(row);
        row.EncryptedMetadata = Seal(row, new AssistantHistoryLegacyMetadata(title, target));
        row.Revision = Guid.NewGuid();
        row.UpdatedAt = Now;
        row.TurnCount++;
        var turn = new AssistantHistoryTurn(question, output.Answer, output.Model, output.Provider, row.UpdatedAt);
        db.Add(new AssistantExchange
        {
            ConversationId = row.Id,
            Sequence = row.TurnCount,
            EncryptedTurn = Seal(row, turn, row.TurnCount)
        });
        // A rename can also win between the read and the write. Reload once, validating the
        // original snapshot again. A competing turn or deletion must still conflict.
        var saved = await SaveAsync(ct);
        return retryRename && saved.ErrorType == ErrorType.Conflict
            ? await AppendAsync(context, question, output, retryRename: false, ct)
            : saved;
    }

    /// <summary>The first question with whitespace collapsed, cut to the title limit without splitting a surrogate pair.</summary>
    internal static string TitleFrom(string question)
    {
        var title = string.Join(' ', question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return title.Length <= MaxTitleLength ? title
            : title[..(char.IsHighSurrogate(title[MaxTitleLength - 1]) ? MaxTitleLength - 1 : MaxTitleLength)];
    }

    private async Task<Result> SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return Result.Success();
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
            ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation })
        {
            return Conflict();
        }
        finally
        {
            foreach (var entry in db.ChangeTracker.Entries().Where(e => e.Entity is AssistantConversation or AssistantExchange).ToArray())
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    private static Result Unavailable() => Result.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
    private static Result Conflict() => Result.Failure(ErrorMessages.Assistant.HistoryConflict, ErrorType.Conflict);
    private static Result<T> Denied<T>(Result<Guid> owner) => Result<T>.Failure(owner.Error!, owner.ErrorType!.Value);
    private static Result<T> Unavailable<T>() => Result<T>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
    private static Result<T> Conflict<T>() => Result<T>.Failure(ErrorMessages.Assistant.HistoryConflict, ErrorType.Conflict);
}
