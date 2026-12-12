namespace MyProject.Infrastructure.Logging;

/// <summary>
/// Names of the log properties that say who a unit of work acts for. The request log enrichment
/// middleware adds them to the events written in the async flow of every request that reaches
/// authentication, and the recurring job dispatcher adds <see cref="ActorScope"/> to those written in the
/// async flow of every recurring job execution. Work that leaves that flow, such as a HybridCache
/// cache-miss fetch, is not tagged (the middleware's remarks list the gaps). Fire-and-forget jobs, such as
/// email delivery, do not run through the dispatcher and are not tagged.
/// <para>
/// Log queries, dashboards and alerts filter on these names, so treat them as frozen: renaming one
/// splits the events already stored from new ones.
/// </para>
/// <para>
/// They are structured properties: OpenTelemetry exports them as log attributes, while the plain
/// console line renders only the message.
/// </para>
/// <para>
/// There is deliberately no tenant property yet: nothing produces a tenant scope in single-tenant
/// mode. The request log enrichment middleware documents where it joins.
/// </para>
/// </summary>
public static class LogPropertyNames
{
    /// <summary>
    /// The id of the authenticated caller, added on authenticated requests only. It is the only identity
    /// value the enrichment logs: never the email or the username.
    /// <para>
    /// Context properties never overwrite event properties, so a message template that names its own
    /// <c>{UserId}</c> keeps that value. Templates therefore name <c>{UserId}</c> only for the actor: the
    /// authenticated caller of a self-service flow, the same value the enrichment adds. A user the event is
    /// about who may not be the caller (the target of an admin action, which names the actor
    /// <c>{CallerUserId}</c>, or the account of an anonymous flow such as token refresh or password reset) is
    /// <c>{TargetUserId}</c>, and the user an audit event records (the caller, or the account an anonymous
    /// sign-in attempt names) is <c>{AuditUserId}</c>. An architecture test pins the methods allowed to name
    /// <c>{UserId}</c>.
    /// </para>
    /// </summary>
    public const string UserId = "UserId";

    /// <summary>
    /// Who the unit of work acts for. One of the <see cref="ActorScopes"/> values.
    /// </summary>
    public const string ActorScope = "ActorScope";
}
