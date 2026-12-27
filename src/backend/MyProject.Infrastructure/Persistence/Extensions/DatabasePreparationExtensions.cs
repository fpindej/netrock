using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MyProject.Infrastructure.Features.Jobs.Options;
using MyProject.Infrastructure.Persistence.Preparation;

namespace MyProject.Infrastructure.Persistence.Extensions;

/// <summary>One-shot database preparation, separate from the web application and workers.</summary>
public static class DatabasePreparationExtensions
{
    /// <summary>Apply migrations and storage policies using the deployment's owner connection.</summary>
    /// <param name="builder">Configuration for the preparation process.</param>
    /// <param name="cancellationToken">Preparation deadline.</param>
    public static async Task PrepareDatabaseAsync(this WebApplicationBuilder builder, CancellationToken cancellationToken)
    {
        var config = builder.Configuration;
        var owner = config.GetConnectionString("Database")
            ?? throw new InvalidOperationException("Set ConnectionStrings:Database to the schema owner connection.");
        var role = config["DatabasePreparation:RuntimeRole"]
            ?? throw new InvalidOperationException("Set DatabasePreparation:RuntimeRole to the runtime login name.");
        var developmentPassword = config["DatabasePreparation:DevelopmentPassword"];
        if (developmentPassword is not null && !builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException("Only local development can bootstrap a runtime login.");
        }

        var jobs = config.GetSection(JobSchedulingOptions.SectionName).Get<JobSchedulingOptions>() ?? new();
        using var factory = LoggerFactory.Create(logging => logging.AddSimpleConsole());
        var service = new DatabasePreparationService(factory.CreateLogger<DatabasePreparationService>());
        var multiple = config.GetValue<bool>("DatabasePreparation:InitializeMultipleWorkspaces");
        await service.PrepareAsync(new DatabasePreparationRequest(owner, role, jobs.Enabled, multiple),
            cancellationToken, developmentPassword);
    }
}
