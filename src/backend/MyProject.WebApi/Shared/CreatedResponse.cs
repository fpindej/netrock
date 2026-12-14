using JetBrains.Annotations;

namespace MyProject.WebApi.Shared;

/// <summary>
/// The body of a 201 Created response: the identifier of the resource that was created.
/// </summary>
public class CreatedResponse
{
    /// <summary>
    /// The unique identifier of the created resource.
    /// </summary>
    public Guid Id { [UsedImplicitly] get; [UsedImplicitly] init; }
}
