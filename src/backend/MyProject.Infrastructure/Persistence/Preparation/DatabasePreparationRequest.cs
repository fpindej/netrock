namespace MyProject.Infrastructure.Persistence.Preparation;

/// <summary>Input of one explicit, one-shot database preparation run by the owner process.</summary>
/// <param name="OwnerConnectionString">
/// A login that owns the application objects and connects as itself, never through <c>SET ROLE</c>. It is used for
/// migrations, the Hangfire installer, row security and grants, and is never logged.
/// </param>
/// <param name="RuntimeRole">
/// The existing, data-only login the API runs as. Preparation never creates it, changes its attributes or needs its
/// password; it only grants data access on the application's objects.
/// </param>
/// <param name="HangfireEnabled">Whether to install the Hangfire schema and grant the runtime role access to it.</param>
/// <param name="InitializeMultipleWorkspaces">Opt in only when creating an empty, workspace-native installation.</param>
internal sealed record DatabasePreparationRequest(string OwnerConnectionString, string RuntimeRole, bool HangfireEnabled,
    bool InitializeMultipleWorkspaces = false);
