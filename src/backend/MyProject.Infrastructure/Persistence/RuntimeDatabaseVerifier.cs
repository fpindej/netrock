using Npgsql;

namespace MyProject.Infrastructure.Persistence;

/// <summary>Read-only checks on a direct runtime connection before application traffic or job dispatch.</summary>
internal static class RuntimeDatabaseVerifier
{
    /// <summary>Last schema installed by the pinned Hangfire.PostgreSql package.</summary>
    internal const int HangfireVersion = 23;

    // Use the same versioned SQL as the operator's psql preflight, including its read-only transaction.
    private static readonly Lazy<string> DirectoryScript = new(() =>
    {
        const string resource = "verify-workspace-directory.sql";
        using var stream = typeof(RuntimeDatabaseVerifier).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing runtime database check: {resource}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    /// <summary>Checks login privileges, directory policies and the absence of inherited workspace context.</summary>
    /// <param name="connection">Open runtime connection outside any transaction. Dispose it on failure.</param>
    /// <param name="cancellationToken">Startup cancellation.</param>
    internal static async Task VerifyDirectoryAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DirectoryScript.Value, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Refuses missing, older and newer job stores before Hangfire starts any workers.</summary>
    /// <param name="connection">Open runtime connection.</param>
    /// <param name="cancellationToken">Startup cancellation.</param>
    internal static async Task VerifyHangfireAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT max(version) FROM hangfire.schema", connection);
        if (await command.ExecuteScalarAsync(cancellationToken) is not int version || version != HangfireVersion)
        {
            throw new InvalidOperationException(
                $"Expected Hangfire schema version {HangfireVersion}. Run database preparation for this application version.");
        }
    }
}
