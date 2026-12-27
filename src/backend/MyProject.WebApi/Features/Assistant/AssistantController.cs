using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;
using MyProject.WebApi.Features.Assistant.Dtos;
using MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Assistant;

/// <summary>
/// Read-only product help for an admitted workspace membership. Available only when the server configures a
/// provider, an operator turns the assistant on, the workspace policy allows it and the member holds
/// <c>assistant.use</c> in that workspace.
/// </summary>
[Tags("Assistant")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AssistantController(IAssistantService assistantService, IWorkspaceAccess access, IUserContext user) : ApiController
{
    /// <summary>Gets the models and budget available to this workspace member.</summary>
    /// <response code="200">Current workspace availability and approved choices.</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">The member needs assistant access (auth_insufficient_permissions).</response>
    /// <response code="404">No active membership at this address (not_found).</response>
    [HttpGet("/api/v1/t/{tenantId:workspaceId}/assistant/status")]
    [RequestScope(RequestScopeKind.Workspace)]
    [RequireWorkspacePermission(AppPermissions.Assistant.Use)]
    [ProducesResponseType(typeof(AssistantStatusResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AssistantStatusResponse>> GetWorkspaceAssistantStatus(Guid tenantId, CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account) is null)
        {
            return NotFound();
        }
        return Ok((await assistantService.GetStatusAsync(cancellationToken)).ToResponse());
    }

    /// <summary>Asks a question using the selected workspace and billing choice.</summary>
    /// <remarks>Streaming clients must discard provisional text on error, interruption or workspace change.</remarks>
    /// <response code="200">Answer, or an NDJSON stream with a terminal frame.</response>
    /// <response code="400">Invalid request or quota exhausted (validation_failed, assistant_quota_exceeded).</response>
    /// <response code="401">An authenticated session is required (auth_not_authenticated).</response>
    /// <response code="403">The member needs assistant access (auth_insufficient_permissions).</response>
    /// <response code="404">Workspace, membership or connection unavailable (not_found, assistant_not_available).</response>
    /// <response code="409">Reservation conflict (assistant_reservation_conflict).</response>
    /// <response code="424">Provider failed (assistant_provider_failed).</response>
    [HttpPost("/api/v1/t/{tenantId:workspaceId}/assistant/help")]
    [RequestScope(RequestScopeKind.Workspace)]
    [RequireWorkspacePermission(AppPermissions.Assistant.Use)]
    [EnableRateLimiting(RateLimitPolicies.Assistant)]
    [ProducesResponseType(typeof(AssistantAnswerResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status424FailedDependency)]
    public async Task<ActionResult<AssistantAnswerResponse>> AskWorkspaceAssistant(Guid tenantId,
        [FromBody] AskWorkspaceAssistantRequest request, CancellationToken cancellationToken)
    {
        if (user.UserId is not { } account || access.ForMember(tenantId, account)?.MembershipId != request.ExpectedMembershipId)
        {
            return NotFound();
        }
        return await AnswerAsync(request, cancellationToken);
    }

    private async Task<ActionResult<AssistantAnswerResponse>> AnswerAsync(AskForHelpRequest request,
        CancellationToken cancellationToken)
    {
        const string mediaType = "application/x-ndjson";
        var stream = Request.GetTypedHeaders().Accept?.Any(value =>
            value.MediaType.Equals(mediaType, StringComparison.OrdinalIgnoreCase) && value.Quality != 0) == true;

        var writing = false;
        async Task WriteFrameAsync(object frame, CancellationToken token)
        {
            if (!Response.HasStarted)
            {
                Response.ContentType = mediaType;
                Response.Headers.CacheControl = "no-store, no-transform";
                Response.Headers["X-Accel-Buffering"] = "no";
                HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            }

            writing = true;
            await Response.WriteAsync(JsonSerializer.Serialize(frame) + "\n", token);
            await Response.Body.FlushAsync(token);
            writing = false;
        }

        try
        {
            var result = await assistantService.AskAsync(request.ToInput(), cancellationToken,
                stream ? (delta, token) => WriteFrameAsync(new { delta }, token) : null);

            if (HttpContext.RequestAborted.IsCancellationRequested)
            {
                return new EmptyResult();
            }

            if (stream && (result.IsSuccess || Response.HasStarted))
            {
                if (result.IsSuccess)
                {
                    await WriteFrameAsync(new { model = result.Value.Model, provider = result.Value.Provider }, cancellationToken);
                }
                else
                {
                    await WriteFrameAsync(new { code = result.Error!.Code }, cancellationToken);
                }

                return new EmptyResult();
            }

            if (!result.IsSuccess)
            {
                return ProblemFactory.Create(result.Error, result.ErrorType);
            }

            return Ok(result.Value.ToResponse());
        }
        catch (IOException) when (writing)
        {
            // The socket may fail before RequestAborted fires. Do not write another frame.
            HttpContext.Abort();
            return new EmptyResult();
        }
    }
}
