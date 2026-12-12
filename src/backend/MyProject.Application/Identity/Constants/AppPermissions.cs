using System.Reflection;

namespace MyProject.Application.Identity.Constants;

/// <summary>
/// Defines the atomic permission claim values used for fine-grained authorization.
/// <para>
/// Permissions are stored as <c>ClaimType = "permission"</c> in <c>AspNetRoleClaims</c>
/// and embedded in the JWT. The <see cref="All"/> collection is discovered via reflection
/// so that adding a new <c>public const string</c> field is sufficient - no manual registration required.
/// </para>
/// <para>
/// Roles with <c>GrantsAllPermissions</c> receive a single <see cref="Wildcard"/> claim in the JWT
/// instead of per-permission claims. The wildcard is evaluated by <c>PermissionEvaluator</c>.
/// </para>
/// </summary>
public static class AppPermissions
{
    /// <summary>
    /// The claim type used for permission claims in JWT tokens and role claims.
    /// </summary>
    public const string ClaimType = "permission";

    /// <summary>
    /// The wildcard permission claim value that grants every permission.
    /// Defined on the outer class deliberately: <see cref="All"/> is discovered from nested
    /// types only, so the wildcard can never leak into the persisted permission catalog.
    /// It is synthesized at token generation for grants-all roles and is never stored as a role claim.
    /// </summary>
    public const string Wildcard = "*";

    /// <summary>
    /// User management permissions.
    /// </summary>
    public static class Users
    {
        /// <summary>View user list and details in the admin panel.</summary>
        public const string View = "users.view";

        /// <summary>View unmasked PII (email, username, phone) in admin user endpoints.</summary>
        public const string ViewPii = "users.view_pii";

        /// <summary>Lock, unlock, and delete user accounts.</summary>
        public const string Manage = "users.manage";

        /// <summary>Assign and remove roles to/from users.</summary>
        public const string AssignRoles = "users.assign_roles";

        /// <summary>Disable two-factor authentication for user accounts.</summary>
        public const string ManageTwoFactor = "users.manage_2fa";
    }

    /// <summary>
    /// Role management permissions.
    /// </summary>
    public static class Roles
    {
        /// <summary>View the role list and details.</summary>
        public const string View = "roles.view";

        /// <summary>
        /// Create custom roles, and edit, delete or set the permissions of roles ranked below you
        /// when you hold every permission they grant. The description of a role you hold can
        /// always be edited.
        /// </summary>
        public const string Manage = "roles.manage";
    }

    /// <summary>
    /// OAuth provider management permissions.
    /// </summary>
    public static class OAuthProviders
    {
        /// <summary>View OAuth provider configurations.</summary>
        public const string View = "oauth_providers.view";

        /// <summary>Create, update, and manage OAuth provider configurations.</summary>
        public const string Manage = "oauth_providers.manage";
    }

    /// <summary>
    /// Job scheduling permissions.
    /// </summary>
    public static class Jobs
    {
        /// <summary>View scheduled jobs, execution history, and status.</summary>
        public const string View = "jobs.view";

        /// <summary>Trigger, pause, resume, and delete jobs.</summary>
        public const string Manage = "jobs.manage";
    }

    /// <summary>
    /// All defined permission values, discovered automatically from nested static class constants.
    /// Adding a new permission constant is sufficient - no manual registration required.
    /// </summary>
    public static readonly IReadOnlyList<string> All = DiscoverPermissions()
        .Select(p => p.Value)
        .ToList();

    /// <summary>
    /// All permission definitions grouped by category.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<PermissionDefinition>> ByCategory =
        DiscoverPermissions()
            .GroupBy(p => p.Category)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<PermissionDefinition>)g.ToList());

    private static List<PermissionDefinition> DiscoverPermissions()
    {
        var permissions = new List<PermissionDefinition>();

        foreach (var nestedType in typeof(AppPermissions).GetNestedTypes(BindingFlags.Public | BindingFlags.Static))
        {
            var category = nestedType.Name;
            var fields = nestedType.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
                .Where(f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string));

            foreach (var field in fields)
            {
                var value = (string)field.GetRawConstantValue()!;
                permissions.Add(new PermissionDefinition(value, category));
            }
        }

        return permissions;
    }
}
