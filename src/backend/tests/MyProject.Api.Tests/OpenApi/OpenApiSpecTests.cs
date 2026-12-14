using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Api.Tests.Fixtures;

namespace MyProject.Api.Tests.OpenApi;

public class OpenApiSpecTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    [Theory]
    [InlineData("AdminRoleResponse", "lockReason", "treat a value you do not know as locked")]
    [InlineData("RoleDetailResponse", "lockReason", "treat a value you do not know as locked")]
    [InlineData("RoleDetailResponse", "rankRange", "or null when its rank cannot be changed")]
    [InlineData("CallerRoleAuthorityResponse", "newRoleRankRange", "or null when only rank 0 is possible")]
    [InlineData("AssignedRoleResponse", "lockReason", "treat a value you do not know as locked")]
    [InlineData("AssignableRoleResponse", "lockReason", "treat a value you do not know as locked")]
    [InlineData("RolePlacementOptionResponse", "lockReason", "treat a value you do not know as locked")]
    public async Task NullableReferenceProperty_CarriesDescriptionOnProperty(
        string schemaName, string propertyName, string expectedText)
    {
        var property = await GetPropertyAsync(schemaName, propertyName);

        // Client generators read the description beside oneOf, not inside the $ref branch
        Assert.NotNull(property["oneOf"]);
        Assert.Contains(expectedText, property["description"]?.GetValue<string>());
        Assert.All(property["oneOf"]!.AsArray(), branch => Assert.Null(branch?["description"]));
    }

    [Fact]
    public async Task UserRoleAssignmentRelation_CarriesTheOpenSetRuleOnProperty()
    {
        var property = await GetPropertyAsync("UserRoleAssignmentResponse", "relation");

        Assert.Contains("treat a value you do not know as the caller not outranking the user",
            property["description"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("RolePlacement", new[] { "Above", "SameAs", "Below", "NoAuthority" })]
    [InlineData("RolePlacementLockReason", new[]
    {
        "RolesManageNotHeld", "SystemRoleFixed", "RankAtOrAboveCaller", "PermissionsNotHeld", "CurrentPosition",
        "AtOrAboveCallerRank", "HoldersNotVerified", "NoRoom"
    })]
    public async Task PlacementEnums_AreNamedStringEnums(string schemaName, string[] expectedValues)
    {
        var schema = await GetSchemaAsync(schemaName);

        Assert.Equal("string", schema["type"]?.GetValue<string>());
        Assert.Equal(expectedValues, schema["enum"]!.AsArray().Select(value => value!.GetValue<string>()));
    }

    [Fact]
    public async Task SetRolePositionRequest_RequiresThePlacement()
    {
        var schema = await GetSchemaAsync("SetRolePositionRequest");

        Assert.Contains("placement", schema["required"]!.AsArray().Select(value => value!.GetValue<string>()));
    }

    [Theory]
    [InlineData("/api/v1/admin/roles/{id}/placements", "get", "200")]
    [InlineData("/api/v1/admin/roles/{id}/position", "put", "429")]
    public async Task PlacementEndpoints_AreDocumented(string path, string method, string status)
    {
        var spec = await GetSpecAsync();

        Assert.NotNull(spec?["paths"]?[path]?[method]?["responses"]?[status]);
    }

    [Theory]
    [InlineData("/api/v1/admin/users")]
    [InlineData("/api/v1/admin/roles")]
    public async Task AdminCreate_201_ReferencesCreatedResponse(string path)
    {
        var spec = await GetSpecAsync();

        var schema = spec?["paths"]?[path]?["post"]?["responses"]?["201"]?["content"]?["application/json"]?["schema"];
        Assert.Equal("#/components/schemas/CreatedResponse", schema?["$ref"]?.GetValue<string>());
    }

    [Fact]
    public async Task Register_201_StillReferencesRegisterResponse()
    {
        var spec = await GetSpecAsync();

        var schema = spec?["paths"]?["/api/auth/register"]?["post"]?["responses"]?["201"]?["content"]?["application/json"]?["schema"];
        Assert.Equal("#/components/schemas/RegisterResponse", schema?["$ref"]?.GetValue<string>());
    }

    [Fact]
    public async Task EveryOperation_HasAUniqueOperationId()
    {
        var operations = await GetOperationsAsync();

        var missing = operations
            .Where(operation => string.IsNullOrEmpty(operation.OperationId))
            .Select(operation => operation.Location)
            .ToList();
        var duplicates = operations
            .Where(operation => !string.IsNullOrEmpty(operation.OperationId))
            .GroupBy(operation => operation.OperationId, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(operation => operation.Location))}")
            .ToList();

        Assert.NotEmpty(operations);
        Assert.True(missing.Count == 0, $"Operations without an operationId: {string.Join("; ", missing)}");
        Assert.True(duplicates.Count == 0, $"Duplicate operationIds: {string.Join("; ", duplicates)}");
    }

    [Theory]
    [InlineData("/api/auth/login", "post", "Auth_Login")]
    [InlineData("/api/auth/two-factor/login", "post", "TwoFactor_Login")]
    public async Task OperationId_IsControllerAndActionName(string path, string method, string expectedId)
    {
        var spec = await GetSpecAsync();

        Assert.Equal(expectedId, spec?["paths"]?[path]?[method]?["operationId"]?.GetValue<string>());
    }

    [Fact]
    public async Task EveryResponse_HasADocumentedDescription()
    {
        // An undocumented status gets the reason phrase ("Bad Request") from the generator: a
        // /// <response code="N"> tag per [ProducesResponseType] status replaces it
        var reasonPhrases = Enumerable.Range(100, 500)
            .Select(ReasonPhrases.GetReasonPhrase)
            .Where(phrase => !string.IsNullOrEmpty(phrase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var operations = await GetOperationsAsync();

        var undocumented = operations
            .SelectMany(operation => (operation.Node?["responses"]?.AsObject() ?? [])
                .Where(response =>
                {
                    var description = response.Value?["description"]?.GetValue<string>();
                    return string.IsNullOrWhiteSpace(description) || reasonPhrases.Contains(description.Trim());
                })
                .Select(response => $"{operation.Location} {response.Key}"))
            .ToList();

        Assert.NotEmpty(operations);
        Assert.True(undocumented.Count == 0,
            $"Responses without a <response> description: {string.Join("; ", undocumented)}");
    }

    [Theory]
    [InlineData("post", "/api/auth/external/callback", "401")]
    [InlineData("post", "/api/auth/external/unlink", "401")]
    [InlineData("post", "/api/auth/external/set-password", "401")]
    [InlineData("post", "/api/auth/password/change", "401")]
    [InlineData("post", "/api/auth/email/resend-verification", "401")]
    [InlineData("post", "/api/auth/password/forgot", "204")]
    [InlineData("post", "/api/auth/password/reset", "204")]
    [InlineData("post", "/api/auth/email/verify", "204")]
    [InlineData("post", "/api/auth/email/resend-verification", "204")]
    [InlineData("post", "/api/auth/logout", "429")]
    [InlineData("get", "/api/auth/external/providers", "429")]
    public async Task Auth_DeclaresReachableStatus(string method, string path, string status)
    {
        var spec = await GetSpecAsync();

        Assert.NotNull(spec?["paths"]?[path]?[method]?["responses"]?[status]);
    }

    [Theory]
    [InlineData("post", "/api/auth/external/callback", "404")]
    [InlineData("post", "/api/auth/external/unlink", "404")]
    [InlineData("post", "/api/auth/external/set-password", "404")]
    [InlineData("post", "/api/auth/password/forgot", "200")]
    [InlineData("post", "/api/auth/password/reset", "200")]
    [InlineData("post", "/api/auth/email/verify", "200")]
    [InlineData("post", "/api/auth/email/resend-verification", "200")]
    public async Task Auth_DoesNotDeclareUnreachableStatus(string method, string path, string status)
    {
        var spec = await GetSpecAsync();

        Assert.NotNull(spec?["paths"]?[path]?[method]);
        Assert.Null(spec?["paths"]?[path]?[method]?["responses"]?[status]);
    }

    [Fact]
    public async Task EverySuccessWithoutABody_Is204()
    {
        // A success with no body is 204 No Content; a 2xx other than 201 and 204 must declare its content
        var operations = await GetOperationsAsync();

        var bodiless = operations
            .SelectMany(operation => (operation.Node?["responses"]?.AsObject() ?? [])
                .Where(response => response.Key.StartsWith('2') && response.Key is not "201" and not "204"
                                   && (response.Value?["content"]?.AsObject().Count ?? 0) == 0)
                .Select(response => $"{operation.Location} {response.Key}"))
            .ToList();

        Assert.NotEmpty(operations);
        Assert.True(bodiless.Count == 0,
            $"Success responses without content (return NoContent() and declare 204): {string.Join("; ", bodiless)}");
    }

    [Fact]
    public async Task NoContentResponses_DeclareNoContent()
    {
        // A 204 never carries a body, so declaring content would make generated clients type one that never arrives
        var operations = await GetOperationsAsync();

        var withContent = operations
            .Where(operation => (operation.Node?["responses"]?["204"]?["content"]?.AsObject().Count ?? 0) > 0)
            .Select(operation => operation.Location)
            .ToList();

        Assert.NotEmpty(operations);
        Assert.True(withContent.Count == 0,
            $"204 responses that declare content: {string.Join("; ", withContent)}");
    }

    [Fact]
    public async Task ResponseSchemas_RequireEveryNonNullableProperty()
    {
        var spec = await GetSpecAsync();
        var schemas = GetComponentSchemas(spec);

        var responseComponents = CollectComponents(schemas, GetResponseSchemas(spec));
        var objectComponents = responseComponents
            .Where(name => IsObjectSchema(schemas[name]) && !IsProblemDetailsSchema(name))
            .ToList();

        var misnamed = objectComponents
            .Where(name => !name.EndsWith("Response", StringComparison.Ordinal))
            .ToList();
        var optional = objectComponents
            .SelectMany(name =>
            {
                var schema = schemas[name]!;
                var required = GetRequired(schema);
                return (schema["properties"]?.AsObject() ?? [])
                    .Where(property => !AllowsNull(property.Value) && !required.Contains(property.Key))
                    .Select(property => $"{name}.{property.Key}");
            })
            .ToList();

        Assert.NotEmpty(objectComponents);
        Assert.True(misnamed.Count == 0,
            $"Response object schemas not named *Response, so their properties are never marked required " +
            $"(rename the type to *Response): {string.Join(", ", misnamed)}");
        Assert.True(optional.Count == 0,
            $"Non-nullable response properties missing from required (mark the property nullable if it can " +
            $"be null, or rename its type to *Response): {string.Join(", ", optional)}");
    }

    [Fact]
    public async Task RequestAndResponseObjectSchemas_ShareNoComponent()
    {
        var spec = await GetSpecAsync();
        var schemas = GetComponentSchemas(spec);
        var operations = GetOperations(spec);

        var requestRoots = operations
            .SelectMany(operation => (operation.Node?["requestBody"]?["content"]?.AsObject() ?? [])
                .Select(content => content.Value?["schema"])
                .Concat((operation.Node?["parameters"]?.AsArray() ?? [])
                    .Select(parameter => parameter?["schema"])));
        var requestComponents = CollectComponents(schemas, requestRoots)
            .Where(name => IsObjectSchema(schemas[name]));
        var responseComponents = CollectComponents(schemas, GetResponseSchemas(spec))
            .Where(name => IsObjectSchema(schemas[name]));

        // A shared object schema would make the response required set leak into request bodies
        var shared = requestComponents.Intersect(responseComponents).ToList();

        Assert.True(shared.Count == 0,
            $"Object schemas reachable from both a request and a response: {string.Join(", ", shared)}");
    }

    [Fact]
    public async Task RequiredProperties_AreAlwaysWrittenOnTheWire()
    {
        var spec = await GetSpecAsync();
        var schemas = GetComponentSchemas(spec);
        var serializerOptions = factory.Services.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        var webApiTypes = typeof(Program).Assembly.GetTypes();

        var checkedSchemas = 0;
        foreach (var (name, schema) in schemas)
        {
            var required = GetRequired(schema!);
            if (required.Count == 0)
            {
                continue;
            }

            var type = Assert.Single(webApiTypes, candidate => candidate.Name == name && !candidate.IsAbstract);
            var json = JsonSerializer.SerializeToNode(CreateInstance(type), type, serializerOptions)!.AsObject();

            var missing = required.Where(key => !json.ContainsKey(key)).ToList();
            Assert.True(missing.Count == 0, $"{name} omits required keys on the wire: {string.Join(", ", missing)}");
            checkedSchemas++;
        }

        Assert.True(checkedSchemas > 0);
    }

    [Fact]
    public void JsonOptions_NeverIgnoreDefaultValues()
    {
        // Every declared property is serialized, which is what makes the required response properties true
        var httpOptions = factory.Services
            .GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        var mvcOptions = factory.Services.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;

        Assert.Equal(JsonIgnoreCondition.Never, httpOptions.DefaultIgnoreCondition);
        Assert.Equal(JsonIgnoreCondition.Never, mvcOptions.DefaultIgnoreCondition);
    }

    [Fact]
    public void ResponseTypes_NeverOmitAPropertyConditionally()
    {
        // A conditional [JsonIgnore] drops the key: on a non-nullable property the spec walk catches it, on a
        // T? property only this check does, so nullable stays "present as null", never "absent"
        var serializerOptions = factory.Services.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        var responseTypes = typeof(Program).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false }
                           && type.Name.EndsWith("Response", StringComparison.Ordinal)
                           && !typeof(ProblemDetails).IsAssignableFrom(type))
            .ToList();

        var conditional = responseTypes
            .Select(type => serializerOptions.GetTypeInfo(type))
            .Where(typeInfo => typeInfo.Kind == JsonTypeInfoKind.Object)
            .SelectMany(typeInfo => typeInfo.Properties
                .Where(property => property.ShouldSerialize is not null)
                .Select(property => $"{typeInfo.Type.Name}.{property.Name}"))
            .ToList();

        Assert.NotEmpty(responseTypes);
        Assert.True(conditional.Count == 0,
            $"Response properties with a conditional ignore, so the key can vanish from the JSON (remove the " +
            $"[JsonIgnore] condition and declare the property T? instead): {string.Join(", ", conditional)}");
    }

    [Theory]
    [InlineData("AdminUserResponse", new[] { "id", "username", "roles" }, new[] { "firstName", "lockoutEnd" })]
    [InlineData("RankRangeResponse", new[] { "min", "max" }, new string[0])]
    [InlineData("ListUsersResponse", new[] { "totalPages" }, new string[0])]
    [InlineData("CreatedResponse", new[] { "id" }, new string[0])]
    public async Task ResponseSchema_RequiredSet_IsPinned(string schemaName, string[] required, string[] optional)
    {
        var schema = await GetSchemaAsync(schemaName);
        var actual = GetRequired(schema);

        Assert.All(required, property => Assert.Contains(property, actual));
        Assert.All(optional, property => Assert.DoesNotContain(property, actual));
    }

    [Fact]
    public async Task ProblemDetails_HasNoRequiredProperties()
    {
        var schema = await GetSchemaAsync("ProblemDetails");

        Assert.Null(schema["required"]);
    }

    [Theory]
    [InlineData("LoginRequest", new[] { "username", "password" })]
    [InlineData("RegisterRequest", new[] { "email", "password", "captchaToken" })]
    [InlineData("CreateRoleRequest", new[] { "name" })]
    public async Task RequestSchema_RequiredSet_IsUnchanged(string schemaName, string[] expected)
    {
        var schema = await GetSchemaAsync(schemaName);

        Assert.Equal(expected.Order(StringComparer.Ordinal), GetRequired(schema).Order(StringComparer.Ordinal));
    }

    private async Task<List<(string Location, string? OperationId, JsonNode? Node)>> GetOperationsAsync() =>
        GetOperations(await GetSpecAsync());

    private static List<(string Location, string? OperationId, JsonNode? Node)> GetOperations(JsonNode? spec)
    {
        string[] httpMethods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

        var paths = spec?["paths"]?.AsObject();
        Assert.NotNull(paths);

        return paths
            .SelectMany(path => path.Value!.AsObject()
                .Where(entry => httpMethods.Contains(entry.Key))
                .Select(entry => (
                    Location: $"{entry.Key.ToUpperInvariant()} {path.Key}",
                    OperationId: entry.Value?["operationId"]?.GetValue<string>(),
                    Node: entry.Value)))
            .ToList();
    }

    private async Task<JsonNode?> GetSpecAsync()
    {
        using var client = factory.CreateClient();
        return JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"));
    }

    private static JsonObject GetComponentSchemas(JsonNode? spec)
    {
        var schemas = spec?["components"]?["schemas"]?.AsObject();
        Assert.NotNull(schemas);
        return schemas;
    }

    private static IEnumerable<JsonNode?> GetResponseSchemas(JsonNode? spec) =>
        GetOperations(spec)
            .SelectMany(operation => (operation.Node?["responses"]?.AsObject() ?? [])
                .SelectMany(response => response.Value?["content"]?.AsObject() ?? [])
                .Select(content => content.Value?["schema"]));

    /// <summary>
    /// Collects the component schema names reachable from the roots through $ref, properties, items,
    /// additionalProperties, allOf, oneOf and anyOf.
    /// </summary>
    private static HashSet<string> CollectComponents(JsonObject schemas, IEnumerable<JsonNode?> roots)
    {
        const string refPrefix = "#/components/schemas/";
        var found = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<JsonNode?>(roots);

        while (pending.Count > 0)
        {
            if (pending.Pop() is not JsonObject node)
            {
                continue;
            }

            if (node["$ref"]?.GetValue<string>() is { } reference
                && reference.StartsWith(refPrefix, StringComparison.Ordinal)
                && found.Add(reference[refPrefix.Length..]))
            {
                pending.Push(schemas[reference[refPrefix.Length..]]);
            }

            foreach (var property in node["properties"]?.AsObject() ?? [])
            {
                pending.Push(property.Value);
            }

            pending.Push(node["items"]);
            pending.Push(node["additionalProperties"]);
            foreach (var branch in new[] { "allOf", "oneOf", "anyOf" }
                         .SelectMany(key => node[key]?.AsArray() ?? []))
            {
                pending.Push(branch);
            }
        }

        return found;
    }

    private static bool IsObjectSchema(JsonNode? schema) =>
        schema?["properties"] is not null || TypeIncludes(schema, "object");

    private static bool IsProblemDetailsSchema(string name) =>
        name.EndsWith("ProblemDetails", StringComparison.Ordinal);

    private static bool AllowsNull(JsonNode? schema) =>
        TypeIncludes(schema, "null")
        || new[] { "oneOf", "anyOf" }.Any(key => (schema?[key]?.AsArray() ?? []).Any(AllowsNull));

    private static bool TypeIncludes(JsonNode? schema, string type) => schema?["type"] switch
    {
        JsonArray types => types.Any(value => value?.GetValue<string>() == type),
        JsonValue value => value.GetValue<string>() == type,
        _ => false
    };

    private static HashSet<string> GetRequired(JsonNode schema) =>
        (schema["required"]?.AsArray() ?? []).Select(value => value!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Creates an instance without running validation or constructors that need arguments. Writable int
    /// properties get 1 so computed getters such as <c>TotalPages</c> do not divide by zero.
    /// </summary>
    private static object CreateInstance(Type type)
    {
        var instance = type.GetConstructor(Type.EmptyTypes) is not null
            ? Activator.CreateInstance(type)!
            : RuntimeHelpers.GetUninitializedObject(type);

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(property => property.PropertyType == typeof(int) && property.CanWrite))
        {
            property.SetValue(instance, 1);
        }

        return instance;
    }

    private async Task<JsonNode> GetSchemaAsync(string schemaName)
    {
        var spec = await GetSpecAsync();

        var schema = GetComponentSchemas(spec)[schemaName];
        Assert.NotNull(schema);
        return schema;
    }

    private async Task<JsonNode> GetPropertyAsync(string schemaName, string propertyName)
    {
        var spec = await GetSpecAsync();

        var property = GetComponentSchemas(spec)[schemaName]?["properties"]?[propertyName];
        Assert.NotNull(property);
        return property;
    }
}
