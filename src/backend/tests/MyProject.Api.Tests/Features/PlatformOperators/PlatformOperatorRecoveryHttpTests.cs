using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MyProject.Api.Tests.Contracts;
using MyProject.Api.Tests.Fixtures;
using MyProject.Api.Tests.Routing.Workspaces;
using MyProject.Application.Features.Audit;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;

namespace MyProject.Api.Tests.Features.PlatformOperators;

/// <summary>
/// Peer recovery through the actual pipeline: signed access tokens and session validation decide who acts and with
/// which session, and the proof comes from that session's stored record, never from the request.
/// </summary>
public sealed class PlatformOperatorRecoveryHttpTests : IClassFixture<WorkspaceAdmissionFactory>
{
    private readonly WorkspaceAdmissionFactory _factory;

    public PlatformOperatorRecoveryHttpTests(WorkspaceAdmissionFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
    }

    [PostgresFact]
    public async Task SameActor_StaleSessionIsRefusedAndFreshSessionRecovers()
    {
        var actor = await _factory.CreateOperatorAsync();
        var target = await _factory.CreateOperatorAsync();
        var lockId = await LockAsync(target);
        var stale = await _factory.SignInAsync(actor, TimeSpan.FromMinutes(20));
        var fresh = await _factory.SignInAsync(actor, TimeSpan.FromMinutes(1));
        using var client = _factory.CreateClient();

        var refused = await client.SendAsync(Recover(stale.Token, target, lockId));
        await ProblemDetailsAssert.MatchesAsync(refused, 403, ErrorMessages.OperatorRecovery.ReauthenticationRequired);
        var listRefused = await client.SendAsync(List(stale.Token));
        await ProblemDetailsAssert.MatchesAsync(listRefused, 403, ErrorMessages.OperatorRecovery.ReauthenticationRequired);

        var listed = await client.SendAsync(List(fresh.Token));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.True(listed.Headers.CacheControl?.NoStore);
        var locks = await listed.Content.ReadFromJsonAsync<List<LockedPlatformOperatorResponse>>();
        Assert.Contains(locks!, l => l.UserId == target && l.LockId == lockId);

        var recovered = await client.SendAsync(Recover(fresh.Token, target, lockId));
        Assert.Equal(HttpStatusCode.NoContent, recovered.StatusCode);

        await using var verify = _factory.CreateAdminContext();
        Assert.False(await verify.Set<AdministrativeLock>().AnyAsync(l => l.UserId == target));
        var receipt = await verify.AuditEvents.SingleAsync(e =>
            e.Action == AuditActions.AdminRecoverPlatformOperator && e.TargetEntityId == target);
        Assert.Equal(actor, receipt.UserId);
        Assert.Contains(lockId.ToString(), receipt.Metadata);
    }

    [PostgresFact]
    public async Task RecoveredOperator_NewSessionCanEnterOrdinaryMembershipButNotRevokedOwnership()
    {
        var actor = await _factory.CreateOperatorAsync();
        var target = await _factory.CreateOperatorAsync();
        var owned = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var other = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        await _factory.JoinAsync(other.TenantId, target);
        await _factory.WriteAsync(db =>
        {
            var owner = db.Set<WorkspaceMembership>().Single(m => m.TenantId == owned.TenantId);
            db.Remove(owner);
            db.Add(new WorkspaceMembership { TenantId = owned.TenantId, Id = Guid.NewGuid(), UserId = target, IsOwner = true });
        });

        var lockId = await LockAsync(target);
        var fresh = await _factory.SignInAsync(actor, TimeSpan.FromMinutes(1));
        using var client = _factory.CreateClient();
        using var result = await client.SendAsync(Recover(fresh.Token, target, lockId));
        Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);

        var restored = await _factory.SignInAsync(target, TimeSpan.Zero);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", restored.Token);
        using var denied = await client.GetAsync($"/api/v1/t/{owned.TenantId}/authority");
        await ProblemDetailsAssert.HasCodeAsync(denied, 404, "not_found");
        using var allowed = await client.GetAsync($"/api/v1/t/{other.TenantId}/authority");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [PostgresFact]
    public async Task RecoveredOperator_PreLockTokenStaysRejected()
    {
        var actor = await _factory.CreateOperatorAsync();
        var target = await _factory.CreateOperatorAsync();
        var beforeLock = await _factory.SignInAsync(target, TimeSpan.FromMinutes(1));
        var lockId = await LockAsync(target);
        var fresh = await _factory.SignInAsync(actor, TimeSpan.FromMinutes(1));
        using var client = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Recover(fresh.Token, target, lockId))).StatusCode);

        // The lock row is gone, so only the revoked session and rotated stamp still reject the old token
        var response = await client.SendAsync(List(beforeLock.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task ExternalSignInSession_RequiresReauthentication()
    {
        var actor = await _factory.CreateOperatorAsync();
        var target = await _factory.CreateOperatorAsync();
        var lockId = await LockAsync(target);
        var external = await _factory.SignInAsync(actor, proofAge: null);
        using var client = _factory.CreateClient();

        var response = await client.SendAsync(Recover(external.Token, target, lockId));

        await ProblemDetailsAssert.MatchesAsync(response, 403, ErrorMessages.OperatorRecovery.ReauthenticationRequired);
        await AssertStillLockedAsync(target, lockId);
    }

    [PostgresFact]
    public async Task RevokedSession_IsRejectedByTheSessionCheck()
    {
        var actor = await _factory.CreateOperatorAsync();
        var target = await _factory.CreateOperatorAsync();
        var lockId = await LockAsync(target);
        var fresh = await _factory.SignInAsync(actor, TimeSpan.FromMinutes(1));
        await using (var db = _factory.CreateAdminContext())
        {
            await db.Set<UserSession>().Where(s => s.Id == fresh.SessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, TimeProvider.System.GetUtcNow().UtcDateTime));
        }

        using var client = _factory.CreateClient();
        var response = await client.SendAsync(Recover(fresh.Token, target, lockId));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertStillLockedAsync(target, lockId);
    }

    [PostgresFact]
    public async Task StaleLockId_IsNotFoundAndLeavesTheCurrentLock()
    {
        var actor = await _factory.CreateOperatorAsync();
        var target = await _factory.CreateOperatorAsync();
        var first = await LockAsync(target);
        await using (var db = _factory.CreateAdminContext())
        {
            await db.Set<AdministrativeLock>().Where(l => l.UserId == target).ExecuteDeleteAsync();
        }

        var current = await LockAsync(target);
        var fresh = await _factory.SignInAsync(actor, TimeSpan.FromMinutes(1));
        using var client = _factory.CreateClient();

        var response = await client.SendAsync(Recover(fresh.Token, target, first));

        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.OperatorRecovery.LockNotFound);
        await AssertStillLockedAsync(target, current);
    }

    private static HttpRequestMessage Recover(string token, Guid userId, Guid lockId) =>
        new(HttpMethod.Post, $"/api/v1/admin/platform-operators/{userId}/locks/{lockId}/recover")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
        };

    private static HttpRequestMessage List(string token) =>
        new(HttpMethod.Get, "/api/v1/admin/platform-operators/locks")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
        };

    private async Task AssertStillLockedAsync(Guid target, Guid lockId)
    {
        await using var verify = _factory.CreateAdminContext();
        Assert.Equal(lockId, (await verify.Set<AdministrativeLock>().SingleAsync(l => l.UserId == target)).LockId);
        Assert.False(await verify.AuditEvents.AnyAsync(e =>
            e.Action == AuditActions.AdminRecoverPlatformOperator && e.TargetEntityId == target));
    }

    /// <summary>
    /// Locks the account administratively as account administration does (incident row, lockout, rotated stamp and
    /// revoked sessions), and returns the lock ID.
    /// </summary>
    private async Task<Guid> LockAsync(Guid userId)
    {
        await using var db = _factory.CreateAdminContext();
        var lockId = Guid.NewGuid();
        db.AuditEvents.Add(new AuditEvent
        {
            Id = lockId,
            Action = AuditActions.AdminLockUser,
            TargetEntityType = AuditTargetTypes.User,
            TargetEntityId = userId,
            CreatedAt = TimeProvider.System.GetUtcNow().UtcDateTime
        });
        db.Add(new AdministrativeLock { UserId = userId, LockId = lockId });
        var revocation = await db.Set<OwnershipRevocation>().SingleOrDefaultAsync(r => r.UserId == userId);
        if (revocation is null)
        {
            db.Add(new OwnershipRevocation { UserId = userId, LockId = lockId });
        }
        else
        {
            revocation.LockId = lockId;
        }
        var user = await db.Users.SingleAsync(u => u.Id == userId);
        user.LockoutEnd = TimeProvider.System.GetUtcNow().AddYears(100);
        user.SecurityStamp = Guid.NewGuid().ToString();
        await db.SaveChangesAsync();
        var revokedAt = TimeProvider.System.GetUtcNow().UtcDateTime;
        await db.Set<UserSession>().Where(s => s.UserId == userId && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, revokedAt));
        return lockId;
    }
}
