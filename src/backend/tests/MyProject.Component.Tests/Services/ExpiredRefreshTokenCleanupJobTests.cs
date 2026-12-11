using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Jobs.RecurringJobs;

namespace MyProject.Component.Tests.Services;

public class ExpiredRefreshTokenCleanupJobTests
{
    [Fact]
    public void ExpirationGracePeriod_OutlivesMaximumReuseGracePeriod()
    {
        // Used tokens must survive cleanup for longer than any configurable reuse grace window,
        // otherwise a concurrent refresh presenting a just-rotated token would find nothing.
        Assert.True(ExpiredRefreshTokenCleanupJob.ExpirationGracePeriod
            > AuthenticationOptions.JwtOptions.RefreshTokenOptions.MaxReuseGracePeriod);
    }
}
