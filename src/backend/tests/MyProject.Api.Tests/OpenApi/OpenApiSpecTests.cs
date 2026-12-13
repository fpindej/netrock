using System.Text.Json.Nodes;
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
