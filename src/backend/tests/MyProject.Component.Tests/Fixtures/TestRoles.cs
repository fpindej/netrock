using Microsoft.AspNetCore.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Builds <see cref="ApplicationRole"/> instances for test fixtures.
/// System roles copy their metadata (rank, scope, flags, description) from
/// <see cref="AppRoles.Definitions"/> so fixtures can never drift from the declarative source.
/// Unknown names produce a tenant-scope custom role with rank 0 and no flags.
/// </summary>
internal static class TestRoles
{
    /// <summary>
    /// Creates a role named <paramref name="name"/> with metadata taken from
    /// <see cref="AppRoles.Definitions"/> when the name matches a system role.
    /// </summary>
    /// <param name="name">The role name.</param>
    /// <param name="id">An optional fixed role id; a new one is generated when omitted.</param>
    public static ApplicationRole Create(string name, Guid? id = null)
    {
        var definition = AppRoles.Definitions.SingleOrDefault(d => d.Name == name);

        return new ApplicationRole
        {
            Id = id ?? Guid.NewGuid(),
            Name = name,
            NormalizedName = name.ToUpperInvariant(),
            Description = definition?.Description,
            IsSystem = definition?.IsSystem ?? false,
            Rank = definition?.Rank ?? 0,
            Scope = definition?.Scope ?? RoleScope.Tenant,
            GrantsAllPermissions = definition?.GrantsAllPermissions ?? false
        };
    }

    /// <summary>Builds a synthetic platform role at the named fixture's rank, without changing production seeds.</summary>
    public static ApplicationRole CreatePlatform(string name, Guid? id = null)
    {
        var role = Create(name, id);
        role.Scope = RoleScope.Platform;
        return role;
    }

    /// <summary>
    /// Adds a synthetic rank-zero operator role and optionally assigns it to an existing account.
    /// The low rank lets service tests reach the operator guard past the caller hierarchy check.
    /// </summary>
    public static Guid AddOperatorRole(MyProjectDbContext db, Guid? holderId = null)
    {
        var role = Create("Owner");
        role.Scope = RoleScope.Platform;
        role.GrantsAllPermissions = true;
        db.Roles.Add(role);
        if (holderId is { } id)
        {
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = role.Id });
        }

        return role.Id;
    }

    /// <summary>
    /// Creates a role via <see cref="Create(string, Guid?)"/> and persists it to the given
    /// InMemory context so services that read role metadata from the database can resolve it.
    /// </summary>
    /// <param name="dbContext">The test database context.</param>
    /// <param name="name">The role name.</param>
    /// <param name="id">An optional fixed role id; a new one is generated when omitted.</param>
    public static ApplicationRole Seed(MyProjectDbContext dbContext, string name, Guid? id = null)
    {
        var role = Create(name, id);
        dbContext.Roles.Add(role);
        dbContext.SaveChanges();
        return role;
    }

    /// <summary>
    /// Seeds a role, assigns it to the given user, and optionally attaches permission claims,
    /// so database-driven rank, escalation, and lockout checks can resolve the assignment.
    /// </summary>
    /// <param name="dbContext">The test database context.</param>
    /// <param name="userId">The user the role is assigned to.</param>
    /// <param name="name">The role name.</param>
    /// <param name="permissions">Permission claim values granted by the role.</param>
    public static ApplicationRole SeedAssigned(MyProjectDbContext dbContext, Guid userId, string name,
        params string[] permissions)
    {
        return Assign(dbContext, userId, Create(name), permissions);
    }

    /// <summary>Assigns a synthetic platform role to exercise platform-only account management.</summary>
    public static ApplicationRole SeedPlatformAssigned(MyProjectDbContext dbContext, Guid userId, string name,
        params string[] permissions) => Assign(dbContext, userId, CreatePlatform(name), permissions);

    private static ApplicationRole Assign(MyProjectDbContext dbContext, Guid userId, ApplicationRole role,
        string[] permissions)
    {
        dbContext.Roles.Add(role);
        dbContext.UserRoles.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = role.Id });

        foreach (var permission in permissions)
        {
            dbContext.RoleClaims.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = role.Id,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = permission
            });
        }

        dbContext.SaveChanges();
        return role;
    }
}
