using System.Net;
using Microsoft.AspNetCore.Mvc;
using MyProject.Infrastructure.Persistence.Exceptions;
using MyProject.Shared;
using MyProject.WebApi.Shared;
using Serilog;

namespace MyProject.WebApi.Middlewares;

/// <summary>
/// Catches unhandled exceptions and maps them to standardized <see cref="ProblemDetails"/> JSON responses.
/// </summary>
/// <remarks>
/// <para>Pattern documented in .claude/skills/backend-conventions/SKILL.md.</para>
/// <para>
/// This middleware runs ahead of <see cref="RequestLogEnrichmentMiddleware"/>, so the events it logs carry
/// no actor tags. An unhandled exception is therefore also attached to the request-completion event through
/// <see cref="IDiagnosticContext.SetException"/>: that event carries the tags, so the actor and the stack
/// trace of a 500 end up on one record.
/// </para>
/// </remarks>
public class ExceptionHandlingMiddleware(
    RequestDelegate next,
    ILogger<ExceptionHandlingMiddleware> logger,
    IHostEnvironment env,
    IProblemDetailsService problemDetailsService,
    IDiagnosticContext diagnosticContext)
{
    /// <summary>
    /// Invokes the next middleware and catches exceptions, mapping them to HTTP status codes:
    /// <see cref="KeyNotFoundException"/> to 404,
    /// <see cref="PaginationException"/> to 400,
    /// and all others to 500.
    /// </summary>
    public async Task Invoke(HttpContext context)
    {
        try
        {
            await next.Invoke(context);
        }
        catch (KeyNotFoundException keyNotFoundEx)
        {
            logger.LogWarning(keyNotFoundEx, "A KeyNotFoundException occurred.");
            await HandleExceptionAsync(context, keyNotFoundEx, HttpStatusCode.NotFound,
                ErrorMessages.Entity.NotFound);
        }
        catch (PaginationException paginationEx)
        {
            logger.LogWarning(paginationEx, "A PaginationException occurred.");
            await HandleExceptionAsync(context, paginationEx, HttpStatusCode.BadRequest,
                paginationEx.ParamName is "pageSize"
                    ? ErrorMessages.Pagination.InvalidPageSize
                    : ErrorMessages.Pagination.InvalidPage);
        }
        catch (Exception e)
        {
            logger.LogError(e, "An unhandled exception occurred.");
            diagnosticContext.SetException(e);
            await HandleExceptionAsync(context, e, HttpStatusCode.InternalServerError,
                ErrorMessages.Server.InternalError);
        }
    }

    private async Task HandleExceptionAsync(
        HttpContext context,
        Exception exception,
        HttpStatusCode statusCode,
        Error error)
    {
        var status = (int)statusCode;
        context.Response.StatusCode = status;

        var problemDetails = ProblemFactory.CreateProblemDetails(error, status);

        if (env.IsDevelopment() && exception.StackTrace is not null)
        {
            problemDetails.Extensions["stackTrace"] = exception.StackTrace;
        }

        await problemDetailsService.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = problemDetails
        });
    }
}
