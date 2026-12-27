using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Authentication;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Authentication.Services.ExternalProviders;
using MyProject.Infrastructure.Telemetry;

namespace MyProject.Infrastructure.Features.Authentication.Extensions;

/// <summary>
/// Extension methods for registering ASP.NET Identity, JWT authentication, token services,
/// and the persisted Data Protection key ring.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// The Data Protection application name. Every instance must share it to read the same key ring,
    /// and changing it invalidates every outstanding Identity token, so it is a fixed literal rather than
    /// a value derived from the assembly, environment or content root. It changes only when the project
    /// itself is renamed.
    /// </summary>
    internal const string DataProtectionApplicationName = "MyProject";

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Persists the Data Protection key ring to the given DbContext, configures ASP.NET Identity with it,
        /// registers JWT bearer authentication, and adds token provider and authentication service implementations.
        /// </summary>
        /// <typeparam name="TContext">The <see cref="DbContext"/> type used by Identity stores and the Data Protection key ring.</typeparam>
        /// <param name="configuration">The application configuration for reading authentication options.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddIdentity<TContext>(IConfiguration configuration)
            where TContext : DbContext, IDataProtectionKeyContext
        {
            services.AddPersistedDataProtection<TContext>();
            services.ConfigureIdentity<TContext>(configuration);
            services.ConfigureJwtAuthentication<TContext>(configuration);

            services.AddMetrics();
            services.AddSingleton<AuthenticationMetrics>();
            services.AddScoped<ITokenProvider, JwtTokenProvider>();
            services.AddScoped<ITokenSessionService, TokenSessionService>();
            services.AddScoped<EmailTokenService>();
            services.AddScoped<IAuthenticationService, AuthenticationService>();
            services.AddScoped<ITwoFactorService, TwoFactorService>();
            services.AddScoped<IExternalAuthService, ExternalAuthService>();

            services.ConfigureExternalProviders(configuration);

            return services;
        }

        /// <summary>
        /// Persists the ASP.NET Data Protection key ring in the database under a fixed application name.
        /// Identity's token providers sign password reset, email verification and invitation tokens with
        /// this key ring, so persisting it keeps outstanding links valid across redeploys and across instances.
        /// The keys are stored unencrypted; see <c>docs/security.md</c> for the at-rest trade-off.
        /// </summary>
        /// <typeparam name="TContext">The <see cref="DbContext"/> that stores the key ring.</typeparam>
        /// <returns>The service collection for chaining.</returns>
        internal IServiceCollection AddPersistedDataProtection<TContext>()
            where TContext : DbContext, IDataProtectionKeyContext
        {
            services.AddDataProtection()
                .SetApplicationName(DataProtectionApplicationName)
                .PersistKeysToDbContext<TContext>();

            return services;
        }

        private IServiceCollection ConfigureIdentity<TContext>(IConfiguration configuration) where TContext : DbContext
        {
            services.AddIdentity<ApplicationUser, ApplicationRole>(opt =>
                {
                    opt.Password.RequireDigit = true;
                    opt.Password.RequireLowercase = true;
                    opt.Password.RequireUppercase = true;
                    opt.Password.RequireNonAlphanumeric = false;
                    opt.Password.RequiredLength = 6;

                    opt.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
                    opt.Lockout.MaxFailedAccessAttempts = 5;
                    opt.Lockout.AllowedForNewUsers = true;

                    opt.Tokens.AuthenticatorTokenProvider = TokenOptions.DefaultAuthenticatorProvider;

                    opt.User.RequireUniqueEmail = true;
                })
            .AddEntityFrameworkStores<TContext>()
                .AddDefaultTokenProviders();

            var authOptions = configuration.GetSection(AuthenticationOptions.SectionName).Get<AuthenticationOptions>()
                ?? throw new InvalidOperationException($"Missing '{AuthenticationOptions.SectionName}' configuration section.");
            services.Configure<DataProtectionTokenProviderOptions>(opt =>
                opt.TokenLifespan = authOptions.EmailToken.Lifetime);

            return services;
        }

        private IServiceCollection ConfigureJwtAuthentication<TContext>(IConfiguration configuration) where TContext : DbContext
        {
            services.AddOptions<AuthenticationOptions>()
                .BindConfiguration(AuthenticationOptions.SectionName)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            var authOptions = configuration.GetSection(AuthenticationOptions.SectionName).Get<AuthenticationOptions>()
                ?? throw new InvalidOperationException($"Missing '{AuthenticationOptions.SectionName}' configuration section.");
            var jwtOptions = authOptions.Jwt;
            var key = Encoding.UTF8.GetBytes(jwtOptions.Key);
            var securityStampClaimType = jwtOptions.SecurityStampClaimType;

            services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                })
                .AddJwtBearer(opt =>
                {
                    opt.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidateAudience = true,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.Zero,
                        ValidateIssuerSigningKey = true,
                        ValidIssuer = jwtOptions.Issuer,
                        ValidAudience = jwtOptions.Audience,
                        IssuerSigningKey = new SymmetricSecurityKey(key)
                    };

                    // Configure dual authentication: Bearer header (mobile/API) + cookie fallback (web)
                    opt.Events = new JwtBearerEvents
                    {
                        OnMessageReceived = context =>
                        {
                            // Priority 1: Authorization header (standard Bearer token for mobile/API clients)
                            // The JWT middleware handles this automatically if we don't set context.Token,
                            // so we only need to handle the cookie fallback case.

                            // Priority 2: Cookie fallback (web clients using HttpOnly cookies)
                            var authHeader = context.Request.Headers.Authorization.ToString();
                            if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                            {
                                if (context.Request.Cookies.TryGetValue(CookieNames.AccessToken, out var accessToken))
                                {
                                    context.Token = accessToken;
                                }
                            }

                            return Task.CompletedTask;
                        },

                        OnTokenValidated = async context =>
                        {
                            await ValidateSessionAsync<TContext>(context, securityStampClaimType);
                        },
                    };

                    opt.SaveToken = true;
                });

            return services;
        }

        private void ConfigureExternalProviders(IConfiguration configuration)
        {
            services.AddOptions<ExternalAuthOptions>()
                .BindConfiguration(ExternalAuthOptions.SectionName)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            services.AddHttpClient(GoogleAuthProvider.HttpClientName);
            services.AddSingleton<IExternalAuthProvider, GoogleAuthProvider>();

            services.AddHttpClient(GitHubAuthProvider.HttpClientName);
            services.AddSingleton<IExternalAuthProvider, GitHubAuthProvider>();

            services.AddHttpClient(DiscordAuthProvider.HttpClientName);
            services.AddSingleton<IExternalAuthProvider, DiscordAuthProvider>();

            services.AddHttpClient(AppleAuthProvider.HttpClientName);
            services.AddSingleton<IExternalAuthProvider, AppleAuthProvider>();

            services.AddHttpClient(MicrosoftAuthProvider.HttpClientName);
            services.AddSingleton<IExternalAuthProvider, MicrosoftAuthProvider>();

            services.AddHttpClient(LinkedInAuthProvider.HttpClientName);
            services.AddSingleton<IExternalAuthProvider, LinkedInAuthProvider>();

            services.AddHttpClient(GitLabAuthProvider.HttpClientName);
            services.AddSingleton<IExternalAuthProvider, GitLabAuthProvider>();

            services.AddHttpClient(FacebookAuthProvider.HttpClientName);
            services.AddSingleton<IExternalAuthProvider, FacebookAuthProvider>();

            services.AddHttpClient(SlackAuthProvider.HttpClientName);
            services.AddSingleton<IExternalAuthProvider, SlackAuthProvider>();

            services.AddHttpClient(TwitchAuthProvider.HttpClientName);
            services.AddSingleton<IExternalAuthProvider, TwitchAuthProvider>();

            services.AddSingleton<ISecretEncryptionService, AesGcmEncryptionService>();
            services.AddScoped<IProviderConfigService, ProviderConfigService>();
        }
    }

    /// <summary>
    /// Reads the current account stamp and session together. Projecting scalars prevents a tracked account
    /// or session from masking a committed revocation on another replica. On success, records the validated values as
    /// the request's <see cref="ValidatedSession"/> and replaces the principal with the identity claims and the
    /// authority that <see cref="RequestAuthority"/> restores for the endpoint, so no authority claim in the token
    /// is ever trusted.
    /// </summary>
    internal static async Task ValidateSessionAsync<TContext>(TokenValidatedContext context, string securityStampClaimType)
        where TContext : DbContext
    {
        var principal = context.Principal;
        if (principal is null || SingleClaimValue(principal, securityStampClaimType) is not { Length: > 0 } stampClaim)
        {
            context.Fail("Missing or ambiguous security stamp claim.");
            return;
        }

        if (!Guid.TryParse(SingleClaimValue(principal, ClaimTypes.NameIdentifier), out var userId) || userId == Guid.Empty)
        {
            context.Fail("Invalid or ambiguous user identifier.");
            return;
        }

        var sessionClaim = SingleClaimValue(principal, JwtRegisteredClaimNames.Sid);
        if (!Guid.TryParseExact(sessionClaim, "D", out var sessionId) || sessionId == Guid.Empty
            || sessionClaim != sessionId.ToString("D")
            || principal.Claims.Any(c => c.Type.Equals(ClaimTypes.Sid, StringComparison.OrdinalIgnoreCase)))
        {
            context.Fail("Invalid or ambiguous session identifier.");
            return;
        }

        var services = context.HttpContext.RequestServices;
        var db = services.GetRequiredService<TContext>();
        var binding = await (
            from session in db.Set<UserSession>()
            join user in db.Set<ApplicationUser>() on session.UserId equals user.Id
            where session.Id == sessionId && session.UserId == userId && session.RevokedAt == null
                && !db.Set<AdministrativeLock>().Any(l => l.UserId == user.Id)
            select new { session.ExpiresAt, user.SecurityStamp })
            .SingleOrDefaultAsync(context.HttpContext.RequestAborted);

        if (binding is null || string.IsNullOrEmpty(binding.SecurityStamp)
            || binding.ExpiresAt <= services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime)
        {
            context.Fail("Session is no longer active.");
            return;
        }

        if (!string.Equals(stampClaim, HashHelper.Sha256(binding.SecurityStamp), StringComparison.Ordinal))
        {
            context.Fail("Security stamp has changed.");
            return;
        }

        context.HttpContext.Features.Set(new ValidatedSession(userId, sessionId, stampClaim));
        context.Principal = await RequestAuthority.RestoreAsync(context.HttpContext, principal, userId, securityStampClaimType);
    }

    private static string? SingleClaimValue(ClaimsPrincipal principal, string type)
    {
        string? value = null;
        foreach (var claim in principal.Claims)
        {
            if (!claim.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (value is not null || claim.Type != type)
            {
                return null;
            }

            value = claim.Value;
        }

        return value;
    }
}
