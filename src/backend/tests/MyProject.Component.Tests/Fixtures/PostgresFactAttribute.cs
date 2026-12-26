namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// A test that needs a real PostgreSQL database. It runs only when the <see cref="ConnectionStringVariable"/>
/// environment variable holds a connection string to a disposable database, and is skipped otherwise, so the
/// default test run needs no database. Some of these tests create and drop their own databases next to the
/// configured one, so the connection's role needs <c>CREATEDB</c>. Restricted-role tests
/// (<see cref="PostgresRestrictedRoleDatabase"/>) also create and drop cluster roles, so they need a superuser on a
/// loopback server with the <c>test_disposable</c> maintenance database used by the test script and CI.
/// </summary>
internal sealed class PostgresFactAttribute : FactAttribute
{
    /// <summary>The environment variable that opts the PostgreSQL tests in.</summary>
    public const string ConnectionStringVariable = "TEST_POSTGRES_CONNECTION_STRING";

    /// <summary>Skips the test unless <see cref="ConnectionStringVariable"/> is set.</summary>
    public PostgresFactAttribute()
    {
        if (ConnectionString is null)
        {
            Skip = $"Run src/backend/test-postgres.sh to provision a disposable server and set {ConnectionStringVariable}.";
        }
    }

    /// <summary>The opt-in connection string, or <c>null</c> when the variable is unset or empty.</summary>
    public static string? ConnectionString =>
        Environment.GetEnvironmentVariable(ConnectionStringVariable) is { Length: > 0 } value ? value : null;
}
