namespace MyProject.Application.Features.Audit;

/// <summary>
/// Defines the values written under the <c>authorityScope</c> key of audit event metadata: the scope of
/// the authority the actor exercised. Events of platform actions (background jobs, OAuth provider
/// configuration) carry <see cref="Platform"/>. The values are stored in the database and read back by
/// API clients, so existing values are frozen.
/// </summary>
public static class AuditAuthorityScopes
{
    /// <summary>
    /// The action used platform authority: it changes the platform as a whole, not one tenant's data.
    /// </summary>
    public const string Platform = "platform";
}
