using MyProject.Application.Tenancy;

namespace MyProject.Infrastructure.Tenancy;

/// <summary>
/// Scoped holder for the tenant scope of one unit of work. Starts as
/// <see cref="TenantScope.SingleTenant"/>, which is what every HTTP request sees. The job
/// dispatcher switches its own fresh DI scope to <see cref="TenantScope.System"/> through
/// <see cref="ITenantScopeSetter"/> before resolving any job.
/// <para>
/// The switch is one-way and set-once: once the scope has left its initial value it cannot be
/// changed again, so code running later in the same DI scope cannot re-scope it.
/// </para>
/// <para>
/// No <c>AsyncLocal</c>: the scope lives exactly as long as the DI scope that owns it, so it
/// cannot leak into unrelated work that happens to share an execution context.
/// </para>
/// </summary>
internal sealed class TenantContext : ITenantContext, ITenantScopeSetter
{
    /// <inheritdoc />
    public TenantScope Current { get; private set; } = TenantScope.SingleTenant;

    private bool _scopeSet;

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">Thrown when the scope was already set.</exception>
    void ITenantScopeSetter.SetScope(TenantScope scope)
    {
        if (_scopeSet)
        {
            throw new InvalidOperationException("The tenant scope of this unit of work has already been set.");
        }

        _scopeSet = true;
        Current = scope;
    }
}
