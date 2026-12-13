using System.Net;
using MyProject.Api.Tests.Fixtures;

namespace MyProject.Api.Tests.OpenApi;

/// <summary>
/// Exports the v1 OpenAPI document from the in-process test host, so frontend types can be
/// regenerated without a running API, database or Docker (see <c>.claude/skills/gen-types</c>).
/// </summary>
public class OpenApiDocumentExportTests
{
    /// <summary>
    /// Environment variable holding the file path the document is written to. The test is skipped when it is unset.
    /// </summary>
    public const string ExportPathVariable = "OPENAPI_EXPORT_PATH";

    /// <summary>
    /// Fetches <c>/openapi/v1.json</c> through <see cref="CustomWebApplicationFactory"/> (Testing environment,
    /// InMemory database) and writes the response body unchanged to the path in <see cref="ExportPathVariable"/>.
    /// </summary>
    [OpenApiExportFact]
    public async Task V1Document_ExportPathSet_IsWritten()
    {
        var exportPath = Environment.GetEnvironmentVariable(ExportPathVariable);
        if (string.IsNullOrWhiteSpace(exportPath))
        {
            Assert.Fail($"{ExportPathVariable} is not set.");
        }

        var path = Path.GetFullPath(exportPath);

        await using var factory = new CustomWebApplicationFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var document = await response.Content.ReadAsByteArrayAsync();
        if (Path.GetDirectoryName(path) is { } directory)
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllBytesAsync(path, document);
    }

    /// <summary>
    /// A <see cref="FactAttribute"/> that skips the test unless <see cref="ExportPathVariable"/> is set,
    /// so the normal test run never boots a host or writes a file for it.
    /// </summary>
    private sealed class OpenApiExportFactAttribute : FactAttribute
    {
        /// <summary>
        /// Sets <see cref="FactAttribute.Skip"/> when the export path variable is missing or empty.
        /// </summary>
        public OpenApiExportFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ExportPathVariable)))
            {
                Skip = $"Set {ExportPathVariable} to export the OpenAPI document (gen-types skill).";
            }
        }
    }
}
