using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MyProject.Infrastructure.Persistence;

/// <summary>
/// A new EF mapping must not silently receive global runtime DML. Review both the schema and the
/// table name before migrations or startup. Workspace tables also require their own policy installer
/// and exact verifier. The catalog check below is a backstop, not a check of policy semantics.
/// </summary>
internal static class TableOwnership
{
    /// <summary>Returns the reviewed mappings used to provision and verify the runtime login.</summary>
    internal static (string Schema, string Name, bool Workspace)[] Review(MyProjectDbContext db)
        => db.Model.GetRelationalModel().Tables
            .Select(t => (Schema: t.Schema ?? "public", t.Name))
            .OrderBy(t => t.Schema, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => (t.Schema, t.Name, RequiresWorkspacePolicy(t.Schema, t.Name))).ToArray();

    /// <summary>Rejects unclassified tables even when they have no conventional tenant column.</summary>
    internal static bool RequiresWorkspacePolicy(string schema, string name) => (schema, name) switch
    {
        // Workspace data, including the directory itself. See the embedded verify-*.sql scripts.
        ("auth", "Workspaces" or "WorkspaceMemberships" or "WorkspaceRoles" or "WorkspaceRoleAssignments"
            or "WorkspaceRolePermissions" or "WorkspaceOwnerOffers" or "WorkspaceInvitations"
            or "AssistantWorkspaceUsage" or "AssistantWorkspacePolicies" or "AssistantWorkspaceKeys" or "AssistantFundingUsage"
            or "WorkspaceConversations" or "WorkspaceExchanges") or ("audit", "WorkspaceAuditEvents") => true,

        // Platform operations, installation and account identity. Support grants are platform
        // receipts referenced by the directory policies, not memberships.
        ("auth", "Users" or "UserClaims" or "UserLogins" or "UserTokens" or "UserRoles" or "Roles"
            or "RoleClaims" or "Sessions" or "AdministrativeLocks" or "OwnershipRevocations" or "EmailTokens"
            or "ExternalAuthStates" or "ExternalProviderConfigs" or "RefreshTokens" or "TwoFactorChallenges"
            or "DataProtectionKeys" or "WorkspaceInstallation" or "WorkspaceSupportGrants") => false,
        ("audit", "AuditEvents") or ("hangfire", "pausedjobs") => false,

        // Deployment settings and usage, account keys and pre-cutover history and approvals.
        ("public", "AssistantSettings" or "AssistantUsage" or "AssistantPersonalKeys"
            or "AssistantConversations" or "AssistantExchanges" or "AssistantActionApprovals") => false,
        _ => throw new InvalidOperationException(
            $"Unclassified mapped table {schema}.{name}. Review TableOwnership and docs/tenant-boundaries.md before deployment.")
    };

    /// <summary>Refuses missing, unforced and policy-free workspace tables before grants and on every replica.</summary>
    internal static async Task VerifyAsync(NpgsqlConnection connection,
        IEnumerable<(string Schema, string Name, bool Workspace)> tables, CancellationToken cancellationToken)
    {
        var scoped = tables.Where(t => t.Workspace).ToArray();
        const string sql = """
            SELECT pg_catalog.format('%I.%I', m.schema_name, m.table_name)
            FROM ROWS FROM (pg_catalog.unnest(@schemas::text[]), pg_catalog.unnest(@tables::text[]))
                AS m(schema_name, table_name)
            WHERE NOT EXISTS (
                SELECT FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = m.schema_name AND c.relname = m.table_name AND c.relkind = 'r'
                    AND c.relrowsecurity AND c.relforcerowsecurity
                    AND EXISTS (SELECT FROM pg_catalog.pg_policy p WHERE p.polrelid = c.oid))
            ORDER BY 1 LIMIT 1
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("schemas", scoped.Select(t => t.Schema).ToArray());
        command.Parameters.AddWithValue("tables", scoped.Select(t => t.Name).ToArray());
        if (await command.ExecuteScalarAsync(cancellationToken) is string table)
        {
            throw new InvalidOperationException($"Missing workspace table or forced row policies on {table}.");
        }
    }
}
