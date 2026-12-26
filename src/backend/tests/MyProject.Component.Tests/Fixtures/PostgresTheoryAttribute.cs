namespace MyProject.Component.Tests.Fixtures;

/// <summary>A <see cref="PostgresFactAttribute"/> with parameters. It is skipped under the same condition.</summary>
internal sealed class PostgresTheoryAttribute : TheoryAttribute
{
    /// <summary>Skips the test when a <see cref="PostgresFactAttribute"/> would be skipped.</summary>
    public PostgresTheoryAttribute() => Skip = new PostgresFactAttribute().Skip;
}
