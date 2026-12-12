using Microsoft.AspNetCore.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Features.Admin.Extensions;

/// <summary>
/// Reads a role's permissions for authority decisions, so role assignment and role management
/// agree on what a role grants.
/// </summary>
internal static class RoleManagerExtensions
{
    extension(RoleManager<ApplicationRole> roleManager)
    {
        /// <summary>
        /// Returns the permission claim values stored on the role.
        /// </summary>
        /// <param name="role">The role to read.</param>
        public async Task<IReadOnlyList<string>> GetPermissionClaimsAsync(ApplicationRole role)
        {
            var claims = await roleManager.GetClaimsAsync(role);
            return claims
                .Where(c => c.Type == AppPermissions.ClaimType)
                .Select(c => c.Value)
                .ToList();
        }

        /// <summary>
        /// Returns the permissions the role effectively grants. A grants-all role stores no
        /// permission claims but grants everything, so it yields exactly
        /// <c>{ <see cref="AppPermissions.Wildcard"/> }</c> without reading stored claims;
        /// any other role yields its stored permission claims.
        /// </summary>
        /// <param name="role">The role to read.</param>
        public async Task<IReadOnlyList<string>> GetEffectivePermissionsAsync(ApplicationRole role)
        {
            if (role.GrantsAllPermissions)
            {
                return [AppPermissions.Wildcard];
            }

            return await roleManager.GetPermissionClaimsAsync(role);
        }
    }
}
