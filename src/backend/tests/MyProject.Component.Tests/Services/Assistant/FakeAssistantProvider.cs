using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services.Assistant;

/// <summary>
/// Test-only <see cref="IAssistantProvider"/> that records prompts and returns a scripted result.
/// Never makes a network call.
/// </summary>
internal sealed class FakeAssistantProvider : IAssistantProvider
{
    private readonly List<AssistantPrompt> _prompts = [];

    /// <summary>Gets every prompt received, in order.</summary>
    public IReadOnlyList<AssistantPrompt> Prompts => _prompts;

    /// <summary>Gets or sets the result returned for each prompt.</summary>
    public Result<AssistantCompletion> Result { get; set; } =
        Result<AssistantCompletion>.Success(new AssistantCompletion("An answer.", "test-model"));

    public string[] Fragments { get; set; } = [];

    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets or sets whether a call waits until its token is cancelled, like a slow provider.</summary>
    public bool WaitForCancellation { get; set; }

    /// <summary>Gets a task that completes when the first call starts.</summary>
    public Task Started => _started.Task;

    /// <summary>Gets whether a waiting call saw its token cancelled.</summary>
    public bool WasCancelled { get; private set; }

    /// <inheritdoc />
    public async Task<Result<AssistantCompletion>> CompleteAsync(
        AssistantPrompt prompt, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task>? onText = null)
    {
        _prompts.Add(prompt);
        _started.TrySetResult();

        if (onText is not null)
        {
            foreach (var fragment in Fragments)
            {
                await onText(fragment, cancellationToken);
            }
        }

        if (WaitForCancellation)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                WasCancelled = true;
                throw;
            }
        }

        return Result;
    }
}
