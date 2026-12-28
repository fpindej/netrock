using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Workspaces.Dtos.AssistantPolicy;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces;

/// <summary>Owner control of the assistant in the selected workspace.</summary>
[Route("api/v1/t/{tenantId:workspaceId}/assistant/policy")]
[Tags("WorkspaceAssistant")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public sealed class WorkspaceAssistantPolicyController(IAssistantWorkspacePolicyService policies, IWorkspaceAccess access,
    IUserContext user, IOptions<AssistantHistoryOptions> history) : ApiController
{
    /// <summary>Gets the assistant policy of this workspace.</summary>
    /// <remarks>
    /// Owners only. A workspace without a stored policy reports the inherited defaults with the empty revision.
    /// Deployment switches and limits always win over the policy.
    /// </remarks>
    /// <response code="200">The owner membership, revision and policy.</response>
    /// <response code="400">Conflicting selector (bad_request).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">Ownership is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    [HttpGet]
    [RequestScope(RequestScopeKind.Workspace)]
    [ProducesResponseType(typeof(AssistantWorkspacePolicyResponse), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetWorkspaceAssistantPolicy(Guid tenantId, CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account) is not { } member)
        {
            return NotFound();
        }

        return ToResponse(await policies.GetAsync(tenantId, member.MembershipId, cancellationToken), member.MembershipId);
    }

    /// <summary>Replaces the assistant policy of this workspace.</summary>
    /// <remarks>
    /// Owners only, through the membership and revision returned by the read. Repeating a saved change succeeds
    /// without recording it again.
    /// </remarks>
    /// <response code="200">The saved policy and its new revision.</response>
    /// <response code="400">Invalid request (assistant_invalid_configuration, bad_request, validation_failed).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">The original owner membership is required (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace unavailable (not_found).</response>
    /// <response code="409">Changed since read or concurrent write (assistant_configuration_conflict, workspace_change_busy).</response>
    [HttpPut]
    [RequestScope(RequestScopeKind.Workspace)]
    [EnableRateLimiting(RateLimitPolicies.AdminMutations)]
    [ProducesResponseType(typeof(AssistantWorkspacePolicyResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateWorkspaceAssistantPolicy(Guid tenantId,
        [FromBody] UpdateAssistantWorkspacePolicyRequest request, CancellationToken cancellationToken) =>
        ToResponse(await policies.UpdateAsync(tenantId, request.ExpectedMembershipId, request.ExpectedRevision,
            request.ToValues(), cancellationToken), request.ExpectedMembershipId);

    private IActionResult ToResponse(AssistantWorkspacePolicyRead result, Guid membershipId) => result switch
    {
        { Outcome: AssistantWorkspacePolicyOutcome.Success, Values: { } values } => Ok(new AssistantWorkspacePolicyResponse(
            membershipId, result.Revision, values.IsEnabled, values.PersonalKeysEnabled, values.HistoryEnabled,
            values.WorkspaceLimit, values.MemberLimit, result.WorkspaceCeiling, result.MemberCeiling)
        {
            DeploymentHistoryEnabled = history.Value.Enabled
        }),
        { Outcome: AssistantWorkspacePolicyOutcome.Missing } => NotFound(),
        { Outcome: AssistantWorkspacePolicyOutcome.Forbidden } =>
            ProblemFactory.Create(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden),
        { Outcome: AssistantWorkspacePolicyOutcome.Invalid } =>
            ProblemFactory.Create(ErrorMessages.Assistant.InvalidConfiguration, ErrorType.Validation),
        { Outcome: AssistantWorkspacePolicyOutcome.Busy } =>
            ProblemFactory.Create(ErrorMessages.Workspace.ChangeBusy, ErrorType.Conflict),
        { Outcome: AssistantWorkspacePolicyOutcome.Stale } =>
            ProblemFactory.Create(ErrorMessages.Assistant.ConfigurationConflict, ErrorType.Conflict),
        _ => throw new InvalidOperationException("Unknown workspace assistant policy outcome.")
    };
}
