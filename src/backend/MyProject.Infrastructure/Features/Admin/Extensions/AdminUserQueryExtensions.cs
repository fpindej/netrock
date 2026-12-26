using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Admin.Extensions;

/// <summary>
/// Search and ordering for the admin users list. A caller who cannot see PII must not be able to
/// probe it through the list: the search then matches only names, and the order follows names, so
/// neither the result count nor the row order reveals anything about a user's email.
/// </summary>
internal static class AdminUserQueryExtensions
{
    extension(IQueryable<ApplicationUser> query)
    {
        /// <summary>
        /// Filters users by a case-insensitive search term. The term always matches first and last
        /// name; it matches the username (the email) only when <paramref name="canViewPii"/> is true.
        /// A null or blank term returns the query unchanged.
        /// </summary>
        /// <param name="search">The search term, or null for no filter.</param>
        /// <param name="canViewPii">Whether the caller may see PII and so may search by it.</param>
        public IQueryable<ApplicationUser> MatchingAdminSearch(string? search, bool canViewPii)
        {
            if (string.IsNullOrWhiteSpace(search))
            {
                return query;
            }

            var searchLower = search.ToLowerInvariant();

            if (!canViewPii)
            {
                return query.Where(u =>
                    (u.FirstName != null && u.FirstName.ToLower().Contains(searchLower)) ||
                    (u.LastName != null && u.LastName.ToLower().Contains(searchLower)));
            }

            return query.Where(u =>
                (u.UserName != null && u.UserName.ToLower().Contains(searchLower)) ||
                (u.FirstName != null && u.FirstName.ToLower().Contains(searchLower)) ||
                (u.LastName != null && u.LastName.ToLower().Contains(searchLower)));
        }

        /// <summary>
        /// Orders users for the admin list. A caller who may see PII gets username then id order; any other
        /// caller gets last name, first name, then id, so the order of masked rows does not follow
        /// their emails. Missing names sort last explicitly, so the order is the same on every
        /// provider (PostgreSQL puts NULLs last, LINQ to objects puts them first).
        /// </summary>
        /// <param name="canViewPii">Whether the caller may see PII.</param>
        public IOrderedQueryable<ApplicationUser> OrderedForAdminList(bool canViewPii)
        {
            return canViewPii
                ? query.OrderBy(u => u.UserName).ThenBy(u => u.Id)
                : query
                    .OrderBy(u => u.LastName == null)
                    .ThenBy(u => u.LastName)
                    .ThenBy(u => u.FirstName == null)
                    .ThenBy(u => u.FirstName)
                    .ThenBy(u => u.Id);
        }
    }
}
