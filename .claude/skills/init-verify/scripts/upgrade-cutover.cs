// Compiled only inside the disposable candidate Infrastructure export, never in the template application.
// Exercise real application services over the cutover output with fresh synthetic verified sessions.
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UpgradeCheck.Application.Tenancy;
using UpgradeCheck.Infrastructure.Cryptography;
using UpgradeCheck.Infrastructure.Features.Authentication.Models;
using UpgradeCheck.Infrastructure.Persistence;

namespace UpgradeCheck.Infrastructure;

/// <summary>Proves the restricted runtime can consume the pending offer exactly once.</summary>
public static class UpgradeCutover
{
    /// <summary>Run only in upgrade-verify.sh's private database after the startup refusal test.</summary>
    public static async Task RunAsync(IServiceProvider services)
    {
        var account = Guid.Parse("00000000-0000-4000-8000-000000000204");
        var platform = Guid.Parse("00000000-0000-4000-8000-000000000201");
        var http = services.GetRequiredService<IHttpContextAccessor>();
        await using var operatorScope = services.CreateAsyncScope();
        await using var recipientScope = services.CreateAsyncScope();
        var user = recipientScope.ServiceProvider.GetRequiredService<IWorkspaceDirectory>();
        var catalog = operatorScope.ServiceProvider.GetRequiredService<IWorkspaceProvisioning>();
        var operatorSession = await SessionAsync(operatorScope.ServiceProvider, platform);
        var recipient = await SessionAsync(recipientScope.ServiceProvider, account);
        http.HttpContext = operatorSession;
        var (_, page) = await catalog.ListAsync(1, 10);
        if (page is not { Multiple: false, Items: [{ Status: "Pending", OfferId: { } offerId } entry] })
            throw new InvalidOperationException("The migrated workspace or offer is missing from the catalog.");
        if ((await operatorScope.ServiceProvider.GetRequiredService<IWorkspaceDirectory>().ListMineAsync(CancellationToken.None)).Count != 0)
            throw new InvalidOperationException("The operator inherited a membership.");

        http.HttpContext = recipient;
        if ((await user.ListOwnerOffersAsync(CancellationToken.None)).Single().Id != offerId ||
            await user.AcceptAsync(offerId, CancellationToken.None) != WorkspaceWriteOutcome.Success ||
            await user.AcceptAsync(offerId, CancellationToken.None) != WorkspaceWriteOutcome.Missing ||
            (await user.ListMineAsync(CancellationToken.None)).Single().TenantId != entry.Id)
            throw new InvalidOperationException("Acceptance did not activate exactly one membership.");

        http.HttpContext = operatorSession;
        var (_, updated) = await catalog.ListAsync(1, 10);
        if (updated?.Items.Single() is not { Status: "Active", OfferId: null })
            throw new InvalidOperationException("The directory did not reflect the acceptance.");
        http.HttpContext = null;
        Console.WriteLine("Workspace offer accepted exactly once");
    }

    private static async Task<DefaultHttpContext> SessionAsync(IServiceProvider services, Guid userId)
    {
        var db = services.GetRequiredService<UpgradeCheckDbContext>();
        if (await db.Database.SqlQueryRaw<bool>("""
                SELECT current_database() = 'deployed' AND current_user = 'directory_runtime'
                    AND to_regnamespace('test_disposable') IS NOT NULL AS "Value"
                """).SingleAsync() != true)
            throw new InvalidOperationException("Expected the disposable restricted-login rehearsal.");
        var stamp = await db.Users.Where(u => u.Id == userId).Select(u => u.SecurityStamp).SingleAsync();
        var now = DateTime.UtcNow;
        var session = new UserSession
        {
            Id = Guid.NewGuid(), UserId = userId, CreatedAt = now, VerifiedSignInAt = now,
            IsPersistent = false, ExpiresAt = now.AddMinutes(10)
        };
        db.Add(session);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "rehearsal"))
        };
        context.Features.Set(new ValidatedSession(userId, session.Id, HashHelper.Sha256(stamp!)));
        return context;
    }
}
