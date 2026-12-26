namespace MyProject.Application.Tenancy;

/// <summary>
/// Provides the tenant scope of the current unit of work (an HTTP request or a job execution).
/// <para>
/// Read-only by design: application and request code can observe the scope but never change it.
/// Only authenticated legacy requests enter <see cref="TenantScope.SingleTenant"/>, and only
/// admitted workspace members enter a <see cref="TenantScopeKind.Tenant"/> scope.
/// The dispatcher runs recurring jobs in <see cref="TenantScope.System"/>. All other work starts unresolved.
/// </para>
/// </summary>
public interface ITenantContext
{
    /// <summary>
    /// Gets the tenant scope of the current unit of work.
    /// </summary>
    TenantScope Current { get; }
}
