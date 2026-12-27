namespace MyProject.Application.Tenancy;

/// <summary>
/// The kind of tenant scope an operation runs in. See <see cref="TenantScope"/>.
/// </summary>
public enum TenantScopeKind
{
    /// <summary>
    /// No scope has been established. This is the <c>default</c> value; consumers must treat it
    /// as "deny" and resolve no authority from it.
    /// </summary>
    Unresolved = 0,

    /// <summary>
    /// An authenticated legacy request uses the single-installation services.
    /// </summary>
    SingleTenant = 1,

    /// <summary>
    /// Trusted platform work that runs outside any request (for example recurring jobs).
    /// Only infrastructure code can enter this scope; request code never can.
    /// </summary>
    System = 2,

    /// <summary>
    /// The operation acts in one workspace. Entered only after the request scope middleware has
    /// verified an active membership in the routed workspace.
    /// </summary>
    Tenant = 3,

    /// <summary>A request for the caller's own account.</summary>
    Account = 4,

    /// <summary>A platform operation requiring explicit platform authorization.</summary>
    Platform = 5
}
