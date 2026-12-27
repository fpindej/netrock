using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Admin.Dtos.PlatformOperators;

/// <summary>
/// A platform operator under an administrative lock that the caller may recover.
/// </summary>
public class LockedPlatformOperatorResponse
{
    /// <summary>The locked operator's user ID.</summary>
    public Guid UserId { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>The ID of the current lock. Recovery names it, so a later lock is never released by mistake.</summary>
    public Guid LockId { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>When the current lock was imposed (UTC).</summary>
    public DateTime LockedAt { [UsedImplicitly] get; [UsedImplicitly] init; }
}
