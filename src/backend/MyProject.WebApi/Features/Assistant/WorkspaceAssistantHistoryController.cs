using Microsoft.AspNetCore.Mvc;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Features.Assistant.Dtos;
using MyProject.WebApi.Features.Assistant.Dtos.RenameConversation;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Assistant;

/// <summary>Private history for the exact workspace membership that opened the assistant.</summary>
[Tags("Assistant")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
public sealed class WorkspaceAssistantHistoryController(IAssistantHistoryService history, IWorkspaceAccess access,
    IUserContext user) : ApiController
{
    private const string Conversations = "/api/v1/t/{tenantId:workspaceId}/assistant/history/{expectedMembershipId:guid}";
    private const string Conversation = Conversations + "/{id:guid}";

    // A client cannot select a membership. The route only pins the one already admitted for this session.
    private bool Matches(Guid tenantId, Guid expectedMembershipId) =>
        user.UserId is { } account && access.ForMember(tenantId, account)?.MembershipId == expectedMembershipId;

    /// <summary>Lists the caller's saved conversations.</summary>
    /// <response code="200">Returns unexpired conversations in descending activity order.</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If history is unavailable (assistant_not_available)</response>
    [RequestScope(RequestScopeKind.Workspace)]
    [HttpGet(Conversations)]
    [RequireWorkspacePermission(AppPermissions.Assistant.Use)]
    [RequireWorkspacePermission(AppPermissions.Assistant.History)]
    [ProducesResponseType(typeof(AssistantHistoryResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AssistantHistoryResponse>> ListConversations(Guid tenantId, Guid expectedMembershipId,
        CancellationToken cancellationToken)
    {
        if (!Matches(tenantId, expectedMembershipId))
        {
            return NotFound();
        }

        var result = await history.ListAsync(cancellationToken);
        return result.IsSuccess ? Ok(result.Value.ToResponse()) : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>Starts a private saved conversation.</summary>
    /// <remarks>Only questions explicitly referencing the returned ID will be saved.</remarks>
    /// <response code="201">Returns an empty conversation.</response>
    /// <response code="400">Unexpected request body or conversation limit reached (bad_request, assistant_history_limit)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If history is unavailable (assistant_not_available)</response>
    /// <response code="409">If another conversation was created concurrently (assistant_history_conflict)</response>
    [RequestScope(RequestScopeKind.Workspace)]
    [HttpPost(Conversations)]
    [RequireWorkspacePermission(AppPermissions.Assistant.Use)]
    [RequireWorkspacePermission(AppPermissions.Assistant.History)]
    [ProducesResponseType(typeof(AssistantConversationResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AssistantConversationResponse>> CreateConversation(Guid tenantId, Guid expectedMembershipId,
        CancellationToken cancellationToken)
    {
        if (!Matches(tenantId, expectedMembershipId))
        {
            return NotFound();
        }

        if (await WorkspaceRoute.HasUnexpectedInputAsync(Request, cancellationToken))
        {
            return BadRequest();
        }

        var result = await history.CreateAsync(cancellationToken);
        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }
        var response = result.Value.ToResponse();
        return Created(Url.Action(nameof(GetConversation), new { tenantId, expectedMembershipId, id = response.Id }), response);
    }

    /// <summary>Gets one private conversation and its completed turns.</summary>
    /// <response code="200">Returns the requested conversation.</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If history or this conversation is unavailable (assistant_not_available)</response>
    [RequestScope(RequestScopeKind.Workspace)]
    [HttpGet(Conversation)]
    [RequireWorkspacePermission(AppPermissions.Assistant.Use)]
    [RequireWorkspacePermission(AppPermissions.Assistant.History)]
    [ProducesResponseType(typeof(AssistantConversationResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AssistantConversationResponse>> GetConversation(Guid tenantId, Guid expectedMembershipId,
        Guid id, CancellationToken cancellationToken)
    {
        if (!Matches(tenantId, expectedMembershipId))
        {
            return NotFound();
        }

        var result = await history.GetAsync(id, cancellationToken);
        return result.IsSuccess ? Ok(result.Value.ToResponse()) : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>Renames a saved conversation.</summary>
    /// <response code="204">The title was changed.</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If history or this conversation is unavailable (assistant_not_available)</response>
    /// <response code="409">If the conversation changed concurrently (assistant_history_conflict)</response>
    [RequestScope(RequestScopeKind.Workspace)]
    [HttpPatch(Conversation)]
    [RequireWorkspacePermission(AppPermissions.Assistant.Use)]
    [RequireWorkspacePermission(AppPermissions.Assistant.History)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RenameConversation(Guid tenantId, Guid expectedMembershipId,
        Guid id, [FromBody] RenameConversationRequest request,
        CancellationToken cancellationToken)
    {
        if (!Matches(tenantId, expectedMembershipId))
        {
            return NotFound();
        }

        var result = await history.RenameAsync(id, request.Title, cancellationToken);
        return result.IsSuccess ? NoContent() : ProblemFactory.Create(result.Error, result.ErrorType);
    }

    /// <summary>Deletes a saved conversation and its turns.</summary>
    /// <response code="204">The conversation was deleted.</response>
    /// <response code="400">Unexpected request body (bad_request).</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="403">If the user does not have the required permission (auth_insufficient_permissions)</response>
    /// <response code="404">If history or this conversation is unavailable (assistant_not_available)</response>
    /// <response code="409">If the conversation changed concurrently (assistant_history_conflict)</response>
    [RequestScope(RequestScopeKind.Workspace)]
    [HttpDelete(Conversation)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [RequireWorkspacePermission(AppPermissions.Assistant.Use)]
    [RequireWorkspacePermission(AppPermissions.Assistant.History)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteConversation(Guid tenantId, Guid expectedMembershipId,
        Guid id, CancellationToken cancellationToken)
    {
        if (!Matches(tenantId, expectedMembershipId))
        {
            return NotFound();
        }

        if (await WorkspaceRoute.HasUnexpectedInputAsync(Request, cancellationToken))
        {
            return BadRequest();
        }

        var result = await history.DeleteAsync(id, cancellationToken);
        return result.IsSuccess ? NoContent() : ProblemFactory.Create(result.Error, result.ErrorType);
    }
}
