namespace MyProject.Application.Identity.Constants;

/// <summary>
/// Declarative definition of a built-in application role. The seeder upserts these definitions
/// into the database at startup; at runtime services read the persisted role metadata columns,
/// making the database the single source of truth for role behavior. The seeder validates the
/// definitions before seeding and refuses to start when they break an invariant (for example a
/// grants-all definition that is not platform-scope).
/// </summary>
/// <param name="Name">The role name (e.g. <c>"Admin"</c>).</param>
/// <param name="Description">An optional human-readable description of the role's purpose.</param>
/// <param name="Rank">
/// The hierarchy rank. Higher rank means more authority. The seeder converges the stored rank of
/// the built-in role to this value; custom roles start at rank 0.
/// </param>
/// <param name="Scope">
/// The role's authority scope. Platform definitions must be system roles that outrank every tenant
/// definition; tenant definitions may not list platform-scope default permissions.
/// </param>
/// <param name="IsSystem">Whether the role is a built-in system role that cannot be renamed or deleted.</param>
/// <param name="GrantsAllPermissions">
/// Whether the role implicitly grants every permission via a single wildcard claim. Only allowed on
/// platform-scope definitions, which then carry the highest rank of all definitions.
/// </param>
/// <param name="DefaultPermissions">
/// The permission claim values seeded for the role. Seeding never removes a permission granted at
/// runtime, with one exception: platform-scope permissions found on a tenant-scope role are revoked
/// at startup.
/// </param>
public sealed record RoleDefinition(
    string Name,
    string? Description,
    int Rank,
    RoleScope Scope,
    bool IsSystem,
    bool GrantsAllPermissions,
    IReadOnlyList<string> DefaultPermissions);
