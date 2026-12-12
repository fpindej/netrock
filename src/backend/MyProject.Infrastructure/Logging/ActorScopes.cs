namespace MyProject.Infrastructure.Logging;

/// <summary>
/// Values of the <see cref="LogPropertyNames.ActorScope"/> log property. Log queries filter on
/// them, so existing values are frozen.
/// </summary>
public static class ActorScopes
{
    /// <summary>
    /// An HTTP request by an authenticated user. Its logs also carry <see cref="LogPropertyNames.UserId"/>.
    /// </summary>
    public const string User = "user";

    /// <summary>
    /// An HTTP request without an authenticated user.
    /// </summary>
    public const string Anonymous = "anonymous";

    /// <summary>
    /// A recurring job execution, which the job dispatcher runs in the system tenant scope.
    /// </summary>
    public const string System = "system";
}
