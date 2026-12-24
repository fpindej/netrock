using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using MyProject.Application.Cookies.Constants;
using MyProject.Infrastructure.Cookies;

namespace MyProject.Component.Tests.Services;

public class CookieServiceTests
{
    private readonly DefaultHttpContext _httpContext = new();
    private readonly CookieService _sut;

    public CookieServiceTests()
    {
        _sut = new CookieService(new HttpContextAccessor { HttpContext = _httpContext });
    }

    // Browsers silently drop a __Host- cookie unless it is Secure, has Path=/ and has no Domain.
    [Fact]
    public void SetSecureCookie_ExternalAuthState_MeetsHostPrefixRequirements()
    {
        _sut.SetSecureCookie(CookieNames.ExternalAuthState, "hash");

        var cookie = GetSetCookie();
        Assert.Equal("__Host-OAUTH-STATE", cookie.Name.Value);
        Assert.Equal("hash", cookie.Value.Value);
        Assert.True(cookie.HttpOnly);
        Assert.Null(cookie.Expires);
        AssertHostPrefixAttributes(cookie);
    }

    [Fact]
    public void DeleteCookie_ExternalAuthState_MeetsHostPrefixRequirements()
    {
        _sut.DeleteCookie(CookieNames.ExternalAuthState);

        var cookie = GetSetCookie();
        Assert.Equal(DateTimeOffset.UnixEpoch, cookie.Expires);
        AssertHostPrefixAttributes(cookie);
    }

    private SetCookieHeaderValue GetSetCookie() =>
        SetCookieHeaderValue.Parse(Assert.Single(_httpContext.Response.Headers.SetCookie));

    private static void AssertHostPrefixAttributes(SetCookieHeaderValue cookie)
    {
        Assert.True(cookie.Secure);
        Assert.Equal("/", cookie.Path.Value);
        Assert.False(cookie.Domain.HasValue);
    }
}
