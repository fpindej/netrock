using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Hybrid;
using MyProject.Application.Features.Admin;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Admin.Extensions;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Admin.Services;

/// <summary>
/// Identity-backed implementation of <see cref="IRoleManagementService"/> for role CRUD and permission management.
/// <para>
/// Role authority: updating, deleting or setting the permissions of a role requires the caller's
/// hierarchy rank to be strictly above the role's rank <b>and</b> the caller to hold every
/// permission the role effectively grants (a platform operator holds everything). Rank alone
/// does not protect custom roles, which are rank 0 and therefore below every <c>User</c> holder.
/// A description-only edit of a role the caller holds is exempt, so operators can document their
/// own role. The caller's authority comes from <see cref="IRoleAuthorityResolver"/> in the current
/// tenant scope. The same rule, combined with the caller holding <c>roles.manage</c> (which every
/// role mutation endpoint requires), computes <see cref="RoleDetailOutput.CanManage"/> and
/// <see cref="RoleDetailOutput.CanEditDescription"/>.
/// </para>
/// <para>
/// Scope: what a role grants is read through <see cref="RolePermissionPolicy.Effective"/>, so
/// platform-scope permissions stored on a tenant-scope role are never reported or counted, and
/// only a platform-operator role (<see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>) grants
/// everything. Platform-scope permissions cannot be assigned to a tenant-scope role.
/// </para>
/// </summary>
internal class RoleManagementService(
    RoleManager<ApplicationRole> roleManager,
    MyProjectDbContext dbContext,
    HybridCache hybridCache,
    IAuditService auditService,
    PermissionEscalationGuard escalationGuard,
    IRoleAuthorityResolver roleAuthorityResolver,
    ITenantContext tenantContext,
    ILogger<RoleManagementService> logger) : IRoleManagementService
{
    /// <inheritdoc />
    public async Task<Result<RoleDetailOutput>> GetRoleDetailAsync(Guid roleId, Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        var role = await roleManager.FindByIdAsync(roleId.ToString());
        if (role is null)
        {
            return Result<RoleDetailOutput>.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
        }

        var permissions = await roleManager.GetGrantedPermissionsAsync(role);
        var isPlatformOperatorRole = RoleAuthorityRules.IsPlatformOperatorRole(role.Scope, role.GrantsAllPermissions);
        IReadOnlyList<string> effectivePermissions = isPlatformOperatorRole
            ? [AppPermissions.Wildcard]
            : permissions;

        var caller = await ResolveCallerAsync(callerUserId, cancellationToken);

        // The flags describe what the caller can actually change, so they also require the
        // roles.manage permission that every role mutation endpoint demands.
        var holdsRolesManage = PermissionEvaluator.HoldsAll(caller.Permissions, [AppPermissions.Roles.Manage]);
        var canManage = holdsRolesManage && CheckManageAuthority(caller, role, effectivePermissions).IsSuccess;
        var canEditDescription = holdsRolesManage && (canManage || HoldsRole(caller, role));

        var userCount = await dbContext.UserRoles
            .CountAsync(ur => ur.RoleId == roleId, cancellationToken);

        return Result<RoleDetailOutput>.Success(new RoleDetailOutput(
            role.Id,
            role.Name ?? string.Empty,
            role.Description,
            role.IsSystem,
            permissions,
            userCount,
            role.Rank,
            role.Scope,
            isPlatformOperatorRole,
            canManage,
            canEditDescription));
    }

    /// <inheritdoc />
    public async Task<Result<Guid>> CreateRoleAsync(CreateRoleInput input, Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        if (AppRoles.All.Any(r => string.Equals(r, input.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return Result<Guid>.Failure(ErrorMessages.Roles.SystemRoleNameReserved);
        }

        var existing = await roleManager.FindByNameAsync(input.Name);
        if (existing is not null)
        {
            return Result<Guid>.Failure(ErrorMessages.Roles.RoleNameTaken);
        }

        var role = new ApplicationRole
        {
            Name = input.Name,
            Description = input.Description,
            Scope = RoleScope.Tenant
        };

        var result = await roleManager.CreateAsync(role);
        if (!result.Succeeded)
        {
            logger.LogWarning("CreateAsync failed for role '{RoleName}': {Errors}",
                input.Name, string.Join(", ", result.Errors.Select(e => e.Description)));
            return Result<Guid>.Failure(ErrorMessages.Roles.CreateFailed);
        }

        logger.LogInformation("Custom role '{RoleName}' created with ID '{RoleId}'", input.Name, role.Id);

        await auditService.LogAsync(AuditActions.AdminCreateRole, userId: callerUserId,
            targetEntityType: AuditTargetTypes.Role, targetEntityId: role.Id,
            metadata: JsonSerializer.Serialize(new { role = input.Name }), ct: cancellationToken);

        return Result<Guid>.Success(role.Id);
    }

    /// <inheritdoc />
    public async Task<Result> UpdateRoleAsync(Guid roleId, UpdateRoleInput input, Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        var role = await roleManager.FindByIdAsync(roleId.ToString());
        if (role is null)
        {
            return Result.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
        }

        var newName = input.Name is not null && input.Name != role.Name ? input.Name : null;
        var isRename = newName is not null;

        if (isRename && role.IsSystem)
        {
            return Result.Failure(ErrorMessages.Roles.SystemRoleCannotBeRenamed);
        }

        var caller = await ResolveCallerAsync(callerUserId, cancellationToken);

        // Description-only edits of a role the caller holds are exempt from the authority rule,
        // so a caller at the top rank can still document their own role.
        if (isRename || !HoldsRole(caller, role))
        {
            var authorityResult = await EnsureCanManageAsync(caller, role);
            if (authorityResult.IsFailure)
            {
                return authorityResult;
            }
        }

        // Captured before a rename overwrites it, so the audit event keeps both names
        var previousName = role.Name;

        if (newName is not null)
        {
            if (AppRoles.All.Any(r => string.Equals(r, newName, StringComparison.OrdinalIgnoreCase)))
            {
                return Result.Failure(ErrorMessages.Roles.SystemRoleNameReserved);
            }

            var existing = await roleManager.FindByNameAsync(newName);
            if (existing is not null)
            {
                return Result.Failure(ErrorMessages.Roles.RoleNameTaken);
            }

            role.Name = newName;
        }

        if (input.Description is not null)
        {
            role.Description = input.Description;
        }

        var result = await roleManager.UpdateAsync(role);
        if (!result.Succeeded)
        {
            logger.LogWarning("UpdateAsync failed for role '{RoleId}': {Errors}",
                roleId, string.Join(", ", result.Errors.Select(e => e.Description)));
            return Result.Failure(ErrorMessages.Roles.UpdateFailed);
        }

        logger.LogInformation("Role '{RoleId}' updated", roleId);

        var metadata = isRename
            ? JsonSerializer.Serialize(new { role = role.Name, previousName })
            : JsonSerializer.Serialize(new { role = role.Name });

        await auditService.LogAsync(AuditActions.AdminUpdateRole, userId: callerUserId,
            targetEntityType: AuditTargetTypes.Role, targetEntityId: roleId,
            metadata: metadata, ct: cancellationToken);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> DeleteRoleAsync(Guid roleId, Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        var role = await roleManager.FindByIdAsync(roleId.ToString());
        if (role is null)
        {
            return Result.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
        }

        if (role.IsSystem)
        {
            return Result.Failure(ErrorMessages.Roles.SystemRoleCannotBeDeleted);
        }

        var caller = await ResolveCallerAsync(callerUserId, cancellationToken);
        var authorityResult = await EnsureCanManageAsync(caller, role);
        if (authorityResult.IsFailure)
        {
            return authorityResult;
        }

        var userCount = await dbContext.UserRoles
            .CountAsync(ur => ur.RoleId == roleId, cancellationToken);

        if (userCount > 0)
        {
            return Result.Failure(ErrorMessages.Roles.RoleHasUsers);
        }

        var result = await roleManager.DeleteAsync(role);
        if (!result.Succeeded)
        {
            logger.LogWarning("DeleteAsync failed for role '{RoleId}': {Errors}",
                roleId, string.Join(", ", result.Errors.Select(e => e.Description)));
            return Result.Failure(ErrorMessages.Roles.DeleteFailed);
        }

        logger.LogWarning("Custom role '{RoleName}' (ID '{RoleId}') deleted", role.Name, roleId);

        // The role row is gone; the name recorded here is the only trace of which role it was
        await auditService.LogAsync(AuditActions.AdminDeleteRole, userId: callerUserId,
            targetEntityType: AuditTargetTypes.Role, targetEntityId: roleId,
            metadata: JsonSerializer.Serialize(new { role = role.Name }), ct: cancellationToken);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> SetRolePermissionsAsync(Guid roleId, SetRolePermissionsInput input,
        Guid callerUserId, CancellationToken cancellationToken = default)
    {
        var role = await roleManager.FindByIdAsync(roleId.ToString());
        if (role is null)
        {
            return Result.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound);
        }

        // Only a platform-operator role is fixed: a grants-all flag on a tenant-scope role grants
        // nothing, so such a role is edited like any other tenant-scope role.
        if (RoleAuthorityRules.IsPlatformOperatorRole(role.Scope, role.GrantsAllPermissions))
        {
            return Result.Failure(ErrorMessages.Roles.PlatformOperatorPermissionsFixed);
        }

        var caller = await ResolveCallerAsync(callerUserId, cancellationToken);
        var authorityResult = await EnsureCanManageAsync(caller, role);
        if (authorityResult.IsFailure)
        {
            return authorityResult;
        }

        var invalidPermissions = input.Permissions
            .Where(p => !AppPermissions.All.Contains(p))
            .ToList();

        if (invalidPermissions.Count > 0)
        {
            return Result.Failure(ErrorMessages.Roles.InvalidPermission);
        }

        // A tenant-scope role can never grant a platform-scope permission, so storing one is
        // rejected rather than silently ignored. Checked after the authority and validity checks
        // (every value is a defined permission here) and before the escalation guard, so a
        // platform permission the caller does not hold reports the scope violation.
        if (role.Scope != RoleScope.Platform
            && input.Permissions.Any(p => AppPermissions.GetScope(p) == RoleScope.Platform))
        {
            return Result.Failure(ErrorMessages.Roles.PlatformPermissionNotAssignable);
        }

        // Escalation guard: callers cannot grant permissions they don't hold
        var escalationResult = await escalationGuard.EnsureCallerHoldsAllAsync(callerUserId,
            input.Permissions, ErrorMessages.Roles.CannotGrantUnheldPermission, cancellationToken);
        if (escalationResult.IsFailure)
        {
            return escalationResult;
        }

        // Shared by the stored claims and the audit metadata, so the audit trail records
        // exactly the set the role grants after the change
        var distinctPermissions = input.Permissions.Distinct(StringComparer.Ordinal).ToList();

        IReadOnlyList<Guid> rotatedUserIds;
        try
        {
            rotatedUserIds = await dbContext.CommitRoleChangeAsync(async () =>
            {
                // Replaces every stored permission claim, including values the role does not
                // effectively grant (a platform permission on a tenant-scope role, an unknown
                // value), which the role detail never returns and so never sends back
                var storedClaims = await dbContext.RoleClaims
                    .Where(rc => rc.RoleId == roleId && rc.ClaimType == AppPermissions.ClaimType)
                    .ToListAsync(cancellationToken);
                dbContext.RoleClaims.RemoveRange(storedClaims);

                dbContext.RoleClaims.AddRange(distinctPermissions.Select(permission =>
                    new IdentityRoleClaim<Guid>
                    {
                        RoleId = roleId,
                        ClaimType = AppPermissions.ClaimType,
                        ClaimValue = permission
                    }));

                // The holders' access tokens carry the old permissions, so they re-authenticate
                return await dbContext.RotateRoleHolderStampsAsync(roleId, cancellationToken);
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Nothing was committed: the role keeps its previous permissions until a retry succeeds
            logger.LogWarning(
                "Permissions of role '{RoleId}' were not updated: the role's claims or users kept changing concurrently",
                roleId);
            return Result.Failure(ErrorMessages.Roles.PermissionsUpdateConflict);
        }

        await hybridCache.EvictUserAuthCachesAsync(rotatedUserIds);

        logger.LogInformation("Permissions updated for role '{RoleName}' (ID '{RoleId}'): [{Permissions}]",
            role.Name, roleId, string.Join(", ", input.Permissions));
        logger.LogInformation(
            "Rotated security stamps for {UserCount} user(s) in role '{RoleId}'", rotatedUserIds.Count, roleId);

        // Not cancellable: the change is committed, and an audit save cancelled by a client
        // disconnect stays pending for a later save that this request never makes
        await auditService.LogAsync(AuditActions.AdminSetRolePermissions, userId: callerUserId,
            targetEntityType: AuditTargetTypes.Role, targetEntityId: roleId,
            metadata: BuildSetPermissionsAuditMetadata(role.Name, distinctPermissions),
            ct: CancellationToken.None);

        return Result.Success();
    }

    /// <inheritdoc />
    public IReadOnlyList<PermissionGroupOutput> GetAllPermissions()
    {
        // Scope is declared per category, so every permission of a group shares it
        return AppPermissions.ByCategory
            .Select(kvp => new PermissionGroupOutput(
                kvp.Key,
                kvp.Value[0].Scope,
                kvp.Value.Select(p => p.Value).ToList()))
            .ToList();
    }

    /// <summary>
    /// Resolves the caller's effective authority in the current tenant scope.
    /// </summary>
    private Task<UserAuthority> ResolveCallerAsync(Guid callerUserId, CancellationToken cancellationToken)
        => roleAuthorityResolver.ResolveAsync(callerUserId, tenantContext.Current, cancellationToken);

    /// <summary>
    /// Applies the role authority rule (see the class remarks) to a role loaded for mutation,
    /// reading the role's effective permissions first.
    /// </summary>
    private async Task<Result> EnsureCanManageAsync(UserAuthority caller, ApplicationRole role)
    {
        var effectivePermissions = await roleManager.GetEffectivePermissionsAsync(role);
        var result = CheckManageAuthority(caller, role, effectivePermissions);

        if (result.IsFailure)
        {
            logger.LogWarning("Caller lacks authority over role '{RoleId}': {ErrorCode}",
                role.Id, result.Error?.Code);
        }

        return result;
    }

    /// <summary>
    /// The role authority rule: the caller's rank must be strictly above the role's rank, and
    /// the caller must hold every permission the role effectively grants. Status mapping follows
    /// the existing checks: a rank failure is a 400 like the admin user-hierarchy check, unheld
    /// permissions are a 403 like the escalation guard.
    /// </summary>
    private static Result CheckManageAuthority(UserAuthority caller, ApplicationRole role,
        IReadOnlyCollection<string> roleEffectivePermissions)
    {
        if (caller.HierarchyRank <= role.Rank)
        {
            return Result.Failure(ErrorMessages.Roles.RankInsufficient);
        }

        if (!PermissionEvaluator.HoldsAll(caller.Permissions, roleEffectivePermissions))
        {
            return Result.Failure(ErrorMessages.Roles.TargetPermissionsUnheld, ErrorType.Forbidden);
        }

        return Result.Success();
    }

    /// <summary>
    /// Whether the caller is assigned the role, matched by role id.
    /// </summary>
    private static bool HoldsRole(UserAuthority caller, ApplicationRole role)
        => caller.RoleIds.Contains(role.Id);

    /// <summary>
    /// Builds the <see cref="AuditActions.AdminSetRolePermissions"/> metadata: the role name under
    /// <c>role</c> (which the frontend renders as "Role: X") and the permissions the role grants
    /// after the change under <c>permissions</c>, in ordinal order so the recorded sets of
    /// successive events are directly comparable.
    /// </summary>
    /// <param name="roleName">The name of the role whose permissions were set.</param>
    /// <param name="grantedPermissions">The distinct permissions the role now grants.</param>
    /// <returns>The metadata JSON to store with the audit event.</returns>
    internal static string BuildSetPermissionsAuditMetadata(string? roleName,
        IEnumerable<string> grantedPermissions)
        => JsonSerializer.Serialize(new
        {
            role = roleName,
            permissions = grantedPermissions.Order(StringComparer.Ordinal).ToList()
        });
}
