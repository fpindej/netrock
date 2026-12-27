using Microsoft.AspNetCore.Http;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Simulates account-scoped requests on substituted contexts: the scope stays unresolved and the JWT session
/// validation has accepted a session for the caller's current user ID. Other work keeps the configured scope.
/// </summary>
internal sealed class AccountRequest
{
    private readonly DefaultHttpContext _context = new();
    private readonly ITenantContext _tenant;
    private readonly IUserContext _user;

    /// <param name="tenant">Substituted tenant context whose scope is switched for the duration of a call.</param>
    /// <param name="user">Substituted user context whose current ID the validated session carries.</param>
    public AccountRequest(ITenantContext tenant, IUserContext user)
    {
        _tenant = tenant;
        _user = user;
        Accessor.HttpContext.Returns(_context);
    }

    /// <summary>The accessor to pass to services that read the validated session. Outside a call it has none.</summary>
    public IHttpContextAccessor Accessor { get; } = Substitute.For<IHttpContextAccessor>();

    /// <summary>Runs one call as an account request, then restores the previous scope and removes the session.</summary>
    /// <param name="call">The service call.</param>
    public async Task<T> RunAsync<T>(Func<Task<T>> call)
    {
        var previous = _tenant.Current;
        _tenant.Current.Returns(default(TenantScope));
        _context.Features.Set(new ValidatedSession(_user.UserId ?? Guid.Empty, Guid.NewGuid(), "stamp"));
        try
        {
            return await call();
        }
        finally
        {
            _context.Features.Set<ValidatedSession>(null);
            _tenant.Current.Returns(previous);
        }
    }
}
