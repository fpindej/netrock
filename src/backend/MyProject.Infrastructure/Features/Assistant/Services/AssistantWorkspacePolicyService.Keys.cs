using Microsoft.EntityFrameworkCore;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

internal sealed partial class AssistantWorkspacePolicyService
{
    /// <inheritdoc />
    public async Task<Result<AssistantWorkspaceKeysOutput>> ListAsync(Guid tenantId, Guid membershipId, CancellationToken ct)
    {
        var denied = Result<AssistantWorkspaceKeysOutput>.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
        if (Admit(tenantId, membershipId, out var session, out _) != AssistantWorkspacePolicyOutcome.Success || session is null)
        {
            return denied;
        }

        return await db.ReadWorkspaceSnapshotAsync(tenantId, session, timeProvider, async (fresh, token) =>
        {
            if (Decide(fresh, tenantId, session.UserId, membershipId) != AssistantWorkspacePolicyOutcome.Success)
            {
                return denied;
            }

            var catalog = options.Value.Catalog();
            var saved = await db.Set<AssistantWorkspaceKey>().AsNoTracking()
                .Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.Provider, token);
            var providers = catalog.Keys.Union(saved.Values.Where(x => x.EncryptedKey is not null).Select(x => x.Provider))
                .Order(StringComparer.Ordinal).Select(provider =>
                {
                    var row = saved.GetValueOrDefault(provider);
                    var destination = catalog.GetValueOrDefault(provider);
                    var canSave = options.Value.Enabled && options.Value.AllowWorkspaceKeys && destination is not null;
                    return new AssistantWorkspaceKeyOutput(provider, row?.Revision ?? Guid.Empty,
                        row?.EncryptedKey is not null, canSave,
                        canSave && row is not null && codec.Open(row, destination!) is not null);
                }).ToArray();
            return Result<AssistantWorkspaceKeysOutput>.Success(new(membershipId, providers));
        }, ct);
    }

    /// <inheritdoc />
    public async Task<Result> ChangeAsync(Guid tenantId, Guid membershipId, string provider, Guid expectedRevision,
        string? apiKey, CancellationToken ct)
    {
        var denied = Result.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
        if (Admit(tenantId, membershipId, out var session, out _) != AssistantWorkspacePolicyOutcome.Success || session is null)
        {
            return denied;
        }

        var destination = options.Value.Catalog().GetValueOrDefault(provider);
        if (apiKey is not null && (!options.Value.Enabled || !options.Value.AllowWorkspaceKeys || destination is null
            || apiKey.Length is 0 or > 4096 || apiKey.Any(c => c is < '!' or > '~')))
        {
            return Result.Failure(ErrorMessages.Assistant.InvalidConfiguration, ErrorType.Validation);
        }

        var revision = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var stale = false;
        var needsSignIn = false;
        // The exclusive governance lock conflicts with the shared lock held by every reservation and history append.
        var outcome = await db.ExecuteWorkspaceWriteAsync(tenantId, membershipId, session, timeProvider,
            authority => authority.IsOwner, async token =>
            {
                needsSignIn = apiKey is not null && !await db.HasRecentSignInAsync(session, timeProvider, token);
                if (needsSignIn)
                {
                    return false;
                }
                var current = await db.Set<AssistantWorkspaceKey>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Provider == provider, token);
                stale = (current?.Revision ?? Guid.Empty) != expectedRevision
                    || (apiKey is null && current?.EncryptedKey is null);
                if (stale)
                {
                    return false;
                }

                var encrypted = apiKey is null ? null : codec.Seal(tenantId, provider, revision, destination!, apiKey);
                var changed = current is null
                    ? await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO auth."AssistantWorkspaceKeys" ("TenantId", "Provider", "Revision", "EncryptedKey")
                        VALUES ({tenantId}, {provider}, {revision}, {encrypted}) ON CONFLICT DO NOTHING
                        """, token)
                    : await db.Set<AssistantWorkspaceKey>()
                        .Where(x => x.TenantId == tenantId && x.Provider == provider && x.Revision == expectedRevision)
                        .ExecuteUpdateAsync(set => set.SetProperty(x => x.Revision, revision)
                            .SetProperty(x => x.EncryptedKey, encrypted), token);
                if (changed != 1)
                {
                    stale = true;
                    return false;
                }

                var action = apiKey is null ? "assistant_key.revoked"
                    : current?.EncryptedKey is null ? "assistant_key.added" : "assistant_key.replaced";
                await db.AppendWorkspaceAuditAsync(tenantId, eventId, membershipId, action,
                    timeProvider.GetUtcNow().UtcDateTime, token, revision);
                return true;
            }, ct);

        return outcome switch
        {
            WorkspaceWriteOutcome.Success => Result.Success(),
            WorkspaceWriteOutcome.Busy => Result.Failure(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
            WorkspaceWriteOutcome.Missing when needsSignIn => Result.Failure(ErrorMessages.Workspace.SignInRequired, ErrorType.Forbidden),
            WorkspaceWriteOutcome.Missing when stale => Result.Failure(ErrorMessages.Assistant.ConfigurationConflict, ErrorType.Conflict),
            _ => denied
        };
    }
}
