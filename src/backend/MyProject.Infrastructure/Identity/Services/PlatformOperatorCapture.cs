using MyProject.Shared;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Immutable snapshot taken by <see cref="IPlatformOperatorGuard"/> before a mutation.
/// </summary>
/// <param name="UserId">The affected user.</param>
/// <param name="RoleId">
/// The single excluded assignment's role for a role removal, or <c>null</c> for a user deletion
/// (which excludes every assignment of <paramref name="UserId"/>).
/// </param>
/// <param name="AffectsOperator">
/// Whether the operation touches a platform-operator assignment. When <c>false</c> the recheck is a no-op.
/// </param>
/// <param name="LastOperatorError">The caller's error returned when the invariant is violated.</param>
internal sealed record PlatformOperatorCapture(Guid UserId, Guid? RoleId, bool AffectsOperator, Error LastOperatorError);
