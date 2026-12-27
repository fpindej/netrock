using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Owner-scoped key management. Only the internal reservation path can obtain a plaintext key,
/// and only for the revision and destination the user explicitly selected. Listing and removal act on
/// the signed-in account alone, so an owner keeps them after losing every permission or membership.
/// </summary>
internal sealed class AssistantPersonalKeyService(
    MyProjectDbContext db,
    IUserContext user,
    ITenantContext tenant,
    IHttpContextAccessor http,
    IOptions<AssistantOptions> options,
    [FromKeyedServices("AssistantPersonalKeys")] ISecretEncryptionService encryption,
    IAuditService audit,
    WorkspaceAssistantAccess? workspace = null) : IAssistantPersonalKeyService
{
    // Use a class, not a record whose generated ToString would include the key.
    private sealed class Credential
    {
        public required Guid Owner { get; init; }
        public required Guid Revision { get; init; }
        public required string Provider { get; init; }
        public required string Destination { get; init; }
        public required string Protocol { get; init; }
        public required string Key { get; init; }
    }

    // Legacy saving and use require the single-tenant scope and the assistant permission.
    private Guid? Owner => tenant.Current.Kind == TenantScopeKind.SingleTenant
        && user.UserId is Guid id && id != Guid.Empty
        && user.HasPermission(AppPermissions.Assistant.Use) ? id : null;

    // Listing and removal need only the account whose session the JWT validation accepted for this request.
    // No permission, membership or selector contributes, and a workspace or system scope never qualifies.
    private Guid? AccountOwner => tenant.Current.Kind == TenantScopeKind.Unresolved
        && http.HttpContext?.Features.Get<ValidatedSession>() is { } session
        && session.UserId != Guid.Empty && session.SessionId != Guid.Empty
        && user.UserId == session.UserId ? session.UserId : null;

    // Projected, never tracked, so a runtime change made in this scope is read as stored.
    private async Task<bool> AllowedAsync(CancellationToken ct) =>
        user.HasPermission(AppPermissions.Assistant.PersonalKeys) &&
        options.Value.Enabled && options.Value.CanEnablePersonalKeys &&
        await db.Set<AssistantSetting>().Where(x => x.Id == AssistantSetting.SingletonId && x.IsEnabled)
            .Select(x => new { x.PersonalKeysEnabled }).SingleOrDefaultAsync(ct) is { } row
        && options.Value.PersonalKeysOn(row.PersonalKeysEnabled);

    /// <inheritdoc />
    public async Task<Result<AssistantPersonalKeysOutput>> ListAsync(CancellationToken ct)
    {
        if (AccountOwner is not Guid owner)
        {
            return Result<AssistantPersonalKeysOutput>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        }

        var catalog = options.Value.Catalog();
        // An account request needs no permission, so saving's own permission is checked here before any decryption.
        var allowed = user.HasPermission(AppPermissions.Assistant.Use) && await AllowedAsync(ct)
            && catalog.Values.Any(CanUseProvider);
        var rows = await db.Set<AssistantPersonalKey>().AsNoTracking()
            .Where(x => x.UserId == owner).OrderBy(x => x.Provider).ToListAsync(ct);
        var keys = rows.Select(row => new AssistantPersonalKeyOutput(row.Provider, row.Revision,
            allowed && catalog.TryGetValue(row.Provider, out var destination)
            && CanUseProvider(destination) && Unseal(row, destination) is not null)).ToArray();
        return Result<AssistantPersonalKeysOutput>.Success(new AssistantPersonalKeysOutput(allowed, keys));
    }

    /// <inheritdoc />
    public async Task<Result> SaveAsync(string provider, string apiKey, Guid revision, CancellationToken ct)
    {
        if (Owner is not Guid owner || !await AllowedAsync(ct))
        {
            return Result.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        }

        if (!options.Value.Catalog().TryGetValue(provider, out var destination) || !CanUseProvider(destination))
        {
            return Result.Failure(ErrorMessages.Assistant.InvalidConfiguration);
        }

        var row = await db.Set<AssistantPersonalKey>()
            .SingleOrDefaultAsync(x => x.UserId == owner && x.Provider == provider, ct);
        if ((row?.Revision ?? Guid.Empty) != revision)
        {
            return Conflict();
        }

        var next = Guid.NewGuid();
        var encrypted = Seal(owner, provider, apiKey, next, destination);

        if (row is null)
        {
            row = new AssistantPersonalKey { UserId = owner, Provider = provider, Revision = next, EncryptedKey = encrypted };
            db.Add(row);
        }
        else
        {
            row.Revision = next;
            row.EncryptedKey = encrypted;
        }
        return await CommitAsync(row, revision == Guid.Empty ? "added" : "rotated", ct);
    }

    private string Seal(Guid owner, string provider, string apiKey, Guid next, AssistantDestination destination) =>
        encryption.Encrypt(JsonSerializer.Serialize(new Credential
        {
            Owner = owner,
            Revision = next,
            Provider = provider,
            Destination = destination.BaseUrl,
            Protocol = destination.Protocol,
            Key = apiKey
        }));

    /// <inheritdoc />
    public Task<Result<AssistantPersonalKeysOutput>> ListWorkspaceKeysAsync(CancellationToken ct)
    {
        var denied = Result<AssistantPersonalKeysOutput>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        return workspace is null ? Task.FromResult(denied) : workspace.ReadAsync(denied, async (grant, token) =>
        {
            if (!grant.PersonalKeys)
            {
                return denied;
            }

            var catalog = options.Value.Catalog().Where(pair => CanUseProvider(pair.Value, grant))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            var names = catalog.Keys.ToArray();
            var rows = await db.Set<AssistantPersonalKey>().AsNoTracking()
                .Where(x => x.UserId == grant.UserId && names.Contains(x.Provider))
                .OrderBy(x => x.Provider).ToListAsync(token);
            var keys = rows.Select(row => new AssistantPersonalKeyOutput(row.Provider, row.Revision,
                Unseal(row, catalog[row.Provider]) is not null)).ToArray();
            return Result<AssistantPersonalKeysOutput>.Success(new(names.Length > 0, keys));
        }, ct);
    }

    /// <inheritdoc />
    public async Task<Result> SaveWorkspaceKeyAsync(Guid membershipId, string provider, string apiKey, Guid revision,
        CancellationToken ct)
    {
        var denied = Result.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        if (workspace is null || user.UserId is not Guid account || !options.Value.Catalog().TryGetValue(provider, out var destination))
        {
            return denied;
        }

        var next = Guid.NewGuid();
        var conflict = false;
        var outcome = await workspace.WriteAsync(async (grant, token) =>
        {
            conflict = false;
            if (grant.UserId != account || grant.MembershipId != membershipId || !grant.PersonalKeys || !CanUseProvider(destination, grant))
            {
                return false;
            }
            var owner = grant.UserId;
            var encrypted = Seal(owner, provider, apiKey, next, destination);
            // A stale rotation must never recreate a removed key. An add never replaces an existing key.
            var changed = revision == Guid.Empty
                ? await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "AssistantPersonalKeys" ("UserId", "Provider", "Revision", "EncryptedKey")
                    VALUES ({owner}, {provider}, {next}, {encrypted}) ON CONFLICT ("UserId", "Provider") DO NOTHING
                    """, token)
                : await db.Set<AssistantPersonalKey>()
                    .Where(x => x.UserId == owner && x.Provider == provider && x.Revision == revision)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.Revision, next)
                        .SetProperty(x => x.EncryptedKey, encrypted), token);
            conflict = changed != 1;
            return !conflict;
        }, ct);
        if (outcome != WorkspaceWriteOutcome.Success)
        {
            return conflict || outcome == WorkspaceWriteOutcome.Busy ? Conflict() : denied;
        }

        await LogChangeAsync(account, provider, revision == Guid.Empty ? "added" : "rotated");
        return Result.Success();
    }

    private static bool CanUseProvider(AssistantDestination destination, WorkspaceAssistantGrant grant) =>
        destination.Models.Any(model => destination.RequiredGrants(model).All(grant.Allows));

    /// <inheritdoc />
    public async Task<Result> RevokeAsync(Guid revision, CancellationToken ct)
    {
        if (AccountOwner is not Guid owner)
        {
            return Result.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        }

        var row = await db.Set<AssistantPersonalKey>()
            .SingleOrDefaultAsync(x => x.UserId == owner && x.Revision == revision, ct);
        if (row is null)
        {
            return Conflict();
        }

        db.Remove(row);
        return await CommitAsync(row, "revoked", ct);
    }

    /// <summary>Never substitute a deployment key when the requested personal key is unavailable.</summary>
    internal async Task<string?> ResolveAsync(string provider, string model, Guid revision, CancellationToken ct)
    {
        if (Owner is not Guid owner || revision == Guid.Empty
            || !options.Value.Catalog().TryGetValue(provider, out var destination)
            || !destination.CanUse(model, user) || !await AllowedAsync(ct))
        {
            return null;
        }

        var row = await db.Set<AssistantPersonalKey>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == owner && x.Provider == provider && x.Revision == revision, ct);
        return row is null ? null : Unseal(row, destination);
    }

    /// <summary>
    /// Lock the exact personal credential for a live member reservation. This lock only spans the short
    /// database transaction. Stream delivery checks the revision again after the lock is released.
    /// </summary>
    internal async Task<string?> ResolveWorkspaceKeyAsync(WorkspaceAssistantGrant grant, string provider,
        string model, Guid revision, CancellationToken ct)
    {
        if (user.UserId != grant.UserId || tenant.Current.TenantId != grant.TenantId || !grant.PersonalKeys
            || revision == Guid.Empty || !options.Value.Catalog().TryGetValue(provider, out var destination)
            || !destination.Models.Contains(model) || !destination.RequiredGrants(model).All(grant.Allows)
            || db.Database.CurrentTransaction is null)
        {
            return null;
        }

        var key = await db.Set<AssistantPersonalKey>().FromSql($"""
            SELECT * FROM "AssistantPersonalKeys"
            WHERE "UserId" = {grant.UserId} AND "Provider" = {provider} AND "Revision" = {revision}
            FOR SHARE
            """).AsNoTracking().SingleOrDefaultAsync(ct);
        return key is null ? null : Unseal(key, destination);
    }

    /// <summary>Revalidate the selected version during delivery, without retaining its secret.</summary>
    internal async Task<bool> IsCurrentAsync(string provider, Guid revision, CancellationToken ct) =>
        Owner is Guid owner && options.Value.Catalog().TryGetValue(provider, out var destination)
        && CanUseProvider(destination) && await AllowedAsync(ct)
        && await db.Set<AssistantPersonalKey>().AnyAsync(
            x => x.UserId == owner && x.Provider == provider && x.Revision == revision, ct);

    private bool CanUseProvider(AssistantDestination destination) =>
        destination.Models.Any(model => destination.CanUse(model, user));

    private string? Unseal(AssistantPersonalKey row, AssistantDestination destination)
    {
        try
        {
            var value = JsonSerializer.Deserialize<Credential>(encryption.Decrypt(row.EncryptedKey));
            if (value is not null && value.Owner == row.UserId && value.Revision == row.Revision
                && value.Provider == row.Provider && value.Destination == destination.BaseUrl
                && value.Protocol == destination.Protocol)
            {
                return value.Key;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or ArgumentException)
        {
            // An unreadable or outdated key can still be replaced or revoked by the owner.
        }
        return null;
    }

    private async Task<Result> CommitAsync(AssistantPersonalKey row, string action, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (db.Entry(row).State == EntityState.Added &&
            ex.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.ForeignKeyViolation,
                ConstraintName: "FK_AssistantPersonalKeys_Users_UserId"
            })
        {
            // The account disappeared after authorization but before the first insert.
            db.Entry(row).State = EntityState.Detached;
            return Result.Failure(ErrorMessages.Auth.UserNotFound, ErrorType.Unauthorized);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
            ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(row).State = EntityState.Detached;
            return Conflict();
        }

        await LogChangeAsync(row.UserId, row.Provider, action);
        return Result.Success();
    }

    private Task LogChangeAsync(Guid owner, string provider, string action) =>
        audit.LogAsync(AuditActions.AssistantPersonalKeyChanged, userId: owner,
            metadata: JsonSerializer.Serialize(new { provider, credential = action }), ct: CancellationToken.None);

    private static Result Conflict() => Result.Failure(ErrorMessages.Assistant.ConfigurationConflict, ErrorType.Conflict);
}
