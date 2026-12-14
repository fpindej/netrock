using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace MyProject.WebApi.Features.OpenApi.Transformers;

/// <summary>
/// Marks every always-present property of a response DTO as <c>required</c>.
/// The generator only marks properties required from request-side signals (the C# <c>required</c> keyword,
/// <c>[Required]</c>), so a non-nullable response field such as <c>id</c> would otherwise be optional in
/// generated clients (frontend <c>v1.d.ts</c>). A response DTO is a class in this assembly named <c>*Response</c>;
/// both JSON option sets use <c>DefaultIgnoreCondition = Never</c>, so every declared property is always written.
/// Nullable properties stay optional (<c>x?: T | null</c>), and <see cref="ProblemDetails"/> is left alone.
/// </summary>
/// <remarks>
/// Property sub-schemas are transformed too: a type that only appears as a property (for example
/// <c>RankRangeResponse</c>) still reaches its component schema. See .claude/rules/backend.md and FILEMAP.md.
/// </remarks>
internal sealed class ResponsePropertiesRequiredSchemaTransformer : IOpenApiSchemaTransformer
{
    private const string ResponseSuffix = "Response";

    /// <inheritdoc />
    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        var typeInfo = context.JsonTypeInfo;

        if (!IsResponseDto(typeInfo) || schema.Properties is not { Count: > 0 })
        {
            return Task.CompletedTask;
        }

        foreach (var property in typeInfo.Properties.Where(IsAlwaysPresent))
        {
            schema.Required ??= new HashSet<string>();
            schema.Required.Add(property.Name);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Whether the type is an object response DTO declared in the WebApi assembly (never a ProblemDetails).
    /// </summary>
    private static bool IsResponseDto(JsonTypeInfo typeInfo)
    {
        var type = typeInfo.Type;

        return typeInfo.Kind == JsonTypeInfoKind.Object
               && type.Assembly == typeof(ResponsePropertiesRequiredSchemaTransformer).Assembly
               && type.Name.EndsWith(ResponseSuffix, StringComparison.Ordinal)
               && !typeof(ProblemDetails).IsAssignableFrom(type);
    }

    /// <summary>
    /// Whether the property is always written with a non-null value: it has a getter, no conditional
    /// serialization, is not extension data, and neither its getter nor its type allows null.
    /// </summary>
    private static bool IsAlwaysPresent(JsonPropertyInfo property) =>
        property.Get is not null
        && property.ShouldSerialize is null
        && !property.IsExtensionData
        && !property.IsGetNullable
        && Nullable.GetUnderlyingType(property.PropertyType) is null;
}
