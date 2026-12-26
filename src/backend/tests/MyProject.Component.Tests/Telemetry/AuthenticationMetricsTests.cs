using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Telemetry;

namespace MyProject.Component.Tests.Telemetry;

/// <summary>
/// Pins the authentication metric contract: instrument names, units and the closed set of tag values, which
/// dashboards and alerts query. Every tag value is a fixed snake_case literal, so no series can carry account data.
/// </summary>
public sealed class AuthenticationMetricsTests : IDisposable
{
    // Frozen copies of the metric contract: dashboards and alerts query these literals
    private const string MeterName = "MyProject";

    private readonly TestMeterFactory _meterFactory = new();
    private readonly AuthenticationMetrics _sut;

    public AuthenticationMetricsTests()
    {
        _sut = new AuthenticationMetrics(_meterFactory);
    }

    public void Dispose() => _meterFactory.Dispose();

    // The enums are internal, so the cases are tables rather than theory data
    [Fact]
    public void LoginFailed_RecordsReasonTag()
    {
        using var collector = new MetricCollector<long>(_meterFactory, MeterName, "myproject.auth.login.failures");

        _sut.LoginFailed(LoginFailureReason.UnknownUser);
        _sut.LoginFailed(LoginFailureReason.NoPassword);
        _sut.LoginFailed(LoginFailureReason.AccountLocked);
        _sut.LoginFailed(LoginFailureReason.WrongPassword);
        _sut.LoginFailed(LoginFailureReason.AccountChanged);

        Assert.Equal(
            ["unknown_user", "no_password", "account_locked", "wrong_password", "account_changed"],
            SingleTagValues(collector, "reason"));
    }

    [Fact]
    public void TwoFactorFailed_RecordsMethodAndReasonTags()
    {
        using var collector = new MetricCollector<long>(_meterFactory, MeterName, "myproject.auth.two_factor.failures");

        _sut.TwoFactorFailed(TwoFactorMethod.Authenticator, TwoFactorFailureReason.ChallengeInvalid);
        _sut.TwoFactorFailed(TwoFactorMethod.RecoveryCode, TwoFactorFailureReason.ChallengeAlreadyUsed);
        _sut.TwoFactorFailed(TwoFactorMethod.Authenticator, TwoFactorFailureReason.ChallengeLocked);
        _sut.TwoFactorFailed(TwoFactorMethod.RecoveryCode, TwoFactorFailureReason.UserNotFound);
        _sut.TwoFactorFailed(TwoFactorMethod.Authenticator, TwoFactorFailureReason.AccountLocked);
        _sut.TwoFactorFailed(TwoFactorMethod.RecoveryCode, TwoFactorFailureReason.WrongCode);
        _sut.TwoFactorFailed(TwoFactorMethod.RecoveryCode, TwoFactorFailureReason.CodeNotSaved);
        _sut.TwoFactorFailed(TwoFactorMethod.Authenticator, TwoFactorFailureReason.AccountChanged);

        var measurements = collector.GetMeasurementSnapshot();
        Assert.All(measurements, m =>
        {
            Assert.Equal(1, m.Value);
            Assert.Equal(2, m.Tags.Count);
        });
        Assert.Equal(
            [
                ("authenticator", "challenge_invalid"), ("recovery_code", "challenge_already_used"),
                ("authenticator", "challenge_locked"), ("recovery_code", "user_not_found"),
                ("authenticator", "account_locked"), ("recovery_code", "wrong_code"),
                ("recovery_code", "code_not_saved"), ("authenticator", "account_changed")
            ],
            measurements.Select(m => (m.Tags["method"], m.Tags["reason"])).ToList());
    }

    [Fact]
    public void LockoutTriggered_RecordsMethodTag()
    {
        using var collector = new MetricCollector<long>(_meterFactory, MeterName, "myproject.auth.lockouts");

        _sut.LockoutTriggered(LockoutMethod.Password);
        _sut.LockoutTriggered(LockoutMethod.Authenticator);
        _sut.LockoutTriggered(LockoutMethod.RecoveryCode);

        Assert.Equal(["password", "authenticator", "recovery_code"], SingleTagValues(collector, "method"));
    }

    [Fact]
    public void RefreshTokenReuseDetected_RecordsReasonTag()
    {
        using var collector = new MetricCollector<long>(_meterFactory, MeterName, "myproject.auth.refresh_token.reuse_detected");

        _sut.RefreshTokenReuseDetected(RefreshTokenReuseReason.OutsideGracePeriod);
        _sut.RefreshTokenReuseDetected(RefreshTokenReuseReason.ReissueCapExceeded);

        Assert.Equal(["reuse", "reissue_cap"], SingleTagValues(collector, "reason"));
    }

    [Fact]
    public void TagValues_AreExactlyTheDocumentedSets()
    {
        // A new enum value fails here until it is added to these sets and to the metrics table in docs/security.md
        Assert.Equal(
            ["unknown_user", "no_password", "account_locked", "wrong_password", "account_changed"],
            Enum.GetValues<LoginFailureReason>().Select(AuthenticationMetrics.ToTagValue));
        Assert.Equal(
            ["authenticator", "recovery_code"],
            Enum.GetValues<TwoFactorMethod>().Select(AuthenticationMetrics.ToTagValue));
        Assert.Equal(
            [
                "challenge_invalid", "challenge_already_used", "challenge_locked", "user_not_found",
                "account_locked", "wrong_code", "code_not_saved", "account_changed"
            ],
            Enum.GetValues<TwoFactorFailureReason>().Select(AuthenticationMetrics.ToTagValue));
        Assert.Equal(
            ["password", "authenticator", "recovery_code"],
            Enum.GetValues<LockoutMethod>().Select(AuthenticationMetrics.ToTagValue));
        Assert.Equal(
            ["reuse", "reissue_cap"],
            Enum.GetValues<RefreshTokenReuseReason>().Select(AuthenticationMetrics.ToTagValue));
    }

    [Fact]
    public void Instruments_HaveCountUnits()
    {
        using var loginFailures = new MetricCollector<long>(_meterFactory, MeterName, "myproject.auth.login.failures");
        using var lockouts = new MetricCollector<long>(_meterFactory, MeterName, "myproject.auth.lockouts");

        Assert.Equal("{attempt}", loginFailures.Instrument?.Unit);
        Assert.Equal("{lockout}", lockouts.Instrument?.Unit);
    }

    /// <summary>Asserts that every measurement counts one and carries only the given tag, and returns its values in order.</summary>
    private static List<object?> SingleTagValues(MetricCollector<long> collector, string key) =>
        [.. collector.GetMeasurementSnapshot().Select(m =>
        {
            Assert.Equal(1, m.Value);
            var tag = Assert.Single(m.Tags);
            Assert.Equal(key, tag.Key);
            return tag.Value;
        })];
}
