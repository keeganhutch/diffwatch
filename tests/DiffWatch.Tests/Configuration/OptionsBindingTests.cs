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
        ["ALERT_EMAIL"] = "alerts@example.com",
        ["MAX_CONCURRENT_CHECKS"] = "4",
        ["MIN_INTERVAL_MINUTES"] = "1",
        ["SNAPSHOT_STORAGE_PATH"] = "/tmp/diffwatch-snapshots",
        ["GEMINI_API_KEY"] = "test-gemini-key",
        ["GEMINI_MODEL"] = "gemini-2.5-flash"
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
        _ = provider.GetRequiredService<IOptions<GeminiOptions>>().Value;
    }

    [Fact]
    public void AddDiffWatchOptions_BindsValidConfigurationAccurately()
    {
        using var provider = BuildProvider(CreateValidSettings());

        var db = provider.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        var smtp = provider.GetRequiredService<IOptions<SmtpOptions>>().Value;
        var runtime = provider.GetRequiredService<IOptions<RuntimeOptions>>().Value;
        var gemini = provider.GetRequiredService<IOptions<GeminiOptions>>().Value;

        Assert.Equal("Host=localhost;Port=5432;Database=diffwatch;Username=diffwatch;Password=secret", db.Default);

        Assert.Equal("smtp.example.com", smtp.Host);
        Assert.Equal(465, smtp.Port);
        Assert.Equal("mailer", smtp.User);
        Assert.Equal("smtp-secret", smtp.Pass);
        Assert.Equal("alerts@example.com", smtp.AlertEmail);

        Assert.Equal(4, runtime.MaxConcurrentChecks);
        Assert.Equal(1, runtime.MinIntervalMinutes);
        Assert.Equal("/tmp/diffwatch-snapshots", runtime.SnapshotStoragePath);
        Assert.Equal(Path.Combine("/tmp/diffwatch-snapshots", "_previews"), runtime.PreviewStoragePath);

        Assert.Equal("test-gemini-key", gemini.ApiKey);
        Assert.Equal("gemini-2.5-flash", gemini.Model);
        Assert.Equal("gemini-2.5-flash", gemini.EffectiveModel);
        Assert.True(gemini.IsEnabled);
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
        var gemini = provider.GetRequiredService<IOptions<GeminiOptions>>().Value;

        Assert.Equal(587, smtp.Port);
        Assert.Null(smtp.User);
        Assert.Null(smtp.Pass);

        Assert.Equal(2, runtime.MaxConcurrentChecks);
        Assert.Equal(5, runtime.MinIntervalMinutes);
        Assert.Equal("/data/snapshots", runtime.SnapshotStoragePath);
        Assert.Equal(Path.Combine("/data/snapshots", "_previews"), runtime.PreviewStoragePath);

        Assert.Null(gemini.ApiKey);
        Assert.Equal(GeminiOptions.DefaultModel, gemini.Model);
        Assert.Equal(GeminiOptions.DefaultModel, gemini.EffectiveModel);
        Assert.False(gemini.IsEnabled);
    }

    // whitespace values should behave the same as omitting optional Gemini settings
    [Fact]
    public void AddDiffWatchOptions_TreatsWhitespaceGeminiSettingsAsDisabledAndUsesDefaultModel()
    {
        var settings = CreateValidSettings();
        settings["GEMINI_API_KEY"] = "   ";
        settings["GEMINI_MODEL"] = "  ";

        using var provider = BuildProvider(settings);

        var gemini = provider.GetRequiredService<IOptions<GeminiOptions>>().Value;

        Assert.False(gemini.IsEnabled);
        Assert.Equal(GeminiOptions.DefaultModel, gemini.EffectiveModel);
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
