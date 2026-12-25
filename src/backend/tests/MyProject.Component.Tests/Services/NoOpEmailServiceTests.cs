using Microsoft.Extensions.Logging;
using MyProject.Application.Features.Email;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Email.Services;

namespace MyProject.Component.Tests.Services;

public class NoOpEmailServiceTests
{
    private const string Recipient = "user@test.com";
    private const string ResetLink = "https://app.test/reset-password?token=secret-reset-token";

    private readonly CapturingLogger<NoOpEmailService> _logger = new();
    private readonly NoOpEmailService _sut;

    public NoOpEmailServiceTests()
    {
        _sut = new NoOpEmailService(_logger);
    }

    private static EmailMessage CreateMessage(string? plainTextBody = $"Reset: {ResetLink}") =>
        new(Recipient, "Reset Your Password", $"<a href=\"{ResetLink}\">Reset</a>", plainTextBody);

    [Fact]
    public async Task SendEmailAsync_LogsDeliveryStatusWithoutSubject()
    {
        await _sut.SendEmailAsync(CreateMessage(), CancellationToken.None);

        Assert.Contains(_logger.Entries, e =>
            e.Level == LogLevel.Information && e.Message.Contains("Email not sent"));
        AssertNoLeak(_logger.Entries, "Reset Your Password");
    }

    [Theory]
    [InlineData("Reset: " + ResetLink)]
    [InlineData(null)]
    public async Task SendEmailAsync_NeverLogsRecipientOrBody(string? plainTextBody)
    {
        await _sut.SendEmailAsync(CreateMessage(plainTextBody), CancellationToken.None);

        AssertNoLeak(_logger.Entries, Recipient);
        AssertNoLeak(_logger.Entries, "secret-reset-token");
    }

    [Fact]
    public async Task SendEmailAsync_LogsBodyLengthsAtDebug()
    {
        var message = CreateMessage();

        await _sut.SendEmailAsync(message, CancellationToken.None);

        var entry = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Debug);
        Assert.Contains(entry.Values, v => v is { Key: "HtmlBodyLength" } && Equals(v.Value, message.HtmlBody.Length));
        Assert.Contains(entry.Values,
            v => v is { Key: "PlainTextBodyLength" } && Equals(v.Value, message.PlainTextBody?.Length));
    }

    private static void AssertNoLeak(IReadOnlyList<CapturedLogEntry> entries, string secret)
    {
        foreach (var entry in entries)
        {
            Assert.DoesNotContain(secret, entry.Message);
            Assert.DoesNotContain(entry.Values, v => v.Value?.ToString()?.Contains(secret) == true);
        }
    }
}
