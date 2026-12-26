using MyProject.Application.Tenancy;

namespace MyProject.Infrastructure.Tenancy;

/// <summary>
/// Changes the tenant scope of the current DI scope. Internal to Infrastructure and deliberately
/// not registered in DI, so request code cannot inject it and cannot enter
/// <see cref="TenantScope.System"/>.
/// <para>
/// Only the request middleware and recurring job dispatcher may set a scope.
/// Architecture tests reserve the system scope for the dispatcher.
/// </para>
/// </summary>
internal interface ITenantScopeSetter
{
    /// <summary>
    /// Sets the tenant scope for the remainder of the current DI scope. Can be called at most
    /// once per DI scope; a second call throws <see cref="InvalidOperationException"/>.
    /// </summary>
    /// <param name="scope">The scope to apply.</param>
    void SetScope(TenantScope scope);
}
