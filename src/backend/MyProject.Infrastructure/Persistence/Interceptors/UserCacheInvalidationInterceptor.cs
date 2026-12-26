using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using MyProject.Application.Caching.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Persistence.Interceptors;

/// <summary>
/// Invalidates cached account fields when a user changes. Role grants are resolved separately.
/// </summary>
internal class UserCacheInvalidationInterceptor(HybridCache hybridCache) : SaveChangesInterceptor
{
    private readonly List<Guid> _userIdsToInvalidate = [];

    /// <summary>
    /// Intercepts the saving changes operation to detect user modifications.
    /// </summary>
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        _userIdsToInvalidate.Clear();

        var context = eventData.Context;
        if (context is null)
        {
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        var modifiedUsers = context.ChangeTracker.Entries<ApplicationUser>()
            .Where(e => e.State is EntityState.Modified or EntityState.Deleted)
            .Select(e => e.Entity.Id);

        _userIdsToInvalidate.AddRange(modifiedUsers);

        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <summary>
    /// Intercepts the saved changes operation to invalidate cache after successful save.
    /// </summary>
    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        if (_userIdsToInvalidate.Count <= 0)
        {
            return await base.SavedChangesAsync(eventData, result, cancellationToken);
        }

        await Task.WhenAll(_userIdsToInvalidate
            .Distinct()
            .Select(userId => hybridCache.RemoveAsync(CacheKeys.User(userId), cancellationToken).AsTask()));

        _userIdsToInvalidate.Clear();

        return await base.SavedChangesAsync(eventData, result, cancellationToken);
    }
}
