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
    /// The application runs as a single tenant. Every request sees this scope today.
    /// </summary>
    SingleTenant = 1,

    /// <summary>
    /// Trusted platform work that runs outside any request (for example recurring jobs).
    /// Only infrastructure code can enter this scope; request code never can.
    /// </summary>
    System = 2,

    /// <summary>
    /// Reserved for a future multi-tenant mode: the operation acts on behalf of one tenant.
    /// Never produced yet.
    /// </summary>
    Tenant = 3
}
