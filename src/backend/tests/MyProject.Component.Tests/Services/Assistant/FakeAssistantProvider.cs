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

    /// <inheritdoc />
    public Task<Result<AssistantCompletion>> CompleteAsync(
        AssistantPrompt prompt, CancellationToken cancellationToken)
    {
        _prompts.Add(prompt);
        return Task.FromResult(Result);
    }
}
