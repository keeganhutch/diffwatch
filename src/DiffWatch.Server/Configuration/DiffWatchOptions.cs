using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DiffWatch.Server.Configuration;

// binds and validates our startup options (fails fast)

public sealed class DatabaseOptions
{
    public const string SectionName = "ConnectionStrings";

    [Required(ErrorMessage = "ConnectionStrings__Default is required.")]
    public string Default { get; set; } = string.Empty;
}

public sealed class SmtpOptions
{
    [ConfigurationKeyName("SMTP_HOST")]
    [Required(ErrorMessage = "SMTP_HOST is required.")]
    public string Host { get; set; } = string.Empty;

    [ConfigurationKeyName("SMTP_PORT")]
    [Range(1, 65535, ErrorMessage = "SMTP_PORT must be between 1 and 65535.")]
    public int Port { get; set; } = 587;

    [ConfigurationKeyName("SMTP_USER")]
    public string? User { get; set; }

    [ConfigurationKeyName("SMTP_PASS")]
    public string? Pass { get; set; }

    [ConfigurationKeyName("ALERT_EMAIL")]
    [Required(ErrorMessage = "ALERT_EMAIL is required.")]
    [EmailAddress(ErrorMessage = "ALERT_EMAIL must be a valid email address.")]
    public string AlertEmail { get; set; } = string.Empty;
}

public sealed class RuntimeOptions
{
    public const int RetentionChangedRuns = 50;
    public const int CheckTimeoutSeconds = 45;
    public const int PreviewTtlMinutes = 15;

    [ConfigurationKeyName("MAX_CONCURRENT_CHECKS")]
    [Range(1, 32, ErrorMessage = "MAX_CONCURRENT_CHECKS must be between 1 and 32.")]
    public int MaxConcurrentChecks { get; set; } = 2;

    [ConfigurationKeyName("MIN_INTERVAL_MINUTES")]
    [Range(1, 10080, ErrorMessage = "MIN_INTERVAL_MINUTES must be between 1 and 10080.")]
    public int MinIntervalMinutes { get; set; } = 5;

    [ConfigurationKeyName("SNAPSHOT_STORAGE_PATH")]
    [Required(ErrorMessage = "SNAPSHOT_STORAGE_PATH is required.")]
    public string SnapshotStoragePath { get; set; } = "/data/snapshots";

    public string PreviewStoragePath => Path.Combine(SnapshotStoragePath, "_previews");
}

public sealed class GeminiOptions
{
    public const string DefaultModel = "gemini-3.5-flash-lite";

    [ConfigurationKeyName("GEMINI_API_KEY")]
    public string? ApiKey { get; set; }

    [ConfigurationKeyName("GEMINI_MODEL")]
    public string Model { get; set; } = DefaultModel;

    public bool IsEnabled => !string.IsNullOrWhiteSpace(ApiKey);

    public string EffectiveModel =>
        string.IsNullOrWhiteSpace(Model) ? DefaultModel : Model.Trim();
}

public static class OptionsServiceCollectionExtensions
{
    public static IServiceCollection AddDiffWatchOptions(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection(DatabaseOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<SmtpOptions>()
            .Bind(configuration)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<RuntimeOptions>()
            .Bind(configuration)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<GeminiOptions>()
            .Bind(configuration)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        return services;
    }
}
