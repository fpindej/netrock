using Microsoft.Extensions.Logging;
using MyProject.Application.Features.Email;

namespace MyProject.Infrastructure.Features.Email.Services;

/// <summary>
/// A no-op email service that discards the email instead of sending it, logging only delivery status and body lengths.
/// Intended for development and testing environments where actual email delivery is not needed.
/// </summary>
internal class NoOpEmailService(ILogger<NoOpEmailService> logger) : IEmailService
{
    /// <inheritdoc />
    public Task SendEmailAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Email not sent (no-op)");
        logger.LogDebug("Email body lengths | HTML: {HtmlBodyLength}, plain text: {PlainTextBodyLength}",
            message.HtmlBody.Length, message.PlainTextBody?.Length);

        return Task.CompletedTask;
    }
}
