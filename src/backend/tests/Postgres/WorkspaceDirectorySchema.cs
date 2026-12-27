using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MyProject.Infrastructure.Persistence;
using Npgsql;

namespace MyProject.Tests.Postgres;

/// <summary>
/// The application's EF schema with the owner-applied row security artifact
/// (<c>src/backend/database/workspace-directory-row-security.sql</c>) forcing policies on the five workspace
/// directory tables, shared by the component and API test projects. The owner preparation command embeds the same artifact.
/// </summary>
internal static class WorkspaceDirectorySchema
{
    /// <summary>The exact row security artifact, copied next to the test assembly.</summary>
    private static readonly Lazy<string> RowSecuritySql = new(() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Postgres", "workspace-directory-row-security.sql")));

    /// <summary>The directory tables under forced row security, all in the <c>auth</c> schema.</summary>
    internal static readonly string[] Tables =
        ["Workspaces", "WorkspaceMemberships", "WorkspaceRoles", "WorkspaceRoleAssignments", "WorkspaceRolePermissions"];

    private static readonly Lazy<(string Sql, string[] Schemas)> ApplicationSchema = new(() =>
    {
        // Never connects: the script and schema list come from the application's EF model.
        using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql("Host=127.0.0.1").Options);
        var schemas = db.Model.GetEntityTypes().Select(e => e.GetSchema()).OfType<string>().Distinct().ToArray();
        var script = db.Database.GetMigrations().Any()
            ? db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.NoTransactions)
            : db.Database.GenerateCreateScript();
        return (script, schemas);
    });

    /// <summary>Create a restricted-role database holding the application schema without row security.</summary>
    internal static Task<PostgresRestrictedRoleDatabase> CreateUnsecuredDatabaseAsync() =>
        PostgresRestrictedRoleDatabase.CreateAsync(ApplicationSchema.Value.Sql, ApplicationSchema.Value.Schemas);

    /// <summary>Create a restricted-role database holding the application schema and the applied row security artifact.</summary>
    internal static async Task<PostgresRestrictedRoleDatabase> CreateDatabaseAsync()
    {
        var database = await CreateUnsecuredDatabaseAsync();
        try
        {
            await ApplyRowSecurityAsync(database, database.OwnerRole);
            await VerifyRuntimeAsync(database);
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Run the artifact as its own command on a dedicated connection, as <paramref name="role"/> (or the superuser
    /// login when null) with the session's <paramref name="searchPath"/> (the fixture's <c>app</c> schema by
    /// default), the way an operator session would. The artifact opens and commits its own transaction; a failure
    /// leaves it aborted, and closing the connection rolls it back.
    /// </summary>
    internal static async Task ApplyRowSecurityAsync(PostgresRestrictedRoleDatabase database, string? role,
        string searchPath = PostgresRestrictedRoleDatabase.Schema)
    {
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(database.AdminConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        var session = role is null ? "" : $"SET ROLE {role}; ";
        await using (var setup = new NpgsqlCommand($"{session}SET search_path = {searchPath}", connection))
        {
            await setup.ExecuteNonQueryAsync();
        }
        await using var command = new NpgsqlCommand(RowSecuritySql.Value, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Run the same read-only verification as a deployment, logging in as the runtime role.</summary>
    internal static async Task VerifyRuntimeAsync(PostgresRestrictedRoleDatabase database, string? settings = null)
    {
        await using var connection = await database.CreateRuntimeDataSource().OpenConnectionAsync();
        if (settings is not null)
        {
            await using var setup = new NpgsqlCommand(settings, connection);
            await setup.ExecuteNonQueryAsync();
        }

        await RuntimeDatabaseVerifier.VerifyDirectoryAsync(connection, CancellationToken.None);
    }

    /// <summary>Assert that every directory table exists, is owned by the owner role and forces row security.</summary>
    internal static async Task AssertForcedAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT c.relname::text, pg_get_userbyid(c.relowner)::text, c.relrowsecurity, c.relforcerowsecurity
            FROM pg_class c WHERE c.relnamespace = 'auth'::regnamespace AND c.relname = ANY (@tables)
            ORDER BY c.relname COLLATE "C"
            """, connection);
        command.Parameters.AddWithValue("tables", Tables);
        await using var reader = await command.ExecuteReaderAsync();

        var tables = new List<string>();
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
            Assert.Equal(database.OwnerRole, reader.GetString(1));
            Assert.True(reader.GetBoolean(2));
            Assert.True(reader.GetBoolean(3));
        }
        Assert.Equal(Tables.Order(StringComparer.Ordinal), tables);
    }
}
