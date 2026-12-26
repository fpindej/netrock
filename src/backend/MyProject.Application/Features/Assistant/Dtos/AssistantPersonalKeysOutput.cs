namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>Current policy and credential metadata for the authenticated owner.</summary>
public sealed record AssistantPersonalKeysOutput(bool Allowed, IReadOnlyList<AssistantPersonalKeyOutput> Keys);

/// <summary>Public provider identifier, revision for deliberate selection and local credential availability.</summary>
public sealed record AssistantPersonalKeyOutput(string Provider, Guid Revision, bool Usable);
