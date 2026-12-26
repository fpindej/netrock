using System.ComponentModel.DataAnnotations;
using System.Net;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;

namespace MyProject.Infrastructure.Features.Assistant.Options;

/// <summary>
/// Server restrictions and default connection for the read-only help assistant. Off by default.
/// Operators may select approved models and store a key without changing the environment.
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

    /// <summary>Allow users with the additional permission to supply their own key.</summary>
    public bool AllowPersonalKeys { get; init; }
    /// <summary>Enable explicit tool reads for permitted users.</summary>
    public bool AllowTools { get; init; }
    /// <summary>Enable confirmed mutations through registered tools.</summary>
    public bool AllowActions { get; init; }
    /// <summary>Dedicated secret supplied by a deployment secret store.</summary>
    public string EncryptionKey { get; init; } = string.Empty;
    /// <summary>Wire format used by the approved endpoint.</summary>
    public string Protocol { get; init; } = "Anthropic";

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
    public int MaxOutputTokens { get; init; } = 2048;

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

    /// <summary>Reserved name for the environment connection.</summary>
    internal const string DefaultProvider = "Default";

    /// <summary>Additional approved Messages-compatible destinations, keyed by public provider name.</summary>
    public Dictionary<string, AssistantDestination> Providers { get; init; } = [];

    /// <summary>Exact server allow-list, including the original environment connection.</summary>
    internal Dictionary<string, AssistantDestination> Catalog()
    {
        var catalog = new Dictionary<string, AssistantDestination>(Providers, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(Model))
        {
            catalog[DefaultProvider] = new AssistantDestination { BaseUrl = BaseUrl, Models = [Model], Protocol = Protocol };
        }
        return catalog;
    }

    /// <inheritdoc />
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var (name, destination) in Providers)
        {
            if (name.Equals(DefaultProvider, StringComparison.OrdinalIgnoreCase) || !ValidId(name)
                || destination.Models.Length == 0 || !destination.Models.All(ValidId)
                || destination.Models.Distinct(StringComparer.Ordinal).Count() != destination.Models.Length
                || destination.Protocol is not ("Anthropic" or "OpenAI")
                || destination.PremiumModels.Concat(destination.RestrictedModels).Except(destination.Models, StringComparer.Ordinal).Any()
                || !ValidUrl(destination.BaseUrl))
            {
                yield return new ValidationResult("Invalid assistant provider, destination or model.", [nameof(Providers)]);
            }
        }

        // The SDK imports process-wide headers even when a client supplies its own key.
        // Never forward credentials intended for a different application to a configured gateway.
        if (Enabled && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_CUSTOM_HEADERS"))
            && Catalog().Values.Any(x => x.Protocol == "Anthropic"))
        {
            yield return new ValidationResult("Unset ANTHROPIC_CUSTOM_HEADERS for the API process before enabling Anthropic.", [nameof(Providers)]);
        }

        if (ApiKey.Any(c => c < 33 || c > 126))
        {
            yield return new ValidationResult("Invalid assistant credential.", [nameof(ApiKey)]);
        }

        if (Model.Length > 0 && !ValidId(Model))
        {
            yield return new ValidationResult("Invalid assistant model.", [nameof(Model)]);
        }

        if (Protocol is not ("Anthropic" or "OpenAI"))
        {
            yield return new ValidationResult("Unknown assistant protocol.", [nameof(Protocol)]);
        }

        if (!ValidUrl(BaseUrl))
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

    internal static bool ValidId(string value) => value.Length is > 0 and <= 128
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/');

    private static bool ValidUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && IsLoopback(uri)));

    private static bool IsLoopback(Uri uri) =>
        uri.IsLoopback || (IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address));
}

/// <summary>Server-approved Messages API destination and exact model identifiers.</summary>
public sealed class AssistantDestination
{
    /// <summary>Wire format used by the approved endpoint.</summary>
    public string Protocol { get; init; } = "Anthropic";
    /// <summary>Exact model identifiers requiring the premium permission.</summary>
    public string[] PremiumModels { get; init; } = [];
    /// <summary>Exact model identifiers requiring the restricted permission.</summary>
    public string[] RestrictedModels { get; init; } = [];
    /// <summary>Base URL, never supplied by a client.</summary>
    public string BaseUrl { get; init; } = string.Empty;

    /// <summary>Permitted models at this destination.</summary>
    public string[] Models { get; init; } = [];

    /// <summary>Require every tier granted to this model, independent of the billing source.</summary>
    internal bool CanUse(string model, IUserContext user) =>
        Models.Contains(model, StringComparer.Ordinal) && RequiredGrants(model).All(user.HasPermission);

    internal IEnumerable<string> RequiredGrants(string model)
    {
        if (PremiumModels.Contains(model))
        {
            yield return AppPermissions.Assistant.Premium;
        }
        if (RestrictedModels.Contains(model))
        {
            yield return AppPermissions.Assistant.Restricted;
        }
    }
}
