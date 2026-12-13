using Microsoft.AspNetCore.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Infrastructure.Features.Admin.Extensions;

/// <summary>
/// Reads a role's permissions for authority decisions and the API, so role assignment, role
/// management and the role detail agree on what a role grants. Stored claims always pass through
/// <see cref="RolePermissionPolicy.Effective"/>.
/// </summary>
internal static class RoleManagerExtensions
{
    extension(RoleManager<ApplicationRole> roleManager)
    {
        /// <summary>
        /// Returns the permissions the role's stored claims effectively grant: platform-scope
        /// permissions on a tenant-scope role and unknown values are left out. This is the
        /// permission list the API shows for a role.
        /// </summary>
        /// <param name="role">The role to read.</param>
        public async Task<IReadOnlyList<string>> GetGrantedPermissionsAsync(ApplicationRole role)
        {
            var claims = await roleManager.GetClaimsAsync(role);
            return RolePermissionPolicy.Effective(role.Scope, claims
                .Where(c => c.Type == AppPermissions.ClaimType)
                .Select(c => c.Value));
        }

        /// <summary>
        /// Returns the permissions the role effectively grants for authority decisions, through
        /// <see cref="RolePermissionPolicy.EffectiveForAuthority"/>: exactly
        /// <c>{ <see cref="AppPermissions.Wildcard"/> }</c> for a platform-operator role
        /// (<see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>), which stores no permission claims
        /// but grants everything; any other role, including a tenant-scope role carrying the
        /// grants-all flag, yields <see cref="GetGrantedPermissionsAsync"/>. An operator role's stored
        /// claims are never read.
        /// </summary>
        /// <param name="role">The role to read.</param>
        public async Task<IReadOnlyList<string>> GetEffectivePermissionsAsync(ApplicationRole role)
        {
            IEnumerable<string> granted = RoleAuthorityRules.IsPlatformOperatorRole(role.Scope, role.GrantsAllPermissions)
                ? []
                : await roleManager.GetGrantedPermissionsAsync(role);

            return RolePermissionPolicy.EffectiveForAuthority(role.Scope, role.GrantsAllPermissions, granted);
        }
    }
}
