namespace MyProject.Application.Identity.Constants;

/// <summary>
/// Defines the application role names used for authorization.
/// <para>
/// All role assignment and lookup should reference these constants instead of inline string literals.
/// ASP.NET Identity normalizes role names to uppercase for comparison, but the constant
/// values defined here use PascalCase for display purposes.
/// </para>
/// <para>
/// The platform hierarchy uses only platform roles. <c>Superuser</c> has rank 300.
/// A custom platform role starts at rank zero and can be placed below its manager.
/// The legacy <c>Admin</c> and <c>User</c> definitions are retained for upgrades.
/// Their ranks and grants confer no platform authority or workspace membership.
/// Workspace permissions come from roles assigned to a membership in that workspace.
/// </para>
/// </summary>
public static class AppRoles
{
    /// <summary>Legacy Identity role. New registrations do not receive a platform role.</summary>
    public const string User = "User";

    /// <summary>Legacy Identity role. Workspace ownership is a separate membership attribute.</summary>
    public const string Admin = "Admin";

    /// <summary>
    /// Highest platform role. Nobody outranks it, so operators come from seeding (<c>Seed:Users</c>).
    /// </summary>
    public const string Superuser = "Superuser";

    /// <summary>
    /// Declarative definitions of the built-in system roles: name, description, hierarchy rank,
    /// scope, flags, and default permissions. The startup seeder upserts these into the database,
    /// which is the runtime source of truth for role metadata.
    /// </summary>
    public static readonly IReadOnlyList<RoleDefinition> Definitions =
    [
        new(
            Superuser,
            "Full platform administration. Workspace access requires a separate membership.",
            Rank: 300,
            Scope: RoleScope.Platform,
            IsSystem: true,
            GrantsAllPermissions: true,
            DefaultPermissions: []),
        new(
            Admin,
            "Legacy account role retained for workspace upgrades.",
            Rank: 200,
            Scope: RoleScope.Tenant,
            IsSystem: true,
            GrantsAllPermissions: false,
            // Preserve legacy inputs for cutover. The workspace allowlist excludes users.*.
            DefaultPermissions:
            [
                AppPermissions.Users.View,
                AppPermissions.Users.Manage,
                AppPermissions.Users.AssignRoles,
                AppPermissions.Roles.View
            ]),
        new(
            User,
            "Legacy user role retained for workspace upgrades.",
            Rank: 100,
            Scope: RoleScope.Tenant,
            IsSystem: true,
            GrantsAllPermissions: false,
            DefaultPermissions: [])
    ];

    /// <summary>
    /// All built-in role names, derived from <see cref="Definitions"/>.
    /// Adding a new <see cref="RoleDefinition"/> is sufficient - no manual registration required.
    /// </summary>
    public static readonly IReadOnlyList<string> All = Definitions
        .Select(d => d.Name)
        .ToList();
}
