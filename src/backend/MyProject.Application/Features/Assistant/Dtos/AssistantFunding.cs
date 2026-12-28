namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>The account selected to pay for a provider request.</summary>
public enum AssistantFundingSource
{
    /// <summary>The installation's shared account.</summary>
    Platform,
    /// <summary>The active workspace's provider account.</summary>
    Workspace,
    /// <summary>The current member's own provider account.</summary>
    Personal
}

/// <summary>One unambiguous payer. Only pre-existing platform clients may omit the revision.</summary>
public readonly record struct AssistantFunding(AssistantFundingSource Source, Guid? Revision)
{
    /// <summary>Accept exactly one protocol. Older clients could select only platform or personal funding.</summary>
    public static AssistantFunding? Parse(AssistantFundingSource? source, Guid? revision, Guid? personalKeyRevision)
    {
        if (source is null && revision is null)
        {
            return personalKeyRevision is null ? new(AssistantFundingSource.Platform, null)
                : personalKeyRevision != Guid.Empty ? new(AssistantFundingSource.Personal, personalKeyRevision) : null;
        }

        return source is { } payer && Enum.IsDefined(payer) && revision is Guid id && id != Guid.Empty
            && personalKeyRevision is null ? new(payer, id) : null;
    }
}
