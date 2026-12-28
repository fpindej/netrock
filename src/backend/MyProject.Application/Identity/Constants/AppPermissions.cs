using System.Reflection;

namespace MyProject.Application.Identity.Constants;

/// <summary>
/// Defines the atomic permission claim values used for fine-grained authorization.
/// <para>
/// Permissions are stored as <c>ClaimType = "permission"</c> in <c>AspNetRoleClaims</c>
/// and never embedded in access tokens. The <see cref="All"/> collection is discovered via reflection
/// so that adding a new <c>public const string</c> field is sufficient - no manual registration required.
/// </para>
/// <para>
/// Every nested class declares the <see cref="RoleScope"/> of its permissions with
/// <see cref="PermissionScopeAttribute"/>. There is no default: discovery throws when a class lacks
/// the attribute. Platform-scope permissions (<see cref="Platform"/>) are only effective on
/// platform-scope roles.
/// </para>
/// <para>
/// Authentication restores permission claims from the database for each request's declared scope.
/// On single-installation (legacy) requests a platform-operator role (platform scope with
/// <c>GrantsAllPermissions</c>) yields a single <see cref="Wildcard"/> claim, evaluated by
/// <c>PermissionEvaluator</c>. Platform requests receive the platform permissions by name instead.
/// </para>
/// </summary>
public static class AppPermissions
{
    /// <summary>
    /// The claim type used for permission role claims and the request principal's restored permission claims.
    /// </summary>
    public const string ClaimType = "permission";

    /// <summary>
    /// The wildcard permission claim value that grants every permission.
    /// Defined on the outer class deliberately: <see cref="All"/> is discovered from nested
    /// types only, so the wildcard can never leak into the persisted permission catalog.
    /// It is synthesized per legacy request for platform-operator roles and is never stored as a role claim
    /// or issued in an access token.
    /// </summary>
    public const string Wildcard = "*";

    /// <summary>Global account administration. Legacy users.* grants cannot authorize these operations.</summary>
    [PermissionScope(RoleScope.Platform)]
    public static class PlatformUsers
    {
        /// <summary>List accounts and view their details.</summary>
        public const string View = "platform.users.view";

        /// <summary>See unmasked account information and platform audit metadata.</summary>
        public const string ViewPii = "platform.users.view_pii";

        /// <summary>Create, lock, unlock and delete global accounts.</summary>
        public const string Manage = "platform.users.manage";

        /// <summary>Manage platform role assignments.</summary>
        public const string AssignRoles = "platform.users.assign_roles";

        /// <summary>Disable two-factor authentication for a global account.</summary>
        public const string ManageTwoFactor = "platform.users.manage_2fa";
    }

    /// <summary>Platform role administration. Workspace roles have their own permission boundary.</summary>
    [PermissionScope(RoleScope.Platform)]
    public static class PlatformRoles
    {
        /// <summary>View platform roles and their permissions.</summary>
        public const string View = "platform.roles.view";

        /// <summary>Manage lower-ranked platform roles within the caller's authority.</summary>
        public const string Manage = "platform.roles.manage";
    }

    /// <summary>
    /// User management permissions.
    /// </summary>
    [PermissionScope(RoleScope.Tenant)]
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
    [PermissionScope(RoleScope.Tenant)]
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
    [PermissionScope(RoleScope.Platform)]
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
    [PermissionScope(RoleScope.Platform)]
    public static class Jobs
    {
        /// <summary>View scheduled jobs, execution history, and status.</summary>
        public const string View = "jobs.view";

        /// <summary>Trigger, pause, resume, and delete jobs.</summary>
        public const string Manage = "jobs.manage";
    }

    /// <summary>
    /// Audit log permissions.
    /// </summary>
    [PermissionScope(RoleScope.Platform)]
    public static class Audit
    {
        /// <summary>
        /// View the audit log across all users. Platform scope: the log spans every account, so it
        /// bypasses the per-user rank check that guards a single user's audit trail.
        /// </summary>
        public const string View = "audit.view";
    }

    /// <summary>
    /// Assistant permissions. The assistant also needs server configuration: without a configured
    /// provider the permission grants nothing.
    /// </summary>
    [PermissionScope(RoleScope.Tenant)]
    public static class Assistant
    {
        /// <summary>Ask the read-only product help assistant questions.</summary>
        public const string Use = "assistant.use";
        /// <summary>Save and manage private conversations.</summary>
        public const string History = "assistant.history";
        /// <summary>Use a personal key on approved connections.</summary>
        public const string PersonalKeys = "assistant.personal_keys";
        /// <summary>Charge approved assistant requests to the current workspace.</summary>
        public const string WorkspaceKeys = "assistant.workspace_keys";
        /// <summary>Use higher-cost models.</summary>
        public const string Premium = "assistant.premium";
        /// <summary>Use restricted models.</summary>
        public const string Restricted = "assistant.restricted";
        /// <summary>Read explicitly requested application context.</summary>
        public const string Tools = "assistant.tools";
        /// <summary>Confirm supported actions.</summary>
        public const string Actions = "assistant.actions";
    }

    /// <summary>Administration delegated locally by a workspace owner.</summary>
    [PermissionScope(RoleScope.Tenant)]
    public static class WorkspaceMembers
    {
        /// <summary>Manage assignments and access below the level of the granting role.</summary>
        public const string Manage = "workspace.members.manage";
    }

    /// <summary>Platform provisioning and recovery, independent of workspace membership.</summary>
    [PermissionScope(RoleScope.Platform)]
    public static class Workspaces
    {
        /// <summary>Manage the directory as an eligible operator. Never grants workspace access.</summary>
        public const string Manage = "workspaces.manage";
    }

    /// <summary>
    /// Platform operator recovery permissions. Platform scope: recovery restores access to the whole platform.
    /// The permission only opens the route; the recovery service decides from the database.
    /// </summary>
    [PermissionScope(RoleScope.Platform)]
    public static class PlatformOperators
    {
        /// <summary>
        /// List administratively locked platform operators and restore one as another eligible operator with a recent
        /// verified sign-in.
        /// </summary>
        public const string Recover = "platform_operators.recover";
    }

    /// <summary>
    /// Assistant settings permissions. Platform scope: the switch turns the assistant on or off for
    /// every user.
    /// </summary>
    [PermissionScope(RoleScope.Platform)]
    public static class AssistantSettings
    {
        /// <summary>View the assistant switch and turn the assistant on or off at runtime.</summary>
        public const string Manage = "assistant_settings.manage";
    }

    /// <summary>
    /// Every permission discovered from the nested classes. Declared before the members derived
    /// from it, because static field initializers run in textual order.
    /// </summary>
    private static readonly IReadOnlyList<PermissionDefinition> Discovered = DiscoverPermissions();

    /// <summary>
    /// All defined permission values, discovered automatically from nested static class constants.
    /// Adding a new permission constant is sufficient - no manual registration required.
    /// </summary>
    public static readonly IReadOnlyList<string> All = Discovered
        .Select(p => p.Value)
        .ToList();

    /// <summary>
    /// All permission definitions grouped by category. Every category has exactly one scope.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<PermissionDefinition>> ByCategory =
        Discovered
            .GroupBy(p => p.Category)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<PermissionDefinition>)g.ToList());

    /// <summary>
    /// The platform-scope permission values. They are only effective on platform-scope roles: a
    /// tenant-scope role can neither be granted one nor make a stored one effective.
    /// </summary>
    public static readonly IReadOnlyList<string> Platform = Discovered
        .Where(p => p.Scope == RoleScope.Platform)
        .Select(p => p.Value)
        .ToList();

    /// <summary>
    /// The scope of every defined permission, keyed by permission value (ordinal).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, RoleScope> ScopeByPermission = Discovered
        .ToDictionary(p => p.Value, p => p.Scope, StringComparer.Ordinal);

    /// <summary>
    /// Returns the scope of a defined permission.
    /// <para>
    /// Only for values already known to be defined (API inputs are validated against
    /// <see cref="All"/> first). Stored data must never reach this method: readers of stored role
    /// claims decide by set membership, so an unknown stored value stays inert instead of throwing.
    /// </para>
    /// </summary>
    /// <param name="permission">A permission value from <see cref="All"/>.</param>
    /// <returns>The scope declared by the permission's category.</returns>
    /// <exception cref="ArgumentException"><paramref name="permission"/> is not a defined permission.</exception>
    public static RoleScope GetScope(string permission)
        => ScopeByPermission.TryGetValue(permission, out var scope)
            ? scope
            : throw new ArgumentException($"'{permission}' is not a defined permission.", nameof(permission));

    private static List<PermissionDefinition> DiscoverPermissions()
    {
        var permissions = new List<PermissionDefinition>();

        foreach (var nestedType in typeof(AppPermissions).GetNestedTypes(BindingFlags.Public | BindingFlags.Static))
        {
            var category = nestedType.Name;
            var scope = nestedType.GetCustomAttribute<PermissionScopeAttribute>()?.Scope
                ?? throw new InvalidOperationException(
                    $"Permission class AppPermissions.{category} must declare its scope with [PermissionScope].");
            var fields = nestedType.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
                .Where(f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string));

            foreach (var field in fields)
            {
                var value = (string)field.GetRawConstantValue()!;
                permissions.Add(new PermissionDefinition(value, category, scope));
            }
        }

        return permissions;
    }
}
