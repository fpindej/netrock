using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.OpenApi;
using MyProject.WebApi.Middlewares;

namespace MyProject.WebApi.Features.OpenApi.Transformers;

/// <summary>
/// Declares the error responses that the middleware pipeline returns before an action runs, so no
/// controller has to repeat them:
/// <list type="bullet">
///   <item>429 <c>server_too_many_requests</c> on every operation without <see cref="DisableRateLimitingAttribute"/>
///   metadata. The global rate limiter covers every endpoint, and endpoint policies
///   (<see cref="EnableRateLimitingAttribute"/>) only add a stricter window.</item>
///   <item>403 <c>security_cross_origin_request_blocked</c> on every POST, PUT, PATCH and DELETE, which
///   <see cref="OriginValidationMiddleware"/> rejects when the <c>Origin</c> header is not an allowed origin.</item>
/// </list>
/// </summary>
/// <remarks>
/// <para>
/// Runs after the XML comment transformer, which the OpenAPI source generator registers ahead of the
/// configured transformers, so the <c>/// &lt;response&gt;</c> descriptions are already set. When the operation
/// already declares the status (a permission 403, for example), its description keeps the hand-written text
/// and gets the pipeline clause appended, unless it already names the code. Otherwise the response is added
/// with the same <c>ProblemDetails</c> body as a declared error status.
/// </para>
/// <para>
/// Reads no configuration: the 403 is declared even where <c>Cors:AllowAllOrigins</c> turns the check off, so
/// the exported document always matches a live API (see the gen-types skill).
/// </para>
/// </remarks>
internal sealed class PipelineResponsesOperationTransformer : IOpenApiOperationTransformer
{
    /// <summary>
    /// The description of the 429 response, or the clause appended to a hand-written one.
    /// </summary>
    private const string TooManyRequestsDescription =
        "If the rate limit is exceeded (server_too_many_requests); the Retry-After header gives the seconds to wait";

    /// <summary>
    /// The description of the cross-origin 403 response, or the clause appended to a hand-written one.
    /// </summary>
    private const string CrossOriginDescription =
        "If the request carries an Origin header that is not an allowed origin (security_cross_origin_request_blocked)";

    private const string TooManyRequestsCode = "server_too_many_requests";
    private const string CrossOriginCode = "security_cross_origin_request_blocked";
    private const string ProblemDetailsSchemaName = nameof(ProblemDetails);

    private static readonly HashSet<string> UnsafeMethods =
        new(["POST", "PUT", "PATCH", "DELETE"], StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var isUnsafe = context.Description.HttpMethod is { } method && UnsafeMethods.Contains(method);
        var isRateLimited = !IsRateLimitingDisabled(context);

        if (!isUnsafe && !isRateLimited)
        {
            return;
        }

        operation.Responses ??= new OpenApiResponses();

        if (isUnsafe)
        {
            await DeclareAsync(operation, context, "403", CrossOriginCode, CrossOriginDescription, cancellationToken);
        }

        if (isRateLimited)
        {
            await DeclareAsync(operation, context, "429", TooManyRequestsCode, TooManyRequestsDescription,
                cancellationToken);
        }

        SortByStatus(operation.Responses);
    }

    /// <summary>
    /// Re-inserts the responses in status order: an added response lands last, and generated clients
    /// (frontend <c>v1.d.ts</c>) list them in document order.
    /// </summary>
    private static void SortByStatus(OpenApiResponses responses)
    {
        var ordered = responses.OrderBy(response => response.Key, StringComparer.Ordinal).ToList();
        responses.Clear();

        foreach (var (status, response) in ordered)
        {
            responses.Add(status, response);
        }
    }

    /// <summary>
    /// Adds the response, or appends the clause to the description of an already declared one that does not
    /// name the code yet.
    /// </summary>
    private static async Task DeclareAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        string status, string code, string description, CancellationToken cancellationToken)
    {
        if (operation.Responses!.TryGetValue(status, out var existing))
        {
            if (existing is OpenApiResponse response
                && !(response.Description?.Contains(code, StringComparison.Ordinal) ?? false))
            {
                response.Description = string.IsNullOrWhiteSpace(response.Description)
                    ? description
                    : $"{response.Description}; or {LowerFirst(description)}";
            }

            return;
        }

        operation.Responses[status] = new OpenApiResponse
        {
            Description = description,
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new()
                {
                    Schema = await GetProblemDetailsReferenceAsync(context, cancellationToken)
                }
            }
        };
    }

    /// <summary>
    /// Returns a reference to the <c>ProblemDetails</c> component, registering it when no operation has yet.
    /// </summary>
    private static async Task<IOpenApiSchema> GetProblemDetailsReferenceAsync(
        OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        if (context.Document is not { } document)
        {
            return await context.GetOrCreateSchemaAsync(typeof(ProblemDetails), cancellationToken: cancellationToken);
        }

        if (document.Components?.Schemas?.ContainsKey(ProblemDetailsSchemaName) is not true)
        {
            var schema = await context.GetOrCreateSchemaAsync(typeof(ProblemDetails),
                cancellationToken: cancellationToken);
            document.AddComponent(ProblemDetailsSchemaName, schema);
        }

        return new OpenApiSchemaReference(ProblemDetailsSchemaName, document);
    }

    /// <summary>
    /// Whether the endpoint opts out of rate limiting. For a controller action the endpoint metadata holds the
    /// attributes of both the controller and the action, and it is what the rate limiting middleware reads.
    /// </summary>
    private static bool IsRateLimitingDisabled(OpenApiOperationTransformerContext context) =>
        context.Description.ActionDescriptor.EndpointMetadata.OfType<DisableRateLimitingAttribute>().Any();

    private static string LowerFirst(string value) =>
        string.IsNullOrEmpty(value) ? value : char.ToLowerInvariant(value[0]) + value[1..];
}
