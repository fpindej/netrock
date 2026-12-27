using MyProject.Application.Features.Admin.Dtos;
using MyProject.WebApi.Features.Admin.Dtos.PlatformOperators;

namespace MyProject.WebApi.Features.Admin;

/// <summary>
/// Maps platform operator recovery outputs to WebApi response DTOs.
/// </summary>
internal static class PlatformOperatorsMapper
{
    extension(LockedPlatformOperatorOutput output)
    {
        /// <summary>Maps the output to a <see cref="LockedPlatformOperatorResponse"/>.</summary>
        public LockedPlatformOperatorResponse ToResponse() => new()
        {
            UserId = output.UserId,
            LockId = output.LockId,
            LockedAt = output.LockedAt
        };
    }
}
