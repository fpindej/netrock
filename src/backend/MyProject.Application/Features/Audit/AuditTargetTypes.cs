using System.Reflection;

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

    /// <summary>
    /// Every target type value, discovered from the constants above (ordinal). Used to validate target type filters.
    /// </summary>
    public static readonly IReadOnlySet<string> All = typeof(AuditTargetTypes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string))
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToHashSet(StringComparer.Ordinal);
}
