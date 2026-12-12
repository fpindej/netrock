namespace MyProject.Application.Identity.Constants;

/// <summary>
/// Defines the application role names used for authorization.
/// <para>
/// All role assignment and lookup should reference these constants instead of inline string literals.
/// ASP.NET Identity normalizes role names to uppercase for comparison, but the constant
/// values defined here use PascalCase for display purposes.
/// </para>
/// <para>
/// Roles follow a strict hierarchy: <c>Superuser</c> (rank 300) &gt; <c>Admin</c> (rank 200) &gt;
/// <c>User</c> (rank 100). The ranks are gapped so custom roles can sit between them: a custom role
/// starts at rank 0 (a permission bundle with no hierarchy authority) and an administrator may give
/// it a rank below their own and below every platform role's rank, for example 150 for a support
/// role that outranks plain users.
/// A caller can only manage users whose highest role rank is strictly lower than their own.
/// Built-in rank and other role metadata are authored in <see cref="Definitions"/>, seeded and
/// converged into the database at startup, and read from the database at runtime; the stored rank is
/// the only rank any check reads.
/// </para>
/// <para>
/// <c>Superuser</c> is the platform operator: the only <see cref="RoleScope.Platform"/> role, and the
/// only role that grants all permissions. <c>Admin</c>, <c>User</c> and every custom role are
/// <see cref="RoleScope.Tenant"/> roles.
/// </para>
/// </summary>
public static class AppRoles
{
    /// <summary>
    /// The default role assigned to all registered users.
    /// </summary>
    public const string User = "User";

    /// <summary>
    /// The administrative role with elevated privileges for user and role management.
    /// </summary>
    public const string Admin = "Admin";

    /// <summary>
    /// The platform operator role and the highest-level administrative role. Superusers can manage
    /// every user who does not hold this role, including admins. Nobody outranks it, so the API never
    /// assigns it: operators are created by seeding (<c>Seed:Users</c>).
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
            "Full access to every feature. Permissions are implicit and cannot be edited.",
            Rank: 300,
            Scope: RoleScope.Platform,
            IsSystem: true,
            GrantsAllPermissions: true,
            DefaultPermissions: []),
        new(
            Admin,
            "User and role administration with explicitly granted permissions.",
            Rank: 200,
            Scope: RoleScope.Tenant,
            IsSystem: true,
            GrantsAllPermissions: false,
            // Admin gets user management + role viewing by default.
            // Roles.Manage is deliberately excluded - by default only the platform operator role
            // (Superuser), which grants every permission, can create/edit/delete roles.
            DefaultPermissions:
            [
                AppPermissions.Users.View,
                AppPermissions.Users.Manage,
                AppPermissions.Users.AssignRoles,
                AppPermissions.Roles.View
            ]),
        new(
            User,
            "Standard account with access to personal features only.",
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
