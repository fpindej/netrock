using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace MyProject.WebApi.Features.OpenApi.Transformers;

/// <summary>
/// Gives every controller operation a stable <c>operationId</c> of the form
/// <c>{ControllerName}_{ActionName}</c>, for example <c>Auth_Login</c> or <c>Admin_CreateUser</c>.
/// </summary>
/// <remarks>
/// <para>
/// ASP.NET sets an <c>operationId</c> only from a route <c>Name</c> or <see cref="EndpointNameAttribute"/>.
/// Client generators key their operation types and method names on it, so without one they fall back
/// to path-derived names that change whenever a route does.
/// </para>
/// <para>
/// The id follows the C# controller and action names, so renaming either changes it, which breaks
/// generated clients. An id that is already set is never overwritten: put
/// <see cref="EndpointNameAttribute"/> (or a route <c>Name</c>) with the old id on a renamed action
/// to keep it stable.
/// </para>
/// <para>
/// Non-controller endpoints (minimal APIs) are left unchanged; give them a name with
/// <c>WithName</c>. <c>OpenApiSpecTests</c> fails when any operation lacks an id or two share one.
/// </para>
/// </remarks>
internal sealed class OperationIdOperationTransformer : IOpenApiOperationTransformer
{
    /// <inheritdoc />
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(operation.OperationId)
            && context.Description.ActionDescriptor is ControllerActionDescriptor descriptor)
        {
            operation.OperationId = $"{descriptor.ControllerName}_{descriptor.ActionName}";
        }

        return Task.CompletedTask;
    }
}
