using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Private assistant history of one workspace membership; every other scope is unavailable. Every call rereads the
/// session, membership, grants and both history switches through
/// <see cref="WorkspaceAssistantAccess"/>, then opens exactly that membership's rows with
/// <see cref="DirectoryTransaction.BindHistoryMembershipAsync"/>. Reads use a read-only snapshot; writes are
/// set-based statements in the locked member-data transaction, never <c>SaveChanges</c>, and repeat whole on a
/// transient failure. Every query also names the workspace, membership and retention cutoff, so row security is a
/// second line, not the only one.
/// <para>
/// The ciphertexts authenticate workspace, membership, account, conversation and position, and the metadata also the
/// row revision, so nothing can be moved between members, workspaces, conversations or turns, or rolled back.
/// No question, answer or title is written to application logs or audit events.
/// </para>
/// </summary>
internal sealed class WorkspaceAssistantHistoryService(
    MyProjectDbContext db,
    WorkspaceAssistantAccess access,
    IOptions<AssistantHistoryOptions> history,
    IOptions<AssistantOptions> options,
    [FromKeyedServices("AssistantHistory")] ISecretEncryptionService encryption,
    TimeProvider clock) : IAssistantHistoryService
{
    /// <summary>Most unexpired conversations one membership may keep.</summary>
    internal const int MaxConversations = 50;
    /// <summary>Most completed turns in one conversation.</summary>
    internal const int MaxTurns = 50;
    /// <summary>Most earlier turns sent to the provider as context.</summary>
    internal const int MaxContextTurns = 6;
    /// <summary>Most characters of earlier turns sent to the provider as context.</summary>
    internal const int MaxContextCharacters = 12_000;
    private const int MaxTitleLength = 100;

    private readonly AssistantHistoryCodec _codec = new(encryption);

    /// <summary>The first question with whitespace collapsed, cut to the title limit without splitting a surrogate pair.</summary>
    internal static string TitleFrom(string question)
    {
        var title = string.Join(' ', question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return title.Length <= MaxTitleLength ? title
            : title[..(char.IsHighSurrogate(title[MaxTitleLength - 1]) ? MaxTitleLength - 1 : MaxTitleLength)];
    }

    private sealed record Loaded(WorkspaceConversation Row, WorkspaceHistoryBinding Binding, WorkspaceHistoryMetadata Metadata);

    /// <inheritdoc />
    public Task<Result<AssistantHistoryList>> ListAsync(CancellationToken ct) =>
        ReadAsync(async (grant, cutoff, token) =>
        {
            var rows = await Live(grant, cutoff).OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id)
                .Take(MaxConversations).ToListAsync(token);
            // Keep unreadable rows deletable by the member without exposing a broken title.
            var conversations = rows.Select(row => Summary(row, Open(grant, row)?.Metadata
                ?? new WorkspaceHistoryMetadata(string.Empty, null, Guid.Empty, row.TurnCount))).ToList();
            return Result<AssistantHistoryList>.Success(new(history.Value.RetentionDays, conversations));
        }, ct);

    /// <inheritdoc />
    public Task<Result<AssistantConversationOutput>> CreateAsync(CancellationToken ct) =>
        WriteAsync(async (grant, now, token) =>
        {
            // Expired conversations of this membership leave first, so their slots count as free.
            var cutoff = Cutoff(now);
            await Scoped(grant).Where(x => x.UpdatedAt <= cutoff).ExecuteDeleteAsync(token);
            var slots = (await Scoped(grant).Select(x => x.Slot).ToListAsync(token)).ToHashSet();
            if (slots.Count >= MaxConversations)
            {
                return Result<AssistantConversationOutput>.Failure(ErrorMessages.Assistant.HistoryLimit);
            }

            var id = Guid.NewGuid();
            var revision = Guid.NewGuid();
            var slot = Enumerable.Range(0, MaxConversations).First(x => !slots.Contains(x));
            var metadata = new WorkspaceHistoryMetadata(string.Empty, null, Guid.NewGuid(), 0);
            var sealedMetadata = _codec.SealWorkspaceMetadata(Binding(grant, id), revision, metadata);
            // A concurrent create can take the same slot. That is a clean conflict, not an aborted transaction.
            var inserted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."WorkspaceConversations"
                    ("TenantId", "Id", "MembershipId", "Slot", "EncryptedMetadata", "UpdatedAt", "TurnCount", "Revision")
                VALUES ({grant.TenantId}, {id}, {grant.MembershipId}, {slot}, {sealedMetadata}, {now}, 0, {revision})
                ON CONFLICT DO NOTHING
                """, token);
            if (inserted != 1)
            {
                return Conflict<AssistantConversationOutput>();
            }

            var row = new WorkspaceConversation
            {
                TenantId = grant.TenantId,
                Id = id,
                MembershipId = grant.MembershipId,
                Slot = slot,
                EncryptedMetadata = sealedMetadata,
                UpdatedAt = now,
                Revision = revision
            };
            return Result<AssistantConversationOutput>.Success(new(Summary(row, metadata), []));
        }, ct);

    /// <inheritdoc />
    public Task<Result<AssistantConversationOutput>> GetAsync(Guid id, CancellationToken ct) =>
        ReadAsync(async (grant, cutoff, token) =>
        {
            if (await LoadAsync(grant, id, cutoff, token) is not { } loaded
                || await ReadTurnsAsync(loaded, forPrompt: false, token) is not { } turns)
            {
                return Unavailable<AssistantConversationOutput>();
            }
            return Result<AssistantConversationOutput>.Success(new(Summary(loaded.Row, loaded.Metadata), turns));
        }, ct);

    /// <inheritdoc />
    public async Task<Result> RenameAsync(Guid id, string title, CancellationToken ct) =>
        await WriteAsync(async (grant, now, token) =>
        {
            await LockAsync(grant, id, token);
            if (await LoadAsync(grant, id, Cutoff(now), token) is not { } loaded)
            {
                return Unavailable<bool>();
            }

            // A rename keeps the content revision, so a question already running in this conversation can still append.
            // It does not extend retention.
            var revision = Guid.NewGuid();
            var sealedMetadata = _codec.SealWorkspaceMetadata(loaded.Binding, revision,
                loaded.Metadata with { Title = title.Trim() });
            return await UpdateAsync(loaded.Row, sealedMetadata, revision, loaded.Row.UpdatedAt, loaded.Row.TurnCount, token)
                ? Result<bool>.Success(true)
                : Conflict<bool>();
        }, ct);

    /// <inheritdoc />
    public async Task<Result> DeleteAsync(Guid id, CancellationToken ct) =>
        await WriteAsync(async (grant, now, token) =>
            await Live(grant, Cutoff(now)).Where(x => x.Id == id).ExecuteDeleteAsync(token) == 1
                ? Result<bool>.Success(true)
                : Unavailable<bool>(), ct);

    /// <inheritdoc />
    public Task<Result<AssistantHistoryContext>> PrepareAsync(Guid id, string provider, string model, bool personal,
        CancellationToken ct) =>
        PrepareAsync(id, provider, model, new AssistantFunding(
            personal ? AssistantFundingSource.Personal : AssistantFundingSource.Platform, null), null, ct);

    /// <inheritdoc />
    public Task<Result<AssistantHistoryContext>> PrepareAsync(Guid id, string provider, string model,
        AssistantFunding funding, Guid? previousCredentialRevision, CancellationToken ct) =>
        ReadAsync(async (grant, cutoff, token) =>
        {
            var personal = funding.Source == AssistantFundingSource.Personal;
            if (!Permits(grant, provider, model, personal) || await LoadAsync(grant, id, cutoff, token) is not { } loaded)
            {
                return Unavailable<AssistantHistoryContext>();
            }
            // A legacy client can continue an explicitly bound chat only on its original payer and key.
            // Pass the sealed revision back to the reservation so an intervening rotation still fails.
            var selected = funding;
            if (funding.Revision is null && loaded.Metadata.Target?.Funding is { } pinned && pinned.Source == funding.Source)
            {
                selected = pinned;
            }
            // As in single-tenant history, a destination outside the catalog or other than the bound one conflicts.
            if (Resolve(provider, model, personal, selected) is not { } target
                || (loaded.Metadata.Target is { } bound ? !bound.Matches(target, previousCredentialRevision)
                    : previousCredentialRevision.HasValue))
            {
                return Conflict<AssistantHistoryContext>();
            }
            if (loaded.Row.TurnCount >= MaxTurns)
            {
                return Result<AssistantHistoryContext>.Failure(ErrorMessages.Assistant.HistoryLimit);
            }

            return await ReadTurnsAsync(loaded, forPrompt: true, token) is { } turns
                ? Result<AssistantHistoryContext>.Success(new(loaded.Row.Id, grant.UserId,
                    loaded.Metadata.ContentRevision, provider, model, personal, turns)
                { Funding = target.Funding, PreviousCredentialRevision = previousCredentialRevision })
                : Unavailable<AssistantHistoryContext>();
        }, ct);

    /// <inheritdoc />
    public async Task<Result> AppendAsync(AssistantHistoryContext context, string question, AssistantAnswerOutput output,
        CancellationToken ct) =>
        await WriteAsync(async (grant, now, token) =>
        {
            // The context pins the account. The workspace and membership come from the live grant, so a context from
            // another workspace or a left membership finds no row.
            if (grant.UserId != context.OwnerId || !Permits(grant, context.Provider, context.Model, context.Personal))
            {
                return Unavailable<bool>();
            }
            if (Resolve(context.Provider, context.Model, context.Personal, context.Legacy ? null : context.Funding) is not { } target
                || (output.Provider is { } answered && answered != context.Provider))
            {
                return Conflict<bool>();
            }

            await LockAsync(grant, context.Id, token);
            if (context.Funding is { } funding && !await grant.FundingIsCurrentAsync(db, context.Provider,
                context.Model, options.Value.Catalog()[context.Provider], funding, token))
            {
                return Unavailable<bool>();
            }

            if (await LoadAsync(grant, context.Id, Cutoff(now), token) is not { } loaded)
            {
                return Conflict<bool>();
            }
            var row = loaded.Row;
            if (row.TurnCount >= MaxTurns || loaded.Metadata.ContentRevision != context.Revision
                || (loaded.Metadata.Target is { } bound ? !bound.Matches(target, context.PreviousCredentialRevision)
                    : context.PreviousCredentialRevision.HasValue))
            {
                return Conflict<bool>();
            }
            // The stored turns must still end exactly where the sealed metadata says.
            if ((await Exchanges(row).MaxAsync(x => (int?)x.Sequence, token) ?? 0) != row.TurnCount)
            {
                return Conflict<bool>();
            }

            var title = loaded.Metadata.Title.Length == 0 ? TitleFrom(question) : loaded.Metadata.Title;
            var sequence = row.TurnCount + 1;
            var revision = Guid.NewGuid();
            var sealedMetadata = _codec.SealWorkspaceMetadata(loaded.Binding, revision,
                new WorkspaceHistoryMetadata(title, target, Guid.NewGuid(), sequence));
            var turn = _codec.SealWorkspaceTurn(loaded.Binding, sequence,
                new AssistantHistoryTurn(question, output.Answer, output.Model, output.Provider, now));
            if (!await UpdateAsync(row, sealedMetadata, revision, now, sequence, token))
            {
                return Conflict<bool>();
            }

            var inserted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."WorkspaceExchanges" ("TenantId", "MembershipId", "ConversationId", "Sequence", "EncryptedTurn")
                VALUES ({grant.TenantId}, {grant.MembershipId}, {row.Id}, {sequence}, {turn})
                ON CONFLICT DO NOTHING
                """, token);
            return inserted == 1 ? Result<bool>.Success(true) : Conflict<bool>();
        }, ct);

    private DateTime Cutoff(DateTime now) => now.AddDays(-history.Value.RetentionDays);

    private static WorkspaceHistoryBinding Binding(WorkspaceAssistantGrant grant, Guid conversationId) =>
        new(grant.TenantId, grant.MembershipId, grant.UserId, conversationId);

    private IQueryable<WorkspaceConversation> Scoped(WorkspaceAssistantGrant grant) =>
        db.Set<WorkspaceConversation>().AsNoTracking()
            .Where(x => x.TenantId == grant.TenantId && x.MembershipId == grant.MembershipId);

    private IQueryable<WorkspaceConversation> Live(WorkspaceAssistantGrant grant, DateTime cutoff) =>
        Scoped(grant).Where(x => x.UpdatedAt > cutoff);

    private IQueryable<WorkspaceExchange> Exchanges(WorkspaceConversation row) =>
        db.Set<WorkspaceExchange>().AsNoTracking().Where(x => x.TenantId == row.TenantId
            && x.MembershipId == row.MembershipId && x.ConversationId == row.Id);

    private Loaded? Open(WorkspaceAssistantGrant grant, WorkspaceConversation row)
    {
        var binding = Binding(grant, row.Id);
        var metadata = _codec.OpenWorkspaceMetadata(binding, row.Revision, row.EncryptedMetadata);
        // An empty chat has no provider binding, and a chat with turns always has one.
        return metadata is not null && metadata.TurnCount == row.TurnCount && metadata.ContentRevision != Guid.Empty
            && (metadata.Target is null) == (row.TurnCount == 0)
                ? new Loaded(row, binding, metadata) : null;
    }

    private async Task<Loaded?> LoadAsync(WorkspaceAssistantGrant grant, Guid id, DateTime cutoff, CancellationToken ct) =>
        await Live(grant, cutoff).SingleOrDefaultAsync(x => x.Id == id, ct) is { } row ? Open(grant, row) : null;

    // Serializes rename, append and delete of one conversation without touching any other row.
    private Task LockAsync(WorkspaceAssistantGrant grant, Guid id, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            SELECT 1 FROM auth."WorkspaceConversations"
            WHERE "TenantId" = {grant.TenantId} AND "MembershipId" = {grant.MembershipId} AND "Id" = {id}
            FOR NO KEY UPDATE
            """, ct);

    private async Task<bool> UpdateAsync(WorkspaceConversation row, string sealedMetadata, Guid revision,
        DateTime updatedAt, int turnCount, CancellationToken ct) =>
        await db.Set<WorkspaceConversation>()
            .Where(x => x.TenantId == row.TenantId && x.MembershipId == row.MembershipId && x.Id == row.Id
                && x.Revision == row.Revision && x.TurnCount == row.TurnCount)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.EncryptedMetadata, sealedMetadata)
                .SetProperty(x => x.Revision, revision)
                .SetProperty(x => x.UpdatedAt, updatedAt)
                .SetProperty(x => x.TurnCount, turnCount), ct) == 1;

    private async Task<List<AssistantHistoryTurn>?> ReadTurnsAsync(Loaded loaded, bool forPrompt, CancellationToken ct)
    {
        var row = loaded.Row;
        var limit = forPrompt ? MaxContextTurns : MaxTurns;
        // No filter on the turn count: a stored turn beyond it means the row was rolled back, and nothing opens.
        var exchanges = await Exchanges(row).OrderByDescending(x => x.Sequence).Take(limit).ToListAsync(ct);
        if (exchanges.Count != Math.Min(row.TurnCount, limit))
        {
            return null;
        }

        var turns = new List<AssistantHistoryTurn>(exchanges.Count);
        var remaining = MaxContextCharacters;
        foreach (var exchange in exchanges)
        {
            if (exchange.Sequence != row.TurnCount - turns.Count
                || _codec.OpenWorkspaceTurn<AssistantHistoryTurn>(loaded.Binding, exchange.Sequence, exchange.EncryptedTurn) is not { } turn)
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

    private AssistantHistoryDestination? Resolve(string provider, string model, bool personal, AssistantFunding? funding) =>
        options.Value.Catalog().TryGetValue(provider, out var destination) && destination.Models.Contains(model)
            && (funding?.Source != AssistantFundingSource.Workspace || funding.Value.Revision.HasValue)
            ? new AssistantHistoryDestination(provider, model, destination.BaseUrl, destination.Protocol, personal)
            {
                Funding = funding?.Revision is null ? null : funding
            }
            : null;

    // The member's live grant must still cover the model tier and, for a personal key, personal keys. A catalog miss is
    // left to Resolve, so it reads as a conflict like single-tenant history.
    private bool Permits(WorkspaceAssistantGrant grant, string provider, string model, bool personal) =>
        (!options.Value.Catalog().TryGetValue(provider, out var destination)
            || destination.RequiredGrants(model).All(grant.Allows))
        && (!personal || grant.PersonalKeys);

    private static AssistantConversationSummary Summary(WorkspaceConversation row, WorkspaceHistoryMetadata metadata) =>
        new(row.Id, metadata.Title, row.UpdatedAt, row.TurnCount, metadata.Target?.Provider, metadata.Target?.Model,
            metadata.Target?.Personal ?? false)
        {
            FundingSource = metadata.Target?.Source,
            CredentialRevision = metadata.Target?.Funding?.Revision
        };

    // A member without the history grant is refused. A grant the workspace or deployment switched off is unavailable.
    private static Result<T>? Refusal<T>(WorkspaceAssistantGrant grant) =>
        !grant.Allows(AppPermissions.Assistant.History)
            ? Result<T>.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden)
            : !grant.History ? Unavailable<T>() : null;

    private Task<Result<T>> ReadAsync<T>(
        Func<WorkspaceAssistantGrant, DateTime, CancellationToken, Task<Result<T>>> read, CancellationToken ct) =>
        access.ReadAsync(Unavailable<T>(), async (grant, token) =>
        {
            if (Refusal<T>(grant) is { } refused)
            {
                return refused;
            }
            await DirectoryTransaction.BindHistoryMembershipAsync(db, grant.Authority, token);
            return await read(grant, Cutoff(clock.GetUtcNow().UtcDateTime), token);
        }, ct);

    private async Task<Result<T>> WriteAsync<T>(
        Func<WorkspaceAssistantGrant, DateTime, CancellationToken, Task<Result<T>>> write, CancellationToken ct)
    {
        Result<T>? attempt = null;
        var outcome = await access.WriteAsync(async (grant, token) =>
        {
            // Each attempt of the retrying strategy starts again from fresh grants and rows.
            attempt = Refusal<T>(grant);
            if (attempt is not null)
            {
                return false;
            }
            await DirectoryTransaction.BindHistoryMembershipAsync(db, grant.Authority, token);
            attempt = await write(grant, clock.GetUtcNow().UtcDateTime, token);
            return attempt.IsSuccess;
        }, ct);

        return outcome switch
        {
            WorkspaceWriteOutcome.Success when attempt is { IsSuccess: true } => attempt,
            WorkspaceWriteOutcome.Busy => Conflict<T>(),
            WorkspaceWriteOutcome.Missing when attempt is { IsSuccess: false } => attempt,
            _ => Unavailable<T>()
        };
    }

    private static Result<T> Unavailable<T>() => Result<T>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
    private static Result<T> Conflict<T>() => Result<T>.Failure(ErrorMessages.Assistant.HistoryConflict, ErrorType.Conflict);
}
