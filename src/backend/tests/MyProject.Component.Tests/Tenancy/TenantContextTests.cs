using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Jobs;
using MyProject.Infrastructure.Features.Jobs.Extensions;
using MyProject.Infrastructure.Telemetry;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Extensions;

namespace MyProject.Component.Tests.Tenancy;

public class TenantContextTests
{
    [Fact]
    public void NewContext_DefaultsToSingleTenant()
    {
        ITenantContext context = new TenantContext();

        Assert.Equal(TenantScope.SingleTenant, context.Current);
    }

    [Fact]
    public void SetScope_IsSetOnce()
    {
        var context = new TenantContext();
        ITenantScopeSetter setter = context;

        setter.SetScope(TenantScope.System);

        Assert.Throws<InvalidOperationException>(() => setter.SetScope(TenantScope.SingleTenant));
        Assert.Equal(TenantScope.System, context.Current);
    }

    [Fact]
    public void Registration_ResolvesSingleTenantPerScope_AndDoesNotExposeTheSetter()
    {
        using var provider = new ServiceCollection().AddTenantContext().BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.Equal(TenantScope.SingleTenant, scope.ServiceProvider.GetRequiredService<ITenantContext>().Current);
        Assert.Null(scope.ServiceProvider.GetService<ITenantScopeSetter>());
    }

    [Fact]
    public async Task JobDispatcher_RunsJobInSystemScope_WithoutAffectingOtherScopes()
    {
        var job = new ScopeCapturingJob();
        var services = new ServiceCollection()
            .AddLogging()
            .AddTenantContext()
            .AddMetrics()
            .AddSingleton<JobMetrics>();
        services.AddScoped<IRecurringJobDefinition>(sp => job.Bind(sp.GetRequiredService<ITenantContext>()));
        await using var provider = services.BuildServiceProvider();

        await ApplicationBuilderExtensions.RunJobAsync(provider, ScopeCapturingJob.Id);

        Assert.Equal(TenantScope.System, job.ObservedScope);
        using var requestScope = provider.CreateScope();
        Assert.Equal(TenantScope.SingleTenant,
            requestScope.ServiceProvider.GetRequiredService<ITenantContext>().Current);
    }

    [Fact]
    public async Task JobDispatcher_ContextWithoutSetter_RefusesToRunJob()
    {
        var job = new ScopeCapturingJob();
        var services = new ServiceCollection().AddLogging();
        services.AddScoped(_ => Substitute.For<ITenantContext>());
        services.AddScoped<IRecurringJobDefinition>(sp => job.Bind(sp.GetRequiredService<ITenantContext>()));
        await using var provider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApplicationBuilderExtensions.RunJobAsync(provider, ScopeCapturingJob.Id));
        Assert.Null(job.ObservedScope);
    }

    private sealed class ScopeCapturingJob : IRecurringJobDefinition
    {
        public const string Id = "scope-capturing-job";

        private ITenantContext? _context;

        public TenantScope? ObservedScope { get; private set; }

        public string JobId => Id;

        public string CronExpression => "0 0 * * *";

        public ScopeCapturingJob Bind(ITenantContext context)
        {
            _context = context;
            return this;
        }

        public Task ExecuteAsync()
        {
            ObservedScope = _context?.Current;
            return Task.CompletedTask;
        }
    }
}
