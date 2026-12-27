// Replaces Program.cs only in the initialized, disposable UpgradeCheck exports.
// Run the production database initializer without starting HTTP, jobs or outbound integrations.
using System.Security.Cryptography;
using UpgradeCheck.Application.Features.Audit;
using UpgradeCheck.Application.Identity.Constants;
using UpgradeCheck.Infrastructure.Features.Jobs.Options;
using UpgradeCheck.Infrastructure.Identity.Extensions;
using UpgradeCheck.Infrastructure.Persistence.Extensions;
using UpgradeCheck.Infrastructure.Tenancy.Extensions;

var database = Environment.GetEnvironmentVariable("PGDATABASE") ?? throw new InvalidOperationException();
var login = Environment.GetEnvironmentVariable("PGUSER") ?? throw new InvalidOperationException();
var password = Environment.GetEnvironmentVariable("PGPASSWORD") ?? throw new InvalidOperationException();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
builder.Configuration.Sources.Clear();
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["ConnectionStrings:Database"] = $"Host=127.0.0.1;Database={database};Username={login};Password={password}",
    ["JobScheduling:Enabled"] = "false",
    ["Authentication:Jwt:Key"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(64)),
    ["Authentication:Jwt:Issuer"] = "upgrade-check",
    ["Authentication:Jwt:Audience"] = "upgrade-check"
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Serilog.ILogger>(new Serilog.LoggerConfiguration().CreateLogger());
builder.Services.AddHybridCache();
builder.Services.AddOptions<JobSchedulingOptions>().BindConfiguration(JobSchedulingOptions.SectionName);
builder.Services.AddPersistence(builder.Configuration);
builder.Services.AddIdentityServices(builder.Configuration);
builder.Services.AddUserContext();
builder.Services.AddTenantContext();

await using var app = builder.Build();
try
{
    await app.InitializeDatabaseAsync();
    Console.WriteLine("Database initialization completed");
}
catch (InvalidOperationException ex) when (Environment.GetEnvironmentVariable("EXPECT_CUTOVER") == "1" &&
    ex.Message == "Workspace installation missing. Complete database preparation or the reviewed offline cutover before startup.")
{
    Console.WriteLine("Startup refused before workspace cutover");
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
    return;
}

foreach (var code in AppPermissions.All.Order(StringComparer.Ordinal))
{
    Console.WriteLine($"permission {AppPermissions.GetScope(code)} {code}");
}

foreach (var action in AuditActions.All.Order(StringComparer.Ordinal))
{
    Console.WriteLine($"audit {action}");
}
