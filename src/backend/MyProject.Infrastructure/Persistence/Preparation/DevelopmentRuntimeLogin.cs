using Npgsql;

namespace MyProject.Infrastructure.Persistence.Preparation;

/// <summary>Bootstraps the local AppHost's runtime login on a dedicated development cluster.</summary>
internal static class DevelopmentRuntimeLogin
{
    internal static async Task ProvisionAsync(NpgsqlConnection connection, string role, string password, CancellationToken token)
    {
        if (role != "app_runtime" || password.Length != 64 || !password.All(char.IsAsciiLetterOrDigit))
        {
            throw new InvalidOperationException("The development login requires the AppHost role and a generated password.");
        }

        // No interpolated password in command text, connection pools or application logs.
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var secret = new NpgsqlCommand(
            "SELECT pg_catalog.set_config('app.bootstrap_password', $1, true)", connection, transaction);
        secret.Parameters.AddWithValue(password);
        await secret.ExecuteNonQueryAsync(token);

        // A role is cluster-wide. Refuse an unrelated existing login even with the expected name.
        const string sql = """
            SET LOCAL search_path = pg_catalog, pg_temp;
            DO $provision$
            BEGIN
                IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'app_runtime') THEN
                    CREATE ROLE app_runtime LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
                    COMMENT ON ROLE app_runtime IS 'Aspire development runtime v1';
                ELSIF NOT EXISTS (
                    SELECT FROM pg_roles r
                    WHERE rolname = 'app_runtime' AND rolcanlogin AND NOT
                        (rolsuper OR rolcreaterole OR rolcreatedb OR rolreplication OR rolbypassrls OR rolinherit)
                      AND shobj_description(r.oid, 'pg_authid') = 'Aspire development runtime v1'
                      AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member = r.oid)
                ) THEN
                    RAISE EXCEPTION 'Refusing to reset an unmanaged or privileged runtime login.';
                END IF;
                EXECUTE format('ALTER ROLE app_runtime PASSWORD %L', current_setting('app.bootstrap_password'));
            END
            $provision$;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }
}
