using Microsoft.Extensions.Time.Testing;
using MyProject.WebApi.Shared;

namespace MyProject.Api.Tests.Shared;

public class ResponseTimeFloorTests
{
    private readonly FakeTimeProvider _timeProvider = new();

    [Fact]
    public async Task RunAsync_FastOperation_WaitsForTheFloor()
    {
        var run = ResponseTimeFloor.RunAsync(_timeProvider, () => Task.FromResult(42));

        _timeProvider.Advance(ResponseTimeFloor.Duration - TimeSpan.FromMilliseconds(1));
        Assert.False(run.IsCompleted);

        _timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(42, await run);
    }

    [Fact]
    public async Task RunAsync_OperationThrows_WaitsForTheFloorAndRethrows()
    {
        var run = ResponseTimeFloor.RunAsync<int>(_timeProvider, () => throw new InvalidOperationException());
        Assert.False(run.IsCompleted);

        _timeProvider.Advance(ResponseTimeFloor.Duration);

        await Assert.ThrowsAsync<InvalidOperationException>(() => run);
    }

    [Fact]
    public async Task RunAsync_SlowOperation_AddsNoDelay()
    {
        var operation = new TaskCompletionSource<int>();
        var run = ResponseTimeFloor.RunAsync(_timeProvider, () => operation.Task);

        _timeProvider.Advance(ResponseTimeFloor.Duration);
        Assert.False(run.IsCompleted);

        operation.SetResult(42);
        Assert.Equal(42, await run);
    }
}
