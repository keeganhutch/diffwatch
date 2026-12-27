using DiffWatch.Server.Configuration;
using DiffWatch.Server.Services.Alerting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MimeKit;

namespace DiffWatch.Tests.Alerting;

public sealed class AlertEmailComposerTests
{
    private static readonly byte[] SampleOverlayPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52
    ];

    private static SmtpOptions CreateOptions() => new()
    {
        Host = "smtp.example.com",
        Port = 587,
        AlertEmail = "alerts@example.com"
    };

    private static byte[] ReadMimePartBytes(MimePart part)
    {
        Assert.NotNull(part.Content);
        using var stream = new MemoryStream();
        part.Content.DecodeTo(stream);
        return stream.ToArray();
    }

    // verifies inline CID attachment matches the HTML img reference byte-for-byte
    [Fact]
    public void ComposeDiffAlertEmail_EmbedsInlineCidOverlayImageAndDetails()
    {
        var composer = new AlertEmailComposer();
        var options = CreateOptions();
        var detectedAt = new DateTimeOffset(2026, 12, 27, 13, 30, 0, TimeSpan.Zero);
        var request = new DiffAlertEmailRequest(
            WatchName: "Pricing Page",
            WatchUrl: "https://example.com/pricing",
            PixelDiffPercent: 2.345,
            AiSummary: "Pro plan increased from $10 to $12.",
            TextDiffExcerpt: "- $10/mo\n+ $12/mo",
            DiffOverlayPng: SampleOverlayPng,
            RecipientEmailOverride: null,
            DetectedAt: detectedAt);

        var message = composer.ComposeDiffAlertEmail(options, request);

        Assert.Equal("alerts@example.com", message.From.Mailboxes.Single().Address);
        Assert.Equal("alerts@example.com", message.To.Mailboxes.Single().Address);
        Assert.Equal("[DiffWatch] Change detected: Pricing Page", message.Subject);
        Assert.Contains("Pricing Page", message.TextBody);
        Assert.Contains("https://example.com/pricing", message.TextBody);
        Assert.Contains("2.35%", message.TextBody);
        Assert.Contains("Pro plan increased from $10 to $12.", message.TextBody);
        Assert.Contains("- $10/mo", message.TextBody);
        Assert.Contains("2026-12-27 13:30:00 UTC", message.TextBody);

        var imagePart = message.BodyParts
            .OfType<MimePart>()
            .Single(p => p.ContentType.MimeType == "image/png");

        Assert.Equal(ContentDisposition.Inline, imagePart.ContentDisposition?.Disposition);
        Assert.False(string.IsNullOrWhiteSpace(imagePart.ContentId));
        Assert.Contains($"src=\"cid:{imagePart.ContentId}\"", message.HtmlBody);
        Assert.Contains("2.35%", message.HtmlBody);
        Assert.Contains("Pro plan increased from $10 to $12.", message.HtmlBody);
        Assert.Equal(SampleOverlayPng, ReadMimePartBytes(imagePart));
    }

    [Fact]
    public void ComposeDiffAlertEmail_OmitsOverlayAndOptionalSectionsWhenNull()
    {
        var composer = new AlertEmailComposer();
        var options = CreateOptions();
        var request = new DiffAlertEmailRequest(
            WatchName: "Docs",
            WatchUrl: "https://example.com/docs",
            PixelDiffPercent: 0.5,
            AiSummary: null,
            TextDiffExcerpt: null,
            DiffOverlayPng: null,
            RecipientEmailOverride: null,
            DetectedAt: DateTimeOffset.UtcNow);

        var message = composer.ComposeDiffAlertEmail(options, request);

        Assert.DoesNotContain("<img", message.HtmlBody);
        Assert.DoesNotContain("cid:", message.HtmlBody);
        Assert.DoesNotContain("AI Summary", message.HtmlBody);
        Assert.DoesNotContain("Text Diff Excerpt", message.HtmlBody);
        Assert.DoesNotContain(
            message.BodyParts.OfType<MimePart>(),
            p => p.ContentType.MimeType == "image/png");
    }

    // per-watch override changes only To while From stays the configured SMTP sender address
    [Fact]
    public void ComposeDiffAlertEmail_AppliesRecipientOverrideAndFallsBackOnWhitespace()
    {
        var composer = new AlertEmailComposer();
        var options = CreateOptions();
        var overrideRequest = new DiffAlertEmailRequest(
            WatchName: "Status",
            WatchUrl: "https://example.com/status",
            PixelDiffPercent: 1.0,
            AiSummary: null,
            TextDiffExcerpt: null,
            DiffOverlayPng: null,
            RecipientEmailOverride: "  oncall@example.com  ",
            DetectedAt: DateTimeOffset.UtcNow);

        var overridden = composer.ComposeDiffAlertEmail(options, overrideRequest);
        var fallback = composer.ComposeDiffAlertEmail(options, overrideRequest with { RecipientEmailOverride = "   " });

        Assert.Equal("alerts@example.com", overridden.From.Mailboxes.Single().Address);
        Assert.Equal("oncall@example.com", overridden.To.Mailboxes.Single().Address);
        Assert.Equal("alerts@example.com", fallback.To.Mailboxes.Single().Address);
    }

    [Fact]
    public void ComposeAutoPausedAlertEmail_IncludesFailureDetailsEncodesHtmlAndUsesOverride()
    {
        var composer = new AlertEmailComposer();
        var options = CreateOptions();
        var pausedAt = new DateTimeOffset(2026, 12, 27, 14, 0, 0, TimeSpan.Zero);
        var request = new AutoPausedAlertEmailRequest(
            WatchName: "Billing <Alert>",
            WatchUrl: "https://example.com/billing",
            ConsecutiveFailures: 10,
            LastError: "Timeout <script>alert(1)</script>",
            RecipientEmailOverride: "ops@example.com",
            PausedAt: pausedAt);

        var message = composer.ComposeAutoPausedAlertEmail(options, request);

        Assert.Equal("alerts@example.com", message.From.Mailboxes.Single().Address);
        Assert.Equal("ops@example.com", message.To.Mailboxes.Single().Address);
        Assert.Equal("[DiffWatch] Watch auto-paused: Billing <Alert>", message.Subject);
        Assert.Contains("10", message.TextBody);
        Assert.Contains("2026-12-27 14:00:00 UTC", message.TextBody);
        Assert.DoesNotContain("<script>", message.HtmlBody);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", message.HtmlBody);
        Assert.Contains("Billing &lt;Alert&gt;", message.HtmlBody);
    }

    [Fact]
    public void ComposeTestEmail_PopulatesRecipientHostAndTimestamp()
    {
        var composer = new AlertEmailComposer();
        var options = CreateOptions();
        var sentAt = new DateTimeOffset(2026, 12, 27, 15, 0, 0, TimeSpan.Zero);

        var message = composer.ComposeTestEmail(options, sentAt);

        Assert.Equal("alerts@example.com", message.From.Mailboxes.Single().Address);
        Assert.Equal("alerts@example.com", message.To.Mailboxes.Single().Address);
        Assert.Equal("DiffWatch SMTP Test Email", message.Subject);
        Assert.Contains("smtp.example.com:587", message.TextBody);
        Assert.Contains("2026-12-27 15:00:00 UTC", message.TextBody);
        Assert.Contains("smtp.example.com:587", message.HtmlBody);
        Assert.Contains("2026-12-27 15:00:00 UTC", message.HtmlBody);
    }

    [Fact]
    public void AddDiffWatchAlerting_RegistersComposerAndMailKitEmailSender()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Options.Create(CreateOptions()));
        services.AddDiffWatchAlerting();

        using var provider = services.BuildServiceProvider();

        var composer = provider.GetRequiredService<AlertEmailComposer>();
        var sender = provider.GetRequiredService<IEmailSender>();

        Assert.NotNull(composer);
        Assert.IsType<MailKitEmailSender>(sender);
    }
}
