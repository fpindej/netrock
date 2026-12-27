using MyProject.Application.Tenancy;

namespace MyProject.Unit.Tests.Application;

public class TenantScopeTests
{
    [Fact]
    public void Default_IsUnresolvedWithoutTenant()
    {
        var scope = default(TenantScope);

        Assert.Equal(TenantScopeKind.Unresolved, scope.Kind);
        Assert.Null(scope.TenantId);
    }

    [Fact]
    public void Unresolved_IsTheZeroEnumValue()
    {
        Assert.Equal(0, (int)TenantScopeKind.Unresolved);
        Assert.False(Enum.IsDefined((TenantScopeKind)1));
        Assert.Equal(2, (int)TenantScopeKind.System);
        Assert.Equal(3, (int)TenantScopeKind.Tenant);
    }

    [Fact]
    public void AccountAndPlatform_HaveNoTenant()
    {
        Assert.Equal(TenantScopeKind.Account, TenantScope.Account.Kind);
        Assert.Null(TenantScope.Account.TenantId);
        Assert.Equal(TenantScopeKind.Platform, TenantScope.Platform.Kind);
        Assert.Null(TenantScope.Platform.TenantId);
    }

    [Fact]
    public void System_HasSystemKindAndNoTenant()
    {
        Assert.Equal(TenantScopeKind.System, TenantScope.System.Kind);
        Assert.Null(TenantScope.System.TenantId);
    }

    [Fact]
    public void ForTenant_CarriesTenantId()
    {
        var tenantId = Guid.NewGuid();

        var scope = TenantScope.ForTenant(tenantId);

        Assert.Equal(TenantScopeKind.Tenant, scope.Kind);
        Assert.Equal(tenantId, scope.TenantId);
    }

    [Fact]
    public void ForTenant_EmptyGuid_Throws()
    {
        Assert.Throws<ArgumentException>(() => TenantScope.ForTenant(Guid.Empty));
    }

    [Fact]
    public void Equality_IsByValue()
    {
        var tenantId = Guid.NewGuid();

        Assert.Equal(TenantScope.ForTenant(tenantId), TenantScope.ForTenant(tenantId));
        Assert.NotEqual(TenantScope.ForTenant(tenantId), TenantScope.ForTenant(Guid.NewGuid()));
        Assert.NotEqual(TenantScope.Account, TenantScope.System);
        Assert.NotEqual(default, TenantScope.Account);
    }

    [Fact]
    public void Properties_AreGetOnly_SoScopesCannotBeForged()
    {
        // Get-only properties (no init accessor) mean `with { Kind = ... }` cannot compile,
        // so an account scope can never be turned into System or Tenant.
        foreach (var property in typeof(TenantScope).GetProperties())
        {
            Assert.Null(property.SetMethod);
        }
    }

    [Fact]
    public void Constructors_ArePrivate()
    {
        Assert.DoesNotContain(typeof(TenantScope).GetConstructors(), c => c.GetParameters().Length > 0);
    }
}
