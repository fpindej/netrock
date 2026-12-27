using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The retention purge reuses <c>verify-workspace-assistant-history.sql</c> inside its own transaction. Only the
/// script's own <c>BEGIN READ ONLY;</c> and <c>COMMIT;</c> may be replaced; any other wrapper is refused.
/// </summary>
public class RuntimeDatabaseVerifierScriptTests
{
    private static readonly string HistoryScript = ReadEmbedded("verify-workspace-assistant-history.sql").ReplaceLineEndings("\n");

    [Fact]
    public void HistoryTransactionBody_HistoryScript_KeepsEverythingBetweenItsOwnBoundaries()
    {
        var body = RuntimeDatabaseVerifier.HistoryTransactionBody(HistoryScript);

        Assert.StartsWith("SET LOCAL search_path = pg_catalog, pg_temp;", body, StringComparison.Ordinal);
        Assert.EndsWith("$verify$;", body.TrimEnd(), StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN READ ONLY", body, StringComparison.Ordinal);
        Assert.DoesNotContain("COMMIT", body, StringComparison.Ordinal);
        Assert.Contains("LOCK TABLE auth.\"WorkspaceConversations\"", body, StringComparison.Ordinal);
        Assert.Contains("'workspace-assistant-history-row-security v2'", body, StringComparison.Ordinal);
        Assert.Equal(body, RuntimeDatabaseVerifier.HistoryTransactionBody(HistoryScript.ReplaceLineEndings("\r\n")));
    }

    [Theory]
    [InlineData("BEGIN READ ONLY;", "BEGIN;")]
    [InlineData("BEGIN READ ONLY;", "START TRANSACTION READ ONLY;")]
    [InlineData("\nCOMMIT;", "\nROLLBACK;")]
    [InlineData("\nCOMMIT;", "\nCOMMIT;\nSELECT 1;")]
    [InlineData("SET LOCAL lock_timeout = '5s';", "SET lock_timeout = '5s';")]
    [InlineData("SET LOCAL lock_timeout = '5s';", "SET LOCAL lock_timeout = '5s';\nCOMMIT;")]
    [InlineData("SET LOCAL lock_timeout = '5s';", "SET LOCAL lock_timeout = '5s'; COMMIT;")]
    [InlineData("$verify$;\n", "$verify$;\nCOMMIT;\nBEGIN;\n")]
    [InlineData("$verify$;\n", "$verify$;\nDO $verify$ BEGIN NULL; END $verify$;\n")]
    public void HistoryTransactionBody_ChangedWrapper_IsRefused(string original, string changed)
    {
        Assert.Contains(original, HistoryScript, StringComparison.Ordinal);
        var script = HistoryScript.Replace(original, changed, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() => RuntimeDatabaseVerifier.HistoryTransactionBody(script));
    }

    private static string ReadEmbedded(string name)
    {
        using var stream = typeof(RuntimeDatabaseVerifier).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing embedded script {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
