namespace MyProject.Application.Features.Audit;

/// <summary>
/// Defines the entity type values written to <c>TargetEntityType</c> on audit events.
/// User audit trails match target events by these values, so writers must use the constants
/// rather than string literals.
/// </summary>
public static class AuditTargetTypes
{
    /// <summary>The audit event targets a user account.</summary>
    public const string User = "User";

    /// <summary>The audit event targets a role.</summary>
    public const string Role = "Role";
}
