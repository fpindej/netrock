using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Extensions;
using MyProject.Infrastructure.Features.Assistant.Options;
using Npgsql;

namespace MyProject.Infrastructure.Features.Assistant.Conversion;

/// <summary>One-shot offline review and import. Never starts the API or registers provider clients.</summary>
public static class WorkspaceHistoryCommand
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Write a new restricted review file or apply the reviewed mapping against unchanged source data.</summary>
    /// <param name="config">The schema owner connection and original assistant encryption and retention settings.</param>
    /// <param name="args">The command, review or apply, and a private file path.</param>
    /// <param name="ct">Maintenance deadline.</param>
    public static async Task RunAsync(IConfiguration config, string[] args, CancellationToken ct)
    {
        if (args is not ["--workspace-history", "review" or "apply", var file] || string.IsNullOrWhiteSpace(file))
        {
            throw new InvalidOperationException("Run --workspace-history review|apply <private-file>. Supply database settings through configuration.");
        }

        var owner = config.GetConnectionString("Database")
            ?? throw new InvalidOperationException("Set ConnectionStrings:Database to the schema owner connection.");
        var key = config["Assistant:EncryptionKey"];
        if (key is null || key.Trim().Length < 32)
        {
            throw new InvalidOperationException("Provide the original Assistant:EncryptionKey for history conversion.");
        }

        var retention = config.GetSection("Assistant:History").Get<AssistantHistoryOptions>() ?? new();
        if (retention.RetentionDays is < 1 or > 365)
        {
            throw new InvalidOperationException("Assistant:History:RetentionDays must be between 1 and 365.");
        }

        var cutoff = TimeProvider.System.GetUtcNow().UtcDateTime.AddDays(-retention.RetentionDays);
        var apply = args[1] == "apply";
        var request = apply ? await ReadReviewAsync(file, cutoff, ct) : new LegacyHistoryConversionRequest(cutoff);
        var services = new ServiceCollection();
        services.Configure<AssistantOptions>(config.GetSection(AssistantOptions.SectionName));
        services.AddAssistantProtection();
        await using var provider = services.BuildServiceProvider();
        var conversion = new LegacyAssistantHistoryConversion(
            provider.GetRequiredKeyedService<ISecretEncryptionService>("AssistantHistory"));

        var connection = new NpgsqlConnectionStringBuilder(owner)
        {
            Pooling = false,
            IncludeErrorDetail = false,
            ApplicationName = "Workspace history conversion"
        };
        await using var db = new NpgsqlConnection(connection.ConnectionString);
        await db.OpenAsync(ct);
        var result = await conversion.RunAsync(db, request, ct);
        if (!apply)
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using var output = new FileStream(file, options);
            await JsonSerializer.SerializeAsync(output, new Review(cutoff, result), Json, ct);
        }

        if (result.Outcome == LegacyHistoryConversionOutcome.Refused)
        {
            throw new InvalidOperationException($"History conversion refused ({result.Refusal}). Review again before applying.");
        }

        Console.WriteLine($"History {result.Outcome}. Conversations: {result.Converted}, turns: {result.ConvertedTurns}, " +
                          $"expired: {result.Expired}, quarantined: {result.Quarantined.Count}.");
    }

    private sealed record Review(DateTime RetentionCutoff, LegacyHistoryConversionReport Report);

    internal static async Task<LegacyHistoryConversionRequest> ReadReviewAsync(string file, DateTime cutoff,
        CancellationToken ct)
    {
        await using var input = File.OpenRead(file);
        var review = await JsonSerializer.DeserializeAsync<Review>(input, Json, ct);
        if (review is not
            {
                Report:
                {
                    Outcome: LegacyHistoryConversionOutcome.Reviewed, Refusal: null,
                    Fingerprint: not null, Mappings: not null
                }
            }
            || review.RetentionCutoff.Kind != DateTimeKind.Utc || review.RetentionCutoff > cutoff
            || cutoff - review.RetentionCutoff > TimeSpan.FromHours(1))
        {
            throw new InvalidOperationException("A successful review within the past hour using the same retention setting is required.");
        }

        return new LegacyHistoryConversionRequest(review.RetentionCutoff, true, review.Report.Fingerprint, review.Report.Mappings);
    }
}
