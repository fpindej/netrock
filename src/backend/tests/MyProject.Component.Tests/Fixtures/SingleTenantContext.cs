using MyProject.Application.Tenancy;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>Simulates a legacy request after the request scope middleware has run.</summary>
internal sealed class SingleTenantContext : ITenantContext
{
    public TenantScope Current => TenantScope.SingleTenant;
}
