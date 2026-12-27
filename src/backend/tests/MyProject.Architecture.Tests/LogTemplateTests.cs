using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Architecture.Tests;

/// <summary>
/// Pins which log message templates may name <c>{UserId}</c>. Request log enrichment adds the authenticated
/// caller's <c>UserId</c> to events in the request's async flow, and a template's own <c>{UserId}</c> wins
/// over it, so a template names <c>{UserId}</c> only for the actor and <c>{TargetUserId}</c> for any other
/// user the event is about (the audit service names its recorded user <c>{AuditUserId}</c>).
/// </summary>
public class LogTemplateTests
{
    private const string UserIdPlaceholder = "{UserId}";
    private const string TargetUserIdPlaceholder = "{TargetUserId}";
    private const string AuditUserIdPlaceholder = "{AuditUserId}";

    private static readonly System.Reflection.Assembly InfrastructureAssembly = typeof(ApplicationUser).Assembly;
    private static readonly System.Reflection.Assembly WebApiAssembly = typeof(Program).Assembly;

    /// <summary>
    /// Methods whose templates name the actor <c>{UserId}</c>: self-service flows that read the user from
    /// the authenticated caller.
    /// </summary>
    private static readonly string[] ActorTemplateMethods =
    [
        "MyProject.Infrastructure.Features.Authentication.Services.AuthenticationService.ChangePasswordAsync",
        "MyProject.Infrastructure.Features.Authentication.Services.ExternalAuthService.SetPasswordAsync",
        "MyProject.Infrastructure.Features.Authentication.Services.TwoFactorService.DisableAsync",
        "MyProject.Infrastructure.Features.Authentication.Services.TwoFactorService.RegenerateRecoveryCodesAsync",
        "MyProject.Infrastructure.Features.Authentication.Services.TwoFactorService.SetupAsync",
        "MyProject.Infrastructure.Features.Authentication.Services.TwoFactorService.VerifySetupAsync",
        "MyProject.Infrastructure.Identity.Services.UserService.DeleteAccountAsync",
        "MyProject.Infrastructure.Identity.Services.UserService.RemoveAvatarAsync",
        "MyProject.Infrastructure.Identity.Services.UserService.UpdateProfileAsync",
        "MyProject.Infrastructure.Identity.Services.UserService.UploadAvatarAsync",
    ];

    [Fact]
    public void UserIdPlaceholder_IsOnlyNamedByActorTemplates()
    {
        var methods = FindMethodsLoading(UserIdPlaceholder);

        // Exact match: a new template naming {UserId} fails until it is classified as an actor template
        // here or renamed to {TargetUserId}, and a removed one fails until the list is trimmed.
        Assert.Equal(ActorTemplateMethods.Order(StringComparer.Ordinal), methods);
    }

    [Fact]
    public void AdminService_NamesTargetUserAsTargetUserId() =>
        Assert.Contains("MyProject.Infrastructure.Features.Admin.Services.AdminService.ChangeLockAsync",
            FindMethodsLoading(TargetUserIdPlaceholder));

    [Fact]
    public void AuditService_NamesRecordedUserAsAuditUserId() =>
        Assert.Contains("MyProject.Infrastructure.Features.Audit.Services.AuditService.LogAsync",
            FindMethodsLoading(AuditUserIdPlaceholder));

    private static List<string> FindMethodsLoading(string placeholder) =>
        new[] { InfrastructureAssembly, WebApiAssembly }
            .SelectMany(assembly => IlScanner.FindMethodsLoadingString(assembly.Location,
                literal => literal.Contains(placeholder, StringComparison.Ordinal)))
            // The WebApi assembly embeds its XML doc comments in source-generated OpenAPI code; skip those.
            .Where(name => name.StartsWith("MyProject.", StringComparison.Ordinal))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
}
