namespace MyProject.Application.Tenancy;

/// <summary>
/// Identifies the tenant scope an operation runs in. Instances can only be obtained from the
/// factories, so a <see cref="TenantScopeKind.Tenant"/> scope always carries a tenant id and
/// no other kind ever does.
/// <para>
/// <c>default(TenantScope)</c> is <see cref="TenantScopeKind.Unresolved"/>. Code that resolves
/// authority or filters data by scope must deny on an unresolved scope rather than fall back
/// to a permissive default.
/// </para>
/// <para>
/// Multitenancy seam: in single-tenant mode requests run in <see cref="SingleTenant"/> and
/// recurring jobs in <see cref="System"/>. Enqueued background work, such as email delivery, runs
/// in the default <see cref="SingleTenant"/> scope too, until the enqueuer's scope is carried into
/// the job. Once tenants exist, request middleware sets a <see cref="ForTenant"/> scope from the
/// access token's tenant and the request default becomes <see cref="TenantScopeKind.Unresolved"/>;
/// nothing in the application produces a tenant scope yet.
/// </para>
/// </summary>
public readonly record struct TenantScope
{
    private TenantScope(TenantScopeKind kind, Guid? tenantId)
    {
        Kind = kind;
        TenantId = tenantId;
    }

    /// <summary>
    /// Gets the kind of scope.
    /// </summary>
    public TenantScopeKind Kind { get; }

    /// <summary>
    /// Gets the tenant id. Non-null only when <see cref="Kind"/> is <see cref="TenantScopeKind.Tenant"/>.
    /// </summary>
    public Guid? TenantId { get; }

    /// <summary>
    /// Gets the scope used by every request while the application runs as a single tenant.
    /// </summary>
    public static TenantScope SingleTenant { get; } = new(TenantScopeKind.SingleTenant, null);

    /// <summary>
    /// Gets the scope for trusted platform work outside a request, such as recurring jobs.
    /// </summary>
    public static TenantScope System { get; } = new(TenantScopeKind.System, null);

    /// <summary>
    /// Creates a scope for a single tenant. Reserved for future multi-tenant mode.
    /// </summary>
    /// <param name="tenantId">The tenant id; must not be <see cref="Guid.Empty"/>.</param>
    /// <returns>A <see cref="TenantScopeKind.Tenant"/> scope for the given tenant.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="tenantId"/> is empty.</exception>
    public static TenantScope ForTenant(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant scope requires a non-empty tenant id.", nameof(tenantId));
        }

        return new TenantScope(TenantScopeKind.Tenant, tenantId);
    }
}
