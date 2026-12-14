using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Web;
using Microsoft.Extensions.Logging;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Authentication.Services.ExternalProviders;

/// <summary>
/// Microsoft OIDC authentication provider.
/// Exchanges authorization codes via the Azure AD v2.0 token endpoint, then calls the
/// Microsoft Graph <c>/me</c> endpoint with the access token to retrieve user identity.
/// </summary>
/// <remarks>
/// The <c>/common</c> endpoint admits any Entra tenant, and a tenant admin can set a user's
/// <c>mail</c> to any address without proving ownership (the "nOAuth" pattern). The email is
/// therefore reported as verified only when the ID token carries an <c>email</c> claim together
/// with the <c>xms_edov</c> (email domain owner verified) optional claim set to <c>true</c>.
/// Both are optional claims the app registration must add to the ID token.
/// </remarks>
internal sealed class MicrosoftAuthProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<MicrosoftAuthProvider> logger) : IExternalAuthProvider
{
    private const string AuthorizationEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize";
    private const string TokenEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/token";
    private const string UserInfoEndpoint = "https://graph.microsoft.com/v1.0/me";
    internal const string HttpClientName = "Microsoft-OAuth";

    /// <inheritdoc />
    public string Name => "Microsoft";

    /// <inheritdoc />
    public string DisplayName => "Microsoft";

    /// <inheritdoc />
    public string BuildAuthorizationUrl(ProviderCredentials credentials, string state, string redirectUri, string? nonce = null)
    {
        var query = HttpUtility.ParseQueryString(string.Empty);
        query["client_id"] = credentials.ClientId;
        query["redirect_uri"] = redirectUri;
        query["response_type"] = "code";
        query["scope"] = "openid email profile";
        query["state"] = state;

        if (nonce is not null)
        {
            query["nonce"] = nonce;
        }

        return $"{AuthorizationEndpoint}?{query}";
    }

    /// <inheritdoc />
    public async Task<ExternalUserInfo> ExchangeCodeAsync(
        ProviderCredentials credentials, string code, string redirectUri, CancellationToken cancellationToken)
    {
        using var httpClient = httpClientFactory.CreateClient(HttpClientName);

        using var tokenRequest = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = credentials.ClientId,
            ["client_secret"] = credentials.ClientSecret,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["scope"] = "openid email profile"
        });

        using var tokenResponse = await httpClient.PostAsync(TokenEndpoint, tokenRequest, cancellationToken);

        if (!tokenResponse.IsSuccessStatusCode)
        {
            var errorBody = await tokenResponse.Content.ReadAsStringAsync(cancellationToken);
            logger.LogWarning("Microsoft token exchange failed with {StatusCode}: {Body}",
                tokenResponse.StatusCode, Truncate(errorBody));
            throw new InvalidOperationException("Microsoft token exchange failed.");
        }

        var tokenResult = await tokenResponse.Content.ReadFromJsonAsync<MicrosoftTokenResponse>(cancellationToken)
            ?? throw new InvalidOperationException("Microsoft returned an empty token response.");

        if (string.IsNullOrEmpty(tokenResult.AccessToken))
        {
            throw new InvalidOperationException("Microsoft token response did not contain an access_token.");
        }

        var idTokenEmail = ReadIdTokenEmail(tokenResult.IdToken);

        return await GetUserInfoAsync(httpClient, tokenResult.AccessToken, idTokenEmail, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result> TestConnectionAsync(ProviderCredentials credentials, CancellationToken cancellationToken)
    {
        try
        {
            using var httpClient = httpClientFactory.CreateClient(HttpClientName);
            httpClient.Timeout = TimeSpan.FromSeconds(10);

            using var tokenRequest = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = "__test_connection__",
                ["client_id"] = credentials.ClientId,
                ["client_secret"] = credentials.ClientSecret,
                ["redirect_uri"] = "https://localhost/test",
                ["grant_type"] = "authorization_code"
            });

            using var response = await httpClient.PostAsync(TokenEndpoint, tokenRequest, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                return Result.Failure(ErrorMessages.ExternalAuth.TestConnectionInvalidCredentials);
            }

            var body = await response.Content.ReadFromJsonAsync<TokenErrorResponse>(cancellationToken);
            if (body?.Error is "invalid_client")
            {
                return Result.Failure(ErrorMessages.ExternalAuth.TestConnectionInvalidCredentials);
            }

            return Result.Success();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Microsoft test connection failed");
            return Result.Failure(ErrorMessages.ExternalAuth.TestConnectionProviderUnreachable);
        }
    }

    /// <summary>
    /// Calls the Microsoft Graph /me endpoint for the provider key and names. The email is the ID token
    /// <c>email</c> claim when present, otherwise Graph <c>mail</c>, then <c>userPrincipalName</c>
    /// (common for personal accounts). Only an ID token email with <c>xms_edov</c> true is verified.
    /// </summary>
    private async Task<ExternalUserInfo> GetUserInfoAsync(
        HttpClient httpClient, string accessToken, IdTokenEmail? idTokenEmail, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UserInfoEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await httpClient.SendAsync(request, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            logger.LogWarning("Microsoft userinfo request failed with {StatusCode}: {Body}",
                response.StatusCode, Truncate(errorBody));
            throw new InvalidOperationException("Microsoft userinfo request failed.");
        }

        var userInfo = await response.Content.ReadFromJsonAsync<MicrosoftUserInfo>(cancellationToken)
            ?? throw new InvalidOperationException("Microsoft returned an empty userinfo response.");

        var providerKey = userInfo.Id
            ?? throw new InvalidOperationException("Microsoft userinfo missing 'id' field.");

        if (idTokenEmail is not null)
        {
            return new ExternalUserInfo(
                providerKey, idTokenEmail.Email, idTokenEmail.Verified, userInfo.GivenName, userInfo.Surname);
        }

        var email = userInfo.Mail ?? userInfo.UserPrincipalName
            ?? throw new InvalidOperationException("Microsoft userinfo missing both 'mail' and 'userPrincipalName'.");

        return new ExternalUserInfo(providerKey, email, false, userInfo.GivenName, userInfo.Surname);
    }

    /// <summary>
    /// Reads the ID token's <c>email</c> claim, verified only when <c>xms_edov</c> is <c>true</c>.
    /// Returns <c>null</c> for a missing or malformed ID token or a missing or empty <c>email</c> claim.
    /// </summary>
    /// <remarks>
    /// The signature is not validated: the token comes straight from Microsoft's token endpoint over
    /// TLS in the back-channel code exchange, so per OIDC Core 3.1.3.7 the TLS server validation
    /// may be used in place of checking the token signature. The <c>aud</c>, <c>iss</c> and
    /// <c>exp</c> claims are not checked either: the token is the direct response to this client's
    /// own code exchange at a fixed HTTPS endpoint, so it cannot belong to another client or a stale
    /// sign-in.
    /// </remarks>
    private static IdTokenEmail? ReadIdTokenEmail(string? idToken)
    {
        if (string.IsNullOrEmpty(idToken))
        {
            return null;
        }

        var parts = idToken.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        try
        {
            var claims = JsonSerializer.Deserialize<MicrosoftIdTokenClaims>(Base64Url.DecodeFromChars(parts[1]));
            if (claims is null || string.IsNullOrWhiteSpace(claims.Email))
            {
                return null;
            }

            return new IdTokenEmail(claims.Email, IsTrue(claims.EmailDomainOwnerVerified));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads a boolean claim that may arrive as a JSON boolean or the string <c>"true"</c>.
    /// </summary>
    private static bool IsTrue(JsonElement? value) => value?.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.String => string.Equals(value.Value.GetString(), "true", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private sealed class MicrosoftTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; init; }

        [JsonPropertyName("id_token")]
        public string? IdToken { get; init; }
    }

    /// <summary>
    /// The ID token <c>email</c> claim and whether <c>xms_edov</c> proves it.
    /// </summary>
    private sealed record IdTokenEmail(string Email, bool Verified);

    private sealed class MicrosoftIdTokenClaims
    {
        [JsonPropertyName("email")]
        public string? Email { get; init; }

        [JsonPropertyName("xms_edov")]
        public JsonElement? EmailDomainOwnerVerified { get; init; }
    }

    private sealed class TokenErrorResponse
    {
        [JsonPropertyName("error")]
        public string? Error { get; init; }
    }

    private sealed class MicrosoftUserInfo
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("mail")]
        public string? Mail { get; init; }

        [JsonPropertyName("userPrincipalName")]
        public string? UserPrincipalName { get; init; }

        [JsonPropertyName("givenName")]
        public string? GivenName { get; init; }

        [JsonPropertyName("surname")]
        public string? Surname { get; init; }
    }

    /// <summary>
    /// Truncates provider error response bodies to prevent PII leakage in logs.
    /// </summary>
    private static string Truncate(string value, int maxLength = 200) =>
        value.Length <= maxLength ? value : value[..maxLength] + "...[truncated]";
}
