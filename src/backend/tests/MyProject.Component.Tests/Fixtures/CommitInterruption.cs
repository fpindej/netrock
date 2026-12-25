using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Interrupts the first commit after <see cref="Arm"/>: either the commit is saved but reported as a
/// transient failure, or the client disconnects as it starts.
/// </summary>
internal sealed class CommitInterruption(bool lostAcknowledgement) : IDisposable
{
    private readonly CancellationTokenSource _request = new();
    private readonly FailFirstCommitAfterSuccessInterceptor _failure = new() { Armed = false };
    private readonly AbortRequestOnCommitInterceptor _abort = new();

    public IInterceptor[] Interceptors => [_failure, _abort];

    public CancellationToken RequestToken => _request.Token;

    public void Arm()
    {
        _failure.Armed = lostAcknowledgement;
        _abort.Request = lostAcknowledgement ? null : _request;
    }

    public void AssertHappened()
    {
        Assert.Equal(lostAcknowledgement, _failure.Fired);
        Assert.Equal(!lostAcknowledgement, _request.IsCancellationRequested);
    }

    public void Dispose() => _request.Dispose();
}
