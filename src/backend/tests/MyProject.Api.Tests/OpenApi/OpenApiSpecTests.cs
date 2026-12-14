using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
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
        using var client = factory.CreateClient();
        var spec = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"));

        Assert.NotNull(spec?["paths"]?[path]?[method]?["responses"]?[status]);
    }

    [Theory]
    [InlineData("/api/v1/admin/users")]
    [InlineData("/api/v1/admin/roles")]
    public async Task AdminCreate_201_ReferencesCreatedResponse(string path)
    {
        using var client = factory.CreateClient();
        var spec = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"));

        var schema = spec?["paths"]?[path]?["post"]?["responses"]?["201"]?["content"]?["application/json"]?["schema"];
        Assert.Equal("#/components/schemas/CreatedResponse", schema?["$ref"]?.GetValue<string>());
    }

    [Fact]
    public async Task Register_201_StillReferencesRegisterResponse()
    {
        using var client = factory.CreateClient();
        var spec = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"));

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
        using var client = factory.CreateClient();
        var spec = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"));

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
    [InlineData("post", "/api/auth/external/callback", "404")]
    [InlineData("post", "/api/auth/external/unlink", "404")]
    [InlineData("post", "/api/auth/external/set-password", "404")]
    [InlineData("post", "/api/auth/logout", "429")]
    [InlineData("get", "/api/auth/external/providers", "429")]
    public async Task Auth_DeclaresReachableStatus(string method, string path, string status)
    {
        using var client = factory.CreateClient();
        var spec = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"));

        Assert.NotNull(spec?["paths"]?[path]?[method]?["responses"]?[status]);
    }

    private async Task<List<(string Location, string? OperationId, JsonNode? Node)>> GetOperationsAsync()
    {
        string[] httpMethods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

        using var client = factory.CreateClient();
        var spec = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"));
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

    private async Task<JsonNode> GetSchemaAsync(string schemaName)
    {
        using var client = factory.CreateClient();
        var spec = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"));

        var schema = spec?["components"]?["schemas"]?[schemaName];
        Assert.NotNull(schema);
        return schema;
    }

    private async Task<JsonNode> GetPropertyAsync(string schemaName, string propertyName)
    {
        using var client = factory.CreateClient();
        var spec = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"));

        var property = spec?["components"]?["schemas"]?[schemaName]?["properties"]?[propertyName];
        Assert.NotNull(property);
        return property;
    }
}
