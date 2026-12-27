using System.Text.Json.Serialization;
using MyProject.Application.Tenancy;

namespace MyProject.WebApi.Features.Admin.Dtos.Workspaces;

/// <summary>Why the operator needs diagnostic access to one workspace. No free text is accepted.</summary>
/// <param name="Reason">
/// Exactly one of <c>SupportRequest</c>, <c>OwnerRecovery</c>, <c>SecurityIncident</c> or <c>LifecycleReview</c>,
/// matched case-sensitively.
/// </param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StartWorkspaceSupportRequest([property: JsonRequired] string Reason)
{
    /// <summary>The fixed reason for an exact, case-sensitive name, or <c>null</c> for anything else.</summary>
    internal SupportGrantReason? ParsedReason =>
        Reason is { } value && Enum.GetNames<SupportGrantReason>().Contains(value, StringComparer.Ordinal)
            ? Enum.Parse<SupportGrantReason>(value)
            : null;
}

/// <summary>Receipt for a started grant. It confers no membership, role or workspace authority.</summary>
/// <param name="Id">The grant, used only by the support endpoints.</param>
/// <param name="TenantId">The workspace the grant reads.</param>
/// <param name="ExpiresAt">Fixed deadline (UTC, exclusive). Never extended.</param>
public sealed record WorkspaceSupportReceiptResponse(Guid Id, Guid TenantId, DateTime ExpiresAt);

/// <summary>
/// An open grant, for peer review. Compare <c>operatorUserId</c> with the caller to find their own grant from any
/// session; <c>canInspect</c> says whether this session can read its diagnostics.
/// </summary>
/// <param name="Id">The grant.</param>
/// <param name="OperatorUserId">The holding operator.</param>
/// <param name="TenantId">The workspace.</param>
/// <param name="Reason">The fixed reason, spelled as the start request accepts it.</param>
/// <param name="StartedAt">Start (UTC).</param>
/// <param name="ExpiresAt">Fixed deadline (UTC, exclusive).</param>
/// <param name="CanInspect">
/// Whether this exact session can read the grant's diagnostics: only the holder's session that started it, while the
/// installation serves the workspace. Another session of the same account sees <c>false</c>. Rechecked on every read.
/// </param>
public sealed record WorkspaceSupportGrantResponse(Guid Id, Guid OperatorUserId, Guid TenantId, string Reason,
    DateTime StartedAt, DateTime ExpiresAt, bool CanInspect);

/// <summary>Aggregate counts only. Never names, identifiers or details of members, roles or invitations.</summary>
/// <param name="GrantId">The grant this snapshot was read under.</param>
/// <param name="TenantId">The workspace.</param>
/// <param name="Name">The workspace display name, as the operator catalog shows it.</param>
/// <param name="Status">Lifecycle status: Active or Suspended.</param>
/// <param name="ExpiresAt">The grant's fixed deadline (UTC, exclusive).</param>
/// <param name="MemberCount">Every membership, suspended ones included.</param>
/// <param name="SuspendedMemberCount">Suspended memberships, owners included.</param>
/// <param name="OwnerCount">Owner memberships, suspended ones included.</param>
/// <param name="SuspendedOwnerCount">Suspended owner memberships.</param>
/// <param name="RecoverableOwnerCount">Owners who can keep the workspace open. Zero means it is frozen.</param>
public sealed record WorkspaceSupportDiagnosticsResponse(Guid GrantId, Guid TenantId, string Name, string Status,
    DateTime ExpiresAt, int MemberCount, int SuspendedMemberCount, int OwnerCount, int SuspendedOwnerCount,
    int RecoverableOwnerCount);
