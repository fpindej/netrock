namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>Rolling UTC reservation counts by workspace, payer and model. No user or chat data.</summary>
internal sealed class AssistantFundingUsage
{
    /// <summary>Workspace of the reservation.</summary>
    public required Guid TenantId { get; init; }
    /// <summary>Selected payer.</summary>
    public required string Source { get; init; }
    /// <summary>Approved provider.</summary>
    public required string Provider { get; init; }
    /// <summary>Approved model.</summary>
    public required string Model { get; init; }
    /// <summary>Most recent UTC day with a reservation.</summary>
    public required DateOnly Day { get; init; }
    /// <summary>Committed reservations for this day, including tests.</summary>
    public required int Requests { get; init; }
}
