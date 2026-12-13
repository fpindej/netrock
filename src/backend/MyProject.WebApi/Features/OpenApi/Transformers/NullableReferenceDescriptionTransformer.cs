using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace MyProject.WebApi.Features.OpenApi.Transformers;

/// <summary>
/// Moves the description of a nullable reference property onto the property itself.
/// The generator emits such a property (a nullable enum or class, for example <c>RoleLockReason?</c>) as
/// <c>oneOf: [{ type: null }, { $ref, description }]</c>, with the XML doc description on the <c>$ref</c> branch,
/// where client generators such as openapi-typescript ignore it. This transformer lifts it to the wrapper so
/// generated clients (frontend <c>v1.d.ts</c>) carry the documented contract, such as the null meaning.
/// </summary>
/// <remarks>
/// Registered as a document transformer so it runs once over the assembled component schemas.
/// </remarks>
internal sealed class NullableReferenceDescriptionTransformer : IOpenApiDocumentTransformer
{
    /// <inheritdoc />
    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (document.Components?.Schemas is not { } schemas)
        {
            return Task.CompletedTask;
        }

        foreach (var property in schemas.Values.SelectMany(schema => schema.Properties?.Values ?? []))
        {
            LiftReferenceDescription(property);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Copies the description of the <c>$ref</c> branch of a <c>oneOf</c> wrapper onto the wrapper,
    /// unless the wrapper already has one, and removes it from the branch.
    /// </summary>
    private static void LiftReferenceDescription(IOpenApiSchema property)
    {
        if (property is not OpenApiSchema { OneOf: { } branches } wrapper
            || !string.IsNullOrEmpty(wrapper.Description))
        {
            return;
        }

        var reference = branches.OfType<OpenApiSchemaReference>()
            .FirstOrDefault(branch => !string.IsNullOrEmpty(branch.Description));

        if (reference is null)
        {
            return;
        }

        wrapper.Description = reference.Description;
        reference.Description = null;
    }
}
