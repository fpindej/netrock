using System.Diagnostics.Metrics;

namespace MyProject.Infrastructure.Telemetry;

/// <summary>
/// Counters for rejected sign-ins, account lockouts and refresh token reuse, on the <see cref="ApplicationMeter.Name"/> meter.
/// <para>
/// Every tag value comes from a closed enum, so each instrument has a small, fixed set of series. No tag ever
/// carries a user id, email, IP address, token id or any other value supplied by a caller. Dashboards and alerts
/// query the instrument names, tag keys and tag values, so treat them as frozen.
/// </para>
/// </summary>
internal sealed class AuthenticationMetrics
{
    /// <summary>Name of the counter of rejected password sign-ins.</summary>
    internal const string LoginFailuresName = "myproject.auth.login.failures";

    /// <summary>Name of the counter of rejected two-factor sign-in steps (authenticator and recovery codes).</summary>
    internal const string TwoFactorFailuresName = "myproject.auth.two_factor.failures";

    /// <summary>Name of the counter of lockouts that a failed sign-in started.</summary>
    internal const string LockoutsName = "myproject.auth.lockouts";

    /// <summary>Name of the counter of refresh token presentations treated as theft.</summary>
    internal const string RefreshTokenReuseName = "myproject.auth.refresh_token.reuse_detected";

    /// <summary>Tag key for why an attempt was rejected.</summary>
    internal const string ReasonTag = "reason";

    /// <summary>Tag key for the second factor that was presented, or the kind of sign-in that started a lockout.</summary>
    internal const string MethodTag = "method";

    private readonly Counter<long> _loginFailures;
    private readonly Counter<long> _twoFactorFailures;
    private readonly Counter<long> _lockouts;
    private readonly Counter<long> _refreshTokenReuse;

    /// <summary>
    /// Creates the instruments on a meter owned by <paramref name="meterFactory"/>.
    /// </summary>
    /// <param name="meterFactory">The factory that owns and disposes the meter.</param>
    public AuthenticationMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(ApplicationMeter.Name);

        _loginFailures = meter.CreateCounter<long>(LoginFailuresName, "{attempt}",
            "Password sign-ins that were rejected, by reason.");
        _twoFactorFailures = meter.CreateCounter<long>(TwoFactorFailuresName, "{attempt}",
            "Two-factor sign-in steps that were rejected, by method and reason.");
        _lockouts = meter.CreateCounter<long>(LockoutsName, "{lockout}",
            "Account lockouts started by a failed sign-in, by method. Attempts against an already locked account are not counted here.");
        _refreshTokenReuse = meter.CreateCounter<long>(RefreshTokenReuseName, "{detection}",
            "Refresh token presentations treated as theft, which revoked every session of the user, by reason.");
    }

    /// <summary>
    /// Records a rejected password sign-in.
    /// </summary>
    /// <param name="reason">Why the sign-in was rejected.</param>
    public void LoginFailed(LoginFailureReason reason) =>
        _loginFailures.Add(1, new KeyValuePair<string, object?>(ReasonTag, ToTagValue(reason)));

    /// <summary>
    /// Records a rejected two-factor sign-in step.
    /// </summary>
    /// <param name="method">The second factor that was presented.</param>
    /// <param name="reason">Why the step was rejected.</param>
    public void TwoFactorFailed(TwoFactorMethod method, TwoFactorFailureReason reason) =>
        _twoFactorFailures.Add(1,
            new KeyValuePair<string, object?>(MethodTag, ToTagValue(method)),
            new KeyValuePair<string, object?>(ReasonTag, ToTagValue(reason)));

    /// <summary>
    /// Records a lockout that the failed attempt just started. Never called for an attempt against an account
    /// that was already locked.
    /// </summary>
    /// <param name="method">The kind of sign-in whose failure started the lockout.</param>
    public void LockoutTriggered(LockoutMethod method) =>
        _lockouts.Add(1, new KeyValuePair<string, object?>(MethodTag, ToTagValue(method)));

    /// <summary>
    /// Records a refresh token presentation that was treated as theft.
    /// </summary>
    /// <param name="reason">Why the presentation was treated as theft.</param>
    public void RefreshTokenReuseDetected(RefreshTokenReuseReason reason) =>
        _refreshTokenReuse.Add(1, new KeyValuePair<string, object?>(ReasonTag, ToTagValue(reason)));

    /// <summary>The tag value for a password sign-in failure reason.</summary>
    internal static string ToTagValue(LoginFailureReason reason) => reason switch
    {
        LoginFailureReason.UnknownUser => "unknown_user",
        LoginFailureReason.NoPassword => "no_password",
        LoginFailureReason.AccountLocked => "account_locked",
        LoginFailureReason.WrongPassword => "wrong_password",
        LoginFailureReason.AccountChanged => "account_changed",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
    };

    /// <summary>The tag value for a second factor.</summary>
    internal static string ToTagValue(TwoFactorMethod method) => method switch
    {
        TwoFactorMethod.Authenticator => "authenticator",
        TwoFactorMethod.RecoveryCode => "recovery_code",
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, null)
    };

    /// <summary>The tag value for a two-factor failure reason.</summary>
    internal static string ToTagValue(TwoFactorFailureReason reason) => reason switch
    {
        TwoFactorFailureReason.ChallengeInvalid => "challenge_invalid",
        TwoFactorFailureReason.ChallengeAlreadyUsed => "challenge_already_used",
        TwoFactorFailureReason.ChallengeLocked => "challenge_locked",
        TwoFactorFailureReason.UserNotFound => "user_not_found",
        TwoFactorFailureReason.AccountLocked => "account_locked",
        TwoFactorFailureReason.WrongCode => "wrong_code",
        TwoFactorFailureReason.CodeNotSaved => "code_not_saved",
        TwoFactorFailureReason.AccountChanged => "account_changed",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
    };

    /// <summary>The tag value for the kind of sign-in that started a lockout.</summary>
    internal static string ToTagValue(LockoutMethod method) => method switch
    {
        LockoutMethod.Password => "password",
        LockoutMethod.Authenticator => "authenticator",
        LockoutMethod.RecoveryCode => "recovery_code",
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, null)
    };

    /// <summary>The tag value for a refresh token reuse reason.</summary>
    internal static string ToTagValue(RefreshTokenReuseReason reason) => reason switch
    {
        RefreshTokenReuseReason.OutsideGracePeriod => "reuse",
        RefreshTokenReuseReason.ReissueCapExceeded => "reissue_cap",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
    };
}

/// <summary>
/// Why a password sign-in was rejected. The client always gets the same generic answer; only the metric tells them apart.
/// </summary>
internal enum LoginFailureReason
{
    /// <summary>No account has the given username.</summary>
    UnknownUser,

    /// <summary>The account signs in only through an external provider and has no password.</summary>
    NoPassword,

    /// <summary>The account was already locked (by failed attempts or by an admin); the password was not checked.</summary>
    AccountLocked,

    /// <summary>The password was wrong. The attempt that starts a lockout also records a lockout.</summary>
    WrongPassword,

    /// <summary>The password was right, but the account changed before anything was issued.</summary>
    AccountChanged
}

/// <summary>
/// The second factor presented in a two-factor sign-in step.
/// </summary>
internal enum TwoFactorMethod
{
    /// <summary>A code from an authenticator app.</summary>
    Authenticator,

    /// <summary>A one-time recovery code.</summary>
    RecoveryCode
}

/// <summary>
/// Why a two-factor sign-in step was rejected.
/// </summary>
internal enum TwoFactorFailureReason
{
    /// <summary>The challenge token is unknown, expired or was deleted.</summary>
    ChallengeInvalid,

    /// <summary>The challenge was already used, or closed by a session revocation.</summary>
    ChallengeAlreadyUsed,

    /// <summary>The challenge reached its attempt limit.</summary>
    ChallengeLocked,

    /// <summary>The account of the challenge no longer exists.</summary>
    UserNotFound,

    /// <summary>The account was already locked; the code was not checked.</summary>
    AccountLocked,

    /// <summary>The code was wrong. The attempt that starts a lockout also records a lockout.</summary>
    WrongCode,

    /// <summary>The recovery code was right, but its use could not be saved.</summary>
    CodeNotSaved,

    /// <summary>The code was right, but the account changed before the tokens were issued.</summary>
    AccountChanged
}

/// <summary>
/// The kind of sign-in whose failed attempt started a lockout.
/// </summary>
internal enum LockoutMethod
{
    /// <summary>A wrong password.</summary>
    Password,

    /// <summary>A wrong authenticator code.</summary>
    Authenticator,

    /// <summary>A wrong recovery code.</summary>
    RecoveryCode
}

/// <summary>
/// Why a refresh token presentation was treated as theft.
/// </summary>
internal enum RefreshTokenReuseReason
{
    /// <summary>The token was used before, outside the reuse grace period.</summary>
    OutsideGracePeriod,

    /// <summary>The token was re-presented within the grace period after the sibling reissue cap was reached.</summary>
    ReissueCapExceeded
}
