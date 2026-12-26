using System.ComponentModel.DataAnnotations;
using MyProject.Infrastructure.Features.Assistant.Options;

namespace MyProject.Component.Tests.Validation;

public class AssistantOptionsValidationTests
{
    private static List<ValidationResult> Validate(object instance)
    {
        var context = new ValidationContext(instance);
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(instance, context, results, validateAllProperties: true);
        return results;
    }

    [Fact]
    public void Defaults_AreValidAndOff()
    {
        var options = new AssistantOptions();

        Assert.Empty(Validate(options));
        Assert.False(options.Enabled);
        Assert.False(options.IsConfigured);
    }

    [Fact]
    public void EnabledWithoutKeyOrModel_StaysValid_ButNotConfigured()
    {
        // Missing credentials are a runtime state, never a startup failure
        var options = new AssistantOptions { Enabled = true };

        Assert.Empty(Validate(options));
        Assert.False(options.IsConfigured);
    }

    [Fact]
    public void KeyAndModel_AreConfigured()
    {
        var options = new AssistantOptions { ApiKey = "key", Model = "model" };

        Assert.True(options.IsConfigured);
    }

    [Theory]
    [InlineData("https://api.anthropic.com")]
    [InlineData("https://gateway.example.com/anthropic/")]
    [InlineData("http://localhost:17080")]
    [InlineData("http://127.0.0.1:17080")]
    public void BaseUrl_HttpsOrLoopback_NoErrors(string baseUrl)
    {
        var results = Validate(new AssistantOptions { BaseUrl = baseUrl });

        Assert.DoesNotContain(results, r => r.MemberNames.Contains(nameof(AssistantOptions.BaseUrl)));
    }

    [Theory]
    [InlineData("http://api.example.com")]
    [InlineData("ftp://api.example.com")]
    [InlineData("api.anthropic.com")]
    [InlineData("")]
    public void BaseUrl_PlainHttpOrRelative_ReturnsError(string baseUrl)
    {
        var results = Validate(new AssistantOptions { BaseUrl = baseUrl });

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(AssistantOptions.BaseUrl)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(121)]
    public void Timeout_OutOfRange_ReturnsError(int seconds)
    {
        var results = Validate(new AssistantOptions { Timeout = TimeSpan.FromSeconds(seconds) });

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(AssistantOptions.Timeout)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("low")]
    [InlineData("max")]
    public void Effort_EmptyOrKnown_NoErrors(string effort)
    {
        var results = Validate(new AssistantOptions { Effort = effort });

        Assert.DoesNotContain(results, r => r.MemberNames.Contains(nameof(AssistantOptions.Effort)));
    }

    [Theory]
    [InlineData("LOW")]
    [InlineData("extreme")]
    public void Effort_Unknown_ReturnsError(string effort)
    {
        var results = Validate(new AssistantOptions { Effort = effort });

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(AssistantOptions.Effort)));
    }

    [Theory]
    [InlineData(255)]
    [InlineData(64001)]
    public void MaxOutputTokens_OutOfRange_ReturnsError(int tokens)
    {
        var results = Validate(new AssistantOptions { MaxOutputTokens = tokens });

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(AssistantOptions.MaxOutputTokens)));
    }

    [Theory]
    [InlineData("https://user:pass@gateway.test")]
    [InlineData("https://gateway.test/?key=example")]
    [InlineData("https://gateway.test/#fragment")]
    [InlineData("http://gateway.test")]
    public void ApprovedProviders_RejectUnsafeDestinations(string url)
    {
        var options = new AssistantOptions
        {
            Providers = new() { ["Gateway"] = new AssistantDestination { BaseUrl = url, Models = ["approved"] } }
        };
        Assert.Contains(Validate(options), r => r.MemberNames.Contains(nameof(AssistantOptions.Providers)));
    }
}
