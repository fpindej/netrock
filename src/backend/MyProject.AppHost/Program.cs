var builder = DistributedApplication.CreateBuilder(args);

var frontendPort = int.TryParse(builder.Configuration["Ports:Frontend"], out var fp) ? fp : 13000;
var apiPort = int.TryParse(builder.Configuration["Ports:Api"], out var ap) ? ap : 13002;

// Derive infrastructure ports from the base (frontend) port so the entire
// stack lives in one predictable range - no collisions between projects.
// The Aspire dashboard (+1), its OTLP endpoint (+9) and resource service (+10)
// are set by init in Properties/launchSettings.json; keep resources off them.
var pgAdminPort = frontendPort + 3;
var postgresPort = frontendPort + 4;
var storagePort = frontendPort + 5;
var storageConsolePort = frontendPort + 6;
var mailpitSmtpPort = frontendPort + 7;
var mailpitHttpPort = frontendPort + 8;

// ── API ─────────────────────────────────────────────────────────────────────
// Only the short-lived preparation process receives the database owner's credentials.
const string apiProject = "../MyProject.WebApi/MyProject.WebApi.csproj";
var prepare = builder.AddDotnetProject("prepare-database", apiProject, options =>
    {
        options.ExcludeLaunchProfile = true;
        options.ExcludeKestrelEndpoints = true;
    })
    .WithArgs("--prepare-database");

if (builder.Configuration["DatabasePreparation:InitializeMultipleWorkspaces"] is { } initialMode)
{
    prepare.WithEnvironment("DatabasePreparation__InitializeMultipleWorkspaces", initialMode);
}

var api = builder.AddDotnetProject("api", apiProject)
    .WithEndpoint("http", e =>
    {
        e.Port = apiPort;
        e.IsProxied = false;
    })
    .WaitForCompletion(prepare);

// Keep local storage, database and mail resources out of published deployments.
if (builder.ExecutionContext.IsRunMode)
{
    var storageUser = builder.AddParameter("storage-user");
    var storagePassword = builder.AddParameter("storage-password", secret: true);

    // RustFS (S3-compatible). The API creates the bucket itself on the first S3 health
    // check (/health, /health/ready) or the first upload, whichever comes first, so no
    // AddBucket here. The volume name differs from the old MinIO one on purpose: RustFS
    // runs as UID 10001 and may fail on a MinIO volume, blocking the stack via WaitFor.
    var storage = builder.AddRustFs("storage",
            accessKey: storageUser,
            secretKey: storagePassword,
            port: storagePort,
            consolePort: storageConsolePort)
        .WithImageTag("1.0.7")
        .WithDataVolume("{INIT_PROJECT_SLUG}-{INIT_VOLUME_ID}-rustfs-data");

    api.WaitFor(storage)
        .WithEnvironment("FileStorage__Endpoint", storage.Resource.PrimaryEndpoint)
        .WithEnvironment("FileStorage__AccessKey", storage.Resource.AccessKey)
        .WithEnvironment("FileStorage__SecretKey", storage.Resource.SecretKey)
        .WithEnvironment("FileStorage__BucketName", "{INIT_PROJECT_SLUG}-files")
        .WithEnvironment("FileStorage__UseSSL", "false");

    // By default both local API instances read the same WebApi User Secrets.
    if (!string.IsNullOrWhiteSpace(builder.Configuration["Parameters:jwt-secret"]))
    {
        api.WithEnvironment("Authentication__Jwt__Key", builder.AddParameter("jwt-secret", secret: true));
    }

    var pgPassword = builder.AddParameter("postgres-password", secret: true);
    var postgres = builder.AddPostgres("db", password: pgPassword)
        .WithEndpoint("tcp", e => e.Port = postgresPort)
        .WithDataVolume("{INIT_PROJECT_SLUG}-{INIT_VOLUME_ID}-db-data")
        .WithPgAdmin(pgAdmin => pgAdmin.WithEndpoint("http", e => e.Port = pgAdminPort));
    var db = postgres.AddDatabase("Database");
    prepare.WithReference(db).WaitFor(db);

    // Init generates a separate local password so a second API instance can share the same login.
    var runtimePassword = builder.AddParameter("runtime-db-password", secret: true);
    prepare.WithEnvironment("DOTNET_ENVIRONMENT", "Development")
        .WithEnvironment("DatabasePreparation__RuntimeRole", "app_runtime")
        .WithEnvironment("DatabasePreparation__DevelopmentPassword", runtimePassword);
    api.WithEnvironment("ConnectionStrings__Database", ReferenceExpression.Create(
        $"Host={postgres.Resource.Host};Port={postgres.Resource.Port};Database={db.Resource.DatabaseName};Username=app_runtime;Password={runtimePassword}"));

    // The Anthropic SDK would otherwise forward headers from unrelated tools in the developer's shell.
    api.WithEnvironment("ANTHROPIC_CUSTOM_HEADERS", string.Empty);

    var mailpit = builder.AddMailPit("mailpit", httpPort: mailpitHttpPort, smtpPort: mailpitSmtpPort);
    api.WaitFor(mailpit)
        .WithEnvironment("Email__Smtp__Host", mailpit.Resource.Host)
        .WithEnvironment("Email__Smtp__Port", () => mailpitSmtpPort.ToString())
        .WithEnvironment("Email__Smtp__UseSsl", "false");
}
else
{
    // Published deployments supply an existing runtime login and a separate connection for it.
    prepare.WithReference(builder.AddConnectionString("owner-database"), "Database")
        .WithEnvironment("DatabasePreparation__RuntimeRole", builder.AddParameter("runtime-db-role"));
    // The API applies its own trusted proxy list. Omit Aspire's automatic middleware.
    api.DisableForwardedHeaders()
        .WithReference(builder.AddConnectionString("runtime-database"), "Database")
        .WithEnvironment("FileStorage__Endpoint", builder.AddParameter("storage-endpoint"))
        .WithEnvironment("FileStorage__AccessKey", builder.AddParameter("storage-access-key", secret: true))
        .WithEnvironment("FileStorage__SecretKey", builder.AddParameter("storage-secret-key", secret: true))
        .WithEnvironment("FileStorage__BucketName", builder.AddParameter("storage-bucket"))
        .WithEnvironment("FileStorage__UseSSL", "true")
        .WithEnvironment("Authentication__Jwt__Key", builder.AddParameter("jwt-secret", secret: true))
        .WithEnvironment("Authentication__ExternalProviders__EncryptionKey", builder.AddParameter("oauth-encryption-key", secret: true));
}

// ── Frontend (SvelteKit) ────────────────────────────────────────────────────

var frontend = builder.AddViteApp("frontend", "../../../src/frontend")
    .WithPnpm()
    .WithEndpoint("http", e =>
    {
        e.Port = frontendPort;
        e.IsProxied = false;
    })
    .WaitFor(api);

// Cloudflare's always-pass Turnstile test key, for local runs only, so a fresh clone
// works without src/frontend/.env.local. Process environment wins over .env* files,
// so using a real site key under Aspire requires changing it here.
if (builder.ExecutionContext.IsRunMode)
{
    frontend.WithEnvironment("API_URL", "http://127.0.0.1:" + apiPort)
        .WithEnvironment("TURNSTILE_SITE_KEY", "1x00000000000000000000AA");
}
else
{
    frontend.WithEnvironment("API_URL", builder.AddParameter("api-url"));
}

builder.Build().Run();
