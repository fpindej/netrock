using Microsoft.Extensions.Options;
using MyProject.Application.Features.Email.Models;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Features.Email.Services;

namespace MyProject.Component.Tests.Services;

public class FluidEmailTemplateRendererTests
{
    private readonly FluidEmailTemplateRenderer _sut;

    public FluidEmailTemplateRendererTests()
    {
        var emailOptions = Options.Create(new EmailOptions
        {
            FromName = "TestApp",
            FrontendBaseUrl = "https://test.example.com"
        });
        _sut = new FluidEmailTemplateRenderer(emailOptions);
    }

    #region VerifyEmail

    [Fact]
    public void VerifyEmail_RendersSubject()
    {
        var model = new VerifyEmailModel("https://example.com/verify?token=abc");

        var result = _sut.Render("verify-email", model);

        Assert.Equal("Verify Your Email Address", result.Subject);
    }

    [Fact]
    public void VerifyEmail_HtmlContainsVerifyUrl()
    {
        var model = new VerifyEmailModel("https://example.com/verify?token=abc");

        var result = _sut.Render("verify-email", model);

        Assert.Contains("https://example.com/verify?token=abc", result.HtmlBody);
    }

    [Fact]
    public void VerifyEmail_HtmlContainsButtonText()
    {
        var model = new VerifyEmailModel("https://example.com/verify?token=abc");

        var result = _sut.Render("verify-email", model);

        Assert.Contains("Verify Email", result.HtmlBody);
    }

    [Fact]
    public void VerifyEmail_PlainTextContainsVerifyUrl()
    {
        var model = new VerifyEmailModel("https://example.com/verify?token=abc");

        var result = _sut.Render("verify-email", model);

        Assert.NotNull(result.PlainTextBody);
        Assert.Contains("https://example.com/verify?token=abc", result.PlainTextBody);
    }

    #endregion

    #region ResetPassword

    [Fact]
    public void ResetPassword_RendersSubject()
    {
        var model = new ResetPasswordModel("https://example.com/reset?token=abc", "24 hours");

        var result = _sut.Render("reset-password", model);

        Assert.Equal("Reset Your Password", result.Subject);
    }

    [Fact]
    public void ResetPassword_HtmlContainsResetUrlAndExpiration()
    {
        var model = new ResetPasswordModel("https://example.com/reset?token=abc", "24 hours");

        var result = _sut.Render("reset-password", model);

        Assert.Contains("https://example.com/reset?token=abc", result.HtmlBody);
        Assert.Contains("24 hours", result.HtmlBody);
    }

    [Fact]
    public void ResetPassword_PlainTextContainsResetUrlAndExpiration()
    {
        var model = new ResetPasswordModel("https://example.com/reset?token=abc", "24 hours");

        var result = _sut.Render("reset-password", model);

        Assert.NotNull(result.PlainTextBody);
        Assert.Contains("https://example.com/reset?token=abc", result.PlainTextBody);
        Assert.Contains("24 hours", result.PlainTextBody);
    }

    #endregion

    #region AdminResetPassword

    [Fact]
    public void AdminResetPassword_RendersSubject()
    {
        var model = new AdminResetPasswordModel("https://example.com/reset?token=abc", "24 hours");

        var result = _sut.Render("admin-reset-password", model);

        Assert.Equal("Reset Your Password", result.Subject);
    }

    [Fact]
    public void AdminResetPassword_HtmlContainsAdminSpecificText()
    {
        var model = new AdminResetPasswordModel("https://example.com/reset?token=abc", "24 hours");

        var result = _sut.Render("admin-reset-password", model);

        Assert.Contains("administrator", result.HtmlBody);
        Assert.Contains("https://example.com/reset?token=abc", result.HtmlBody);
    }

    [Fact]
    public void AdminResetPassword_PlainTextContainsAdminSpecificText()
    {
        var model = new AdminResetPasswordModel("https://example.com/reset?token=abc", "24 hours");

        var result = _sut.Render("admin-reset-password", model);

        Assert.NotNull(result.PlainTextBody);
        Assert.Contains("administrator", result.PlainTextBody);
    }

    #endregion

    #region Invitation

    [Fact]
    public void Invitation_RendersSubject()
    {
        var model = new InvitationModel("https://example.com/reset?token=abc&invited=1", "24 hours");

        var result = _sut.Render("invitation", model);

        Assert.Equal("You've Been Invited", result.Subject);
    }

    [Fact]
    public void Invitation_HtmlContainsSetPasswordUrl()
    {
        var model = new InvitationModel("https://example.com/reset?token=abc&invited=1", "24 hours");

        var result = _sut.Render("invitation", model);

        Assert.Contains("https://example.com/reset?token=abc&amp;invited=1", result.HtmlBody);
    }

    [Fact]
    public void Invitation_PlainTextContainsRawUrl()
    {
        var model = new InvitationModel("https://example.com/reset?token=abc&invited=1", "24 hours");

        var result = _sut.Render("invitation", model);

        Assert.NotNull(result.PlainTextBody);
        Assert.Contains("https://example.com/reset?token=abc&invited=1", result.PlainTextBody);
    }

    #endregion

    #region Layout

    [Fact]
    public void AllTemplates_HtmlWrappedInBaseLayout()
    {
        var model = new VerifyEmailModel("https://example.com/verify?token=abc");

        var result = _sut.Render("verify-email", model);

        Assert.Contains("<!DOCTYPE html>", result.HtmlBody);
        Assert.Contains("TestApp", result.HtmlBody);
    }

    [Fact]
    public void AppName_AppearsInLayoutHeader()
    {
        var model = new ResetPasswordModel("https://example.com/reset?token=abc", "24 hours");

        var result = _sut.Render("reset-password", model);

        Assert.Contains("TestApp", result.HtmlBody);
    }

    #endregion

    #region HtmlEncoding

    [Fact]
    public void HtmlTemplate_EncodesAmpersandInUrl()
    {
        var model = new InvitationModel("https://example.com/reset?token=abc&invited=1", "24 hours");

        var result = _sut.Render("invitation", model);

        Assert.Contains("&amp;", result.HtmlBody);
    }

    [Fact]
    public void PlainTextTemplate_DoesNotEncodeAmpersandInUrl()
    {
        var model = new InvitationModel("https://example.com/reset?token=abc&invited=1", "24 hours");

        var result = _sut.Render("invitation", model);

        Assert.NotNull(result.PlainTextBody);
        Assert.DoesNotContain("&amp;", result.PlainTextBody);
        Assert.Contains("&invited=1", result.PlainTextBody);
    }

    [Fact]
    public void HtmlTemplate_EncodesScriptTagsInModelValues()
    {
        var model = new VerifyEmailModel("https://example.com/verify?token=abc<script>alert('xss')</script>");

        var result = _sut.Render("verify-email", model);

        Assert.DoesNotContain("<script>", result.HtmlBody);
        Assert.Contains("&lt;script&gt;", result.HtmlBody);
    }

    [Fact]
    public void HtmlTemplate_EncodesHtmlEntitiesInModelValues()
    {
        var model = new ResetPasswordModel("https://example.com/reset?a=1&b=<img onerror=alert(1)>", "24 hours");

        var result = _sut.Render("reset-password", model);

        Assert.DoesNotContain("<img", result.HtmlBody);
        Assert.Contains("&lt;img", result.HtmlBody);
    }

    #endregion

    #region AppNameSpecialCharacters

    [Fact]
    public void AppName_WithHtmlSpecialChars_EncodesInHtml()
    {
        var emailOptions = Options.Create(new EmailOptions
        {
            FromName = "Foo & Bar <Baz>",
            FrontendBaseUrl = "https://test.example.com"
        });
        var renderer = new FluidEmailTemplateRenderer(emailOptions);
        var model = new VerifyEmailModel("https://example.com/verify?token=abc");

        var result = renderer.Render("verify-email", model);

        Assert.DoesNotContain("Foo & Bar <Baz>", result.HtmlBody);
        Assert.Contains("Foo &amp; Bar &lt;Baz&gt;", result.HtmlBody);
    }

    #endregion

    #region Concurrency

    [Fact]
    public async Task ConcurrentRenders_ProduceSameResults()
    {
        var model = new VerifyEmailModel("https://example.com/verify?token=abc");
        const int concurrency = 50;

        var tasks = Enumerable.Range(0, concurrency)
            .Select(_ => Task.Run(() => _sut.Render("verify-email", model)))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r =>
        {
            Assert.Equal("Verify Your Email Address", r.Subject);
            Assert.Contains("https://example.com/verify?token=abc", r.HtmlBody);
            Assert.Contains("<!DOCTYPE html>", r.HtmlBody);
        });
    }

    [Fact]
    public async Task ConcurrentRenders_DifferentTemplates_AllSucceed()
    {
        const int concurrency = 20;

        var tasks = Enumerable.Range(0, concurrency).Select(i =>
        {
            return Task.Run(() => (i % 4) switch
            {
                0 => _sut.Render("verify-email", new VerifyEmailModel("https://example.com/verify")),
                1 => _sut.Render("reset-password", new ResetPasswordModel("https://example.com/reset", "24 hours")),
                2 => _sut.Render("admin-reset-password", new AdminResetPasswordModel("https://example.com/reset", "24 hours")),
                _ => _sut.Render("invitation", new InvitationModel("https://example.com/invite", "24 hours"))
            });
        }).ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r =>
        {
            Assert.False(string.IsNullOrEmpty(r.Subject));
            Assert.Contains("<!DOCTYPE html>", r.HtmlBody);
        });
    }

    #endregion

    #region ErrorHandling

    [Fact]
    public void MissingTemplate_ThrowsFileNotFoundException()
    {
        var model = new VerifyEmailModel("https://example.com/verify?token=abc");

        Assert.Throws<FileNotFoundException>(() => _sut.Render("nonexistent-template", model));
    }

    #endregion

    #region AdminDisableTwoFactor

    [Fact]
    public void AdminDisableTwoFactor_WithReason_RendersEncodedReasonInHtmlAndRawInText()
    {
        var model = new AdminDisableTwoFactorModel("john", "Lost phone & <b>'x'</b>");

        var result = _sut.Render("admin-disable-2fa", model);

        Assert.Equal("Two-Factor Authentication Disabled", result.Subject);
        Assert.Contains("<strong>Reason:</strong> Lost phone &amp; &lt;b&gt;&#x27;x&#x27;&lt;/b&gt;</p>", result.HtmlBody);
        Assert.NotNull(result.PlainTextBody);
        Assert.Contains("Reason: Lost phone & <b>'x'</b>", result.PlainTextBody);
    }

    [Fact]
    public void AdminDisableTwoFactor_WithoutReason_OmitsReason()
    {
        var model = new AdminDisableTwoFactorModel("john", null);

        var result = _sut.Render("admin-disable-2fa", model);

        Assert.DoesNotContain("Reason:", result.HtmlBody);
        Assert.NotNull(result.PlainTextBody);
        Assert.DoesNotContain("Reason:", result.PlainTextBody);
    }

    #endregion

    #region AccountLocked

    [Fact]
    public void AccountLocked_RendersSubjectDurationAndForgotPasswordUrl()
    {
        var model = new AccountLockedModel("5 minutes", "https://example.com/forgot-password");

        var result = _sut.Render("account-locked", model);

        Assert.Equal("Your Account Is Temporarily Locked", result.Subject);
        Assert.Contains("unlocks automatically in 5 minutes", result.HtmlBody);
        Assert.Contains("href=\"https://example.com/forgot-password\"", result.HtmlBody);
        Assert.NotNull(result.PlainTextBody);
        Assert.Contains("unlocks automatically in 5 minutes", result.PlainTextBody);
        Assert.Contains("https://example.com/forgot-password", result.PlainTextBody);
    }

    #endregion

    #region AccountExists

    [Fact]
    public void AccountExists_RendersSubjectAndUrls()
    {
        var model = new AccountExistsModel("https://example.com/login", "https://example.com/forgot-password");

        var result = _sut.Render("account-exists", model);

        Assert.Equal("You Already Have an Account", result.Subject);
        Assert.Contains("href=\"https://example.com/login\"", result.HtmlBody);
        Assert.Contains("href=\"https://example.com/forgot-password\"", result.HtmlBody);
        Assert.NotNull(result.PlainTextBody);
        Assert.Contains("https://example.com/login", result.PlainTextBody);
        Assert.Contains("https://example.com/forgot-password", result.PlainTextBody);
    }

    #endregion

    #region AdminLockAccount

    [Fact]
    public void AdminLockAccount_RendersSubjectAndContactAdministratorText()
    {
        var result = _sut.Render("admin-lock-account", new AdminLockAccountModel());

        Assert.Equal("Your Account Has Been Locked", result.Subject);
        Assert.Contains("An administrator has locked your account", result.HtmlBody);
        Assert.Contains("contact your administrator", result.HtmlBody);
        Assert.NotNull(result.PlainTextBody);
        Assert.Contains("An administrator has locked your account", result.PlainTextBody);
        Assert.Contains("contact your administrator", result.PlainTextBody);
    }

    #endregion

    #region EndToEnd

    [Fact]
    public void Render_EndToEnd_ProducesSubjectLayoutEncodedHtmlAndRawText()
    {
        var renderer = new FluidEmailTemplateRenderer(Options.Create(new EmailOptions
        {
            FromName = "Acme & Co",
            FrontendBaseUrl = "https://test.example.com"
        }));
        const string url = "https://example.com/reset?token=a&b=\"<x>\"";
        var model = new ResetPasswordModel(url, "2 hours");

        var result = renderer.Render("reset-password", model);

        // Subject: plain text, trimmed, no encoding
        Assert.Equal("Reset Your Password", result.Subject);

        // Layout: child markup is injected through the raw filter, so it is not double-encoded
        Assert.StartsWith("<!DOCTYPE html>", result.HtmlBody.TrimStart());
        Assert.Contains("<h2 ", result.HtmlBody);
        Assert.DoesNotContain("&lt;h2", result.HtmlBody);

        // App name and user-supplied values are HTML-encoded in the HTML body
        Assert.Contains("Acme &amp; Co", result.HtmlBody);
        Assert.Contains("https://example.com/reset?token=a&amp;b=&quot;&lt;x&gt;&quot;", result.HtmlBody);
        Assert.DoesNotContain(url, result.HtmlBody);

        // snake_case member access: expiration and reset_url resolve from the model properties
        Assert.Contains("2 hours", result.HtmlBody);

        // Plain text: values rendered verbatim
        Assert.NotNull(result.PlainTextBody);
        Assert.Contains(url, result.PlainTextBody);
        Assert.Contains("2 hours", result.PlainTextBody);
    }

    #endregion
}
