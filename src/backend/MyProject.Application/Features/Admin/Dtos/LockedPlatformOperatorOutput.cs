namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// A platform operator under an administrative lock that the caller may recover.
/// </summary>
/// <param name="UserId">The locked operator.</param>
/// <param name="LockId">The current lock, the audit receipt of the lock event. Recovery must name it.</param>
/// <param name="LockedAt">When that lock was imposed (UTC).</param>
public record LockedPlatformOperatorOutput(Guid UserId, Guid LockId, DateTime LockedAt);
