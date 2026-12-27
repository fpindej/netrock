using MyProject.Application.Tenancy;

namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>
/// Retired storage of a single-use, expiring approval for one proposed assistant action. Nothing issues or confirms
/// approvals any more; the table is kept so existing databases keep a valid model. Holds only a token hash.
/// </summary>
internal class AssistantActionApproval
{
    /// <summary>Gets or sets the primary key.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the SHA-256 hash (lowercase hex) of the approval token.</summary>
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>Gets or sets the user the approval was issued to.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the kind of scope the approval was issued in.</summary>
    public TenantScopeKind ScopeKind { get; set; }

    /// <summary>Gets or sets the tenant the approval was issued in, null outside a tenant scope.</summary>
    public Guid? TenantId { get; set; }

    /// <summary>Gets or sets the proposed change.</summary>
    public AssistantJobOperation Operation { get; set; }

    /// <summary>Gets or sets the affected recurring job.</summary>
    public string JobId { get; set; } = string.Empty;

    /// <summary>Gets or sets whether the job was paused when the action was proposed.</summary>
    public bool WasPaused { get; set; }

    /// <summary>Gets or sets the assistant connection revision the approval is valid for.</summary>
    public Guid ConnectionRevision { get; set; }

    /// <summary>Gets or sets when the approval was issued (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Gets or sets when the approval expires (UTC).</summary>
    public DateTime ExpiresAt { get; set; }
}
