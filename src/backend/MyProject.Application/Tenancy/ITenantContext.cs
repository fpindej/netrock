namespace MyProject.Application.Tenancy;

/// <summary>
/// Provides the tenant scope of the current unit of work (an HTTP request or a job execution).
/// <para>
/// Read-only by design: application and request code can observe the scope but never change it.
/// Requests always see <see cref="TenantScope.SingleTenant"/> today; the job dispatcher runs
/// recurring jobs in <see cref="TenantScope.System"/>.
/// </para>
/// </summary>
public interface ITenantContext
{
    /// <summary>
    /// Gets the tenant scope of the current unit of work.
    /// </summary>
    TenantScope Current { get; }
}
