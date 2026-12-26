using System.ComponentModel.DataAnnotations;
using System.Net;

namespace MyProject.Infrastructure.Features.Assistant.Options;

/// <summary>
/// Server configuration of the read-only help assistant. Off by default. With <see cref="Enabled"/> set
/// but no <see cref="ApiKey"/> or <see cref="Model"/>, the app still starts and the assistant reports
/// itself as not configured; the runtime switch cannot turn it on until both are set.
/// </summary>
public sealed class AssistantOptions : IValidatableObject
{
    /// <summary>
    /// The configuration section name in appsettings.
    /// </summary>
    public const string SectionName = "Assistant";

    /// <summary>
    /// The longest provider timeout accepted, below the frontend proxy's default response timeout.
    /// </summary>
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The effort levels the provider accepts. An empty value omits the setting.
    /// </summary>
    private static readonly string[] AllowedEfforts = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>
    /// Gets whether the environment allows the assistant at all. When <c>false</c> the runtime switch
    /// cannot turn it on and no request reaches the provider.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// Gets the base URL of the Anthropic Messages API (or a compatible gateway). HTTPS is required
    /// except for a loopback host.
    /// </summary>
    public string BaseUrl { get; init; } = "https://api.anthropic.com";

    /// <summary>
    /// Gets the provider API key. Secret: set it through an environment variable or a secret store,
    /// never in a committed file. It is sent only in the provider request header.
    /// </summary>
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>
    /// Gets the model identifier sent to the provider and shown to users for attribution.
    /// </summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>
    /// Gets the maximum number of tokens the provider may generate for one answer.
    /// </summary>
    [Range(256, 64000)]
    public int MaxOutputTokens { get; init; } = 16000;

    /// <summary>
    /// Gets the effort level sent to the provider (<c>low</c> suits short help answers), or empty to omit it.
    /// </summary>
    public string Effort { get; init; } = "low";

    /// <summary>
    /// Gets how long one provider request may take before it is abandoned. The request is never retried.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets whether a provider key and model are set.
    /// </summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Model);

    /// <inheritdoc />
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttps && !(baseUri.Scheme == Uri.UriSchemeHttp && IsLoopback(baseUri))))
        {
            yield return new ValidationResult(
                "BaseUrl must be an absolute HTTPS URL (HTTP is allowed only for a loopback host).",
                [nameof(BaseUrl)]);
        }

        if (Timeout <= TimeSpan.Zero || Timeout > MaxTimeout)
        {
            yield return new ValidationResult(
                $"Timeout must be greater than zero and at most {MaxTimeout}.", [nameof(Timeout)]);
        }

        if (Effort.Length > 0 && !AllowedEfforts.Contains(Effort, StringComparer.Ordinal))
        {
            yield return new ValidationResult(
                $"Effort must be empty or one of: {string.Join(", ", AllowedEfforts)}.", [nameof(Effort)]);
        }
    }

    private static bool IsLoopback(Uri uri) =>
        uri.IsLoopback || (IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address));
}
