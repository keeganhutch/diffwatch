using DiffWatch.Server.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DiffWatch.Tests.Configuration;

public sealed class OptionsBindingTests
{
    private static Dictionary<string, string?> CreateValidSettings() => new()
    {
        ["ConnectionStrings:Default"] = "Host=localhost;Port=5432;Database=diffwatch;Username=diffwatch;Password=secret",
        ["SMTP_HOST"] = "smtp.example.com",
        ["SMTP_PORT"] = "465",
        ["SMTP_USER"] = "mailer",
        ["SMTP_PASS"] = "smtp-secret",
        ["SMTP_FROM"] = "diffwatch@example.com",
        ["ALERT_EMAIL"] = "alerts@example.com",
        ["MAX_CONCURRENT_CHECKS"] = "4",
        ["MIN_INTERVAL_MINUTES"] = "1",
        ["RETENTION_CHANGED_RUNS"] = "25",
        ["SNAPSHOT_STORAGE_PATH"] = "/tmp/diffwatch-snapshots",
        ["CHECK_TIMEOUT_SECONDS"] = "90",
        ["PREVIEW_TTL_MINUTES"] = "30",
        ["PREVIEW_STORAGE_PATH"] = "/tmp/diffwatch-previews"
    };

    private static ServiceProvider BuildProvider(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var services = new ServiceCollection();
        services.AddDiffWatchOptions(configuration);
        return services.BuildServiceProvider();
    }

    // accessing .Value triggers DataAnnotations validation without starting a host
    private static void ValidateAllOptions(ServiceProvider provider)
    {
        _ = provider.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        _ = provider.GetRequiredService<IOptions<SmtpOptions>>().Value;
        _ = provider.GetRequiredService<IOptions<RuntimeOptions>>().Value;
    }

    [Fact]
    public void AddDiffWatchOptions_BindsValidConfigurationAccurately()
    {
        using var provider = BuildProvider(CreateValidSettings());

        var db = provider.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        var smtp = provider.GetRequiredService<IOptions<SmtpOptions>>().Value;
        var runtime = provider.GetRequiredService<IOptions<RuntimeOptions>>().Value;

        Assert.Equal("Host=localhost;Port=5432;Database=diffwatch;Username=diffwatch;Password=secret", db.Default);

        Assert.Equal("smtp.example.com", smtp.Host);
        Assert.Equal(465, smtp.Port);
        Assert.Equal("mailer", smtp.User);
        Assert.Equal("smtp-secret", smtp.Pass);
        Assert.Equal("diffwatch@example.com", smtp.From);
        Assert.Equal("alerts@example.com", smtp.AlertEmail);
        Assert.Equal("diffwatch@example.com", smtp.EffectiveFrom);

        Assert.Equal(4, runtime.MaxConcurrentChecks);
        Assert.Equal(1, runtime.MinIntervalMinutes);
        Assert.Equal(25, runtime.RetentionChangedRuns);
        Assert.Equal("/tmp/diffwatch-snapshots", runtime.SnapshotStoragePath);
        Assert.Equal(90, runtime.CheckTimeoutSeconds);
        Assert.Equal(30, runtime.PreviewTtlMinutes);
        Assert.Equal("/tmp/diffwatch-previews", runtime.PreviewStoragePath);
        Assert.Equal("/tmp/diffwatch-previews", runtime.EffectivePreviewStoragePath);
    }

    [Fact]
    public void AddDiffWatchOptions_UsesDefaultsWhenOptionalValuesOmitted()
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = "Host=postgres;Port=5432;Database=diffwatch;Username=diffwatch;Password=changeme",
            ["SMTP_HOST"] = "smtp.gmail.com",
            ["ALERT_EMAIL"] = "alerts@example.com"
        };

        using var provider = BuildProvider(settings);

        var smtp = provider.GetRequiredService<IOptions<SmtpOptions>>().Value;
        var runtime = provider.GetRequiredService<IOptions<RuntimeOptions>>().Value;

        Assert.Equal(587, smtp.Port);
        Assert.Null(smtp.User);
        Assert.Null(smtp.Pass);
        Assert.Null(smtp.From);
        Assert.Equal("alerts@example.com", smtp.EffectiveFrom);

        Assert.Equal(2, runtime.MaxConcurrentChecks);
        Assert.Equal(5, runtime.MinIntervalMinutes);
        Assert.Equal(50, runtime.RetentionChangedRuns);
        Assert.Equal("/data/snapshots", runtime.SnapshotStoragePath);
        Assert.Equal(45, runtime.CheckTimeoutSeconds);
        Assert.Equal(15, runtime.PreviewTtlMinutes);
        Assert.Null(runtime.PreviewStoragePath);
        Assert.Equal(Path.Combine("/data/snapshots", "_previews"), runtime.EffectivePreviewStoragePath);
    }

    [Theory]
    [InlineData("ConnectionStrings:Default", null)]
    [InlineData("SMTP_HOST", null)]
    [InlineData("ALERT_EMAIL", "not-an-email")]
    [InlineData("SMTP_PORT", "0")]
    [InlineData("MIN_INTERVAL_MINUTES", "0")]
    public void AddDiffWatchOptions_ThrowsWhenRequiredOrRangeValidationFails(string key, string? value)
    {
        var settings = CreateValidSettings();
        if (value is null)
        {
            settings.Remove(key);
        }
        else
        {
            settings[key] = value;
        }

        using var provider = BuildProvider(settings);

        Assert.Throws<OptionsValidationException>(() => ValidateAllOptions(provider));
    }
}
