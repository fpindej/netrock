using Microsoft.EntityFrameworkCore;
using MyProject.Infrastructure.Persistence;
using Npgsql;

namespace MyProject.Tests.Postgres;

/// <summary>
/// The application's EF schema with test-only forced row security on the five workspace directory tables, shared
/// by the component and API test projects. No production code enables these policies.
/// </summary>
internal static class WorkspaceDirectorySchema
{
    // Test-only policies. Each scope function yields NULL unless its setting is the only one set, so every permissive
    // policy carries the exclusivity itself. Membership policies never read Workspaces, so the workspace account
    // policy's one-way EXISTS cannot recurse. The account lock policy lets the guard's FOR UPDATE see every own
    // membership while WITH CHECK (false) refuses every real update.
    private const string Policies = """
        CREATE FUNCTION app.tenant_scope() RETURNS uuid LANGUAGE sql STABLE AS $$
            SELECT NULLIF(current_setting('app.tenant_id', true), '')::uuid
            WHERE NULLIF(current_setting('app.account_id', true), '') IS NULL $$;
        CREATE FUNCTION app.account_scope() RETURNS uuid LANGUAGE sql STABLE AS $$
            SELECT NULLIF(current_setting('app.account_id', true), '')::uuid
            WHERE NULLIF(current_setting('app.tenant_id', true), '') IS NULL $$;

        ALTER TABLE auth."Workspaces" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE auth."Workspaces" FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON auth."Workspaces"
            USING ("Id" = app.tenant_scope()) WITH CHECK ("Id" = app.tenant_scope());
        CREATE POLICY account_member ON auth."Workspaces" FOR SELECT
            USING (EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" m
                           WHERE m."TenantId" = "Workspaces"."Id" AND m."UserId" = app.account_scope()));

        ALTER TABLE auth."WorkspaceMemberships" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE auth."WorkspaceMemberships" FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON auth."WorkspaceMemberships"
            USING ("TenantId" = app.tenant_scope()) WITH CHECK ("TenantId" = app.tenant_scope());
        CREATE POLICY account_read ON auth."WorkspaceMemberships" FOR SELECT
            USING ("UserId" = app.account_scope());
        CREATE POLICY account_lock ON auth."WorkspaceMemberships" FOR UPDATE
            USING ("UserId" = app.account_scope()) WITH CHECK (false);
        CREATE POLICY account_leave ON auth."WorkspaceMemberships" FOR DELETE
            USING ("UserId" = app.account_scope() AND NOT "Owner");

        ALTER TABLE auth."WorkspaceRoles" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE auth."WorkspaceRoles" FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON auth."WorkspaceRoles"
            USING ("TenantId" = app.tenant_scope()) WITH CHECK ("TenantId" = app.tenant_scope());

        ALTER TABLE auth."WorkspaceRoleAssignments" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE auth."WorkspaceRoleAssignments" FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON auth."WorkspaceRoleAssignments"
            USING ("TenantId" = app.tenant_scope()) WITH CHECK ("TenantId" = app.tenant_scope());

        ALTER TABLE auth."WorkspaceRolePermissions" ENABLE ROW LEVEL SECURITY;
        ALTER TABLE auth."WorkspaceRolePermissions" FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON auth."WorkspaceRolePermissions"
            USING ("TenantId" = app.tenant_scope()) WITH CHECK ("TenantId" = app.tenant_scope());
        """;

    /// <summary>The directory tables under forced row security, all in the <c>auth</c> schema.</summary>
    internal static readonly string[] Tables =
        ["Workspaces", "WorkspaceMemberships", "WorkspaceRoles", "WorkspaceRoleAssignments", "WorkspaceRolePermissions"];

    private static readonly Lazy<(string Sql, string[] Schemas)> ApplicationSchema = new(() =>
    {
        // Never connects: the script and schema list come from the application's EF model.
        using var db = new MyProjectDbContext(new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql("Host=127.0.0.1").Options);
        var schemas = db.Model.GetEntityTypes().Select(e => e.GetSchema()).OfType<string>().Distinct().ToArray();
        return (db.Database.GenerateCreateScript() + Policies, schemas);
    });

    /// <summary>Create a restricted-role database holding the application schema and the forced directory policies.</summary>
    internal static Task<PostgresRestrictedRoleDatabase> CreateDatabaseAsync() =>
        PostgresRestrictedRoleDatabase.CreateAsync(ApplicationSchema.Value.Sql, ApplicationSchema.Value.Schemas);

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
