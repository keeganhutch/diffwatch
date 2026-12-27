using System.Globalization;
using System.Net;
using System.Text;
using DiffWatch.Server.Configuration;
using MimeKit;
using MimeKit.Utils;

namespace DiffWatch.Server.Services.Alerting;

public sealed class AlertEmailComposer
{
    public static string ResolveRecipient(string? recipientEmailOverride, SmtpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!string.IsNullOrWhiteSpace(recipientEmailOverride))
        {
            return recipientEmailOverride.Trim();
        }

        return options.AlertEmail;
    }

    public MimeMessage ComposeTestEmail(SmtpOptions options, DateTimeOffset sentAt)
    {
        ArgumentNullException.ThrowIfNull(options);

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(options.AlertEmail));
        message.To.Add(MailboxAddress.Parse(options.AlertEmail));
        message.Subject = "DiffWatch SMTP Test Email";

        var utcText = FormatUtc(sentAt);
        var bodyBuilder = new BodyBuilder
        {
            TextBody = $"""
                DiffWatch SMTP test email succeeded.

                Recipient: {options.AlertEmail}
                SMTP Host: {options.Host}:{options.Port}
                Sent At: {utcText}
                """,
            HtmlBody = $"""
                <!DOCTYPE html>
                <html lang="en">
                <body style="font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif; color: #111827; line-height: 1.5;">
                  <h2 style="margin-bottom: 8px;">DiffWatch SMTP Test Email</h2>
                  <p>Your SMTP configuration is working correctly.</p>
                  <ul style="padding-left: 20px;">
                    <li><strong>Recipient:</strong> {WebUtility.HtmlEncode(options.AlertEmail)}</li>
                    <li><strong>SMTP Host:</strong> {WebUtility.HtmlEncode(options.Host)}:{options.Port}</li>
                    <li><strong>Sent At:</strong> {WebUtility.HtmlEncode(utcText)}</li>
                  </ul>
                </body>
                </html>
                """
        };

        message.Body = bodyBuilder.ToMessageBody();
        return message;
    }

    public MimeMessage ComposeDiffAlertEmail(SmtpOptions options, DiffAlertEmailRequest request)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(request);

        var recipient = ResolveRecipient(request.RecipientEmailOverride, options);
        var safeWatchName = SanitizeHeaderText(request.WatchName);
        var utcText = FormatUtc(request.DetectedAt);
        var diffPercentText = request.PixelDiffPercent.HasValue
            ? request.PixelDiffPercent.Value.ToString("0.00", CultureInfo.InvariantCulture) + "%"
            : null;
        var hasOverlayImage = request.DiffOverlayPng is not null && request.DiffOverlayPng.Length > 0;
        var hasAiSummary = !string.IsNullOrWhiteSpace(request.AiSummary);
        var hasTextDiff = !string.IsNullOrWhiteSpace(request.TextDiffExcerpt);

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(options.AlertEmail));
        message.To.Add(MailboxAddress.Parse(recipient));
        message.Subject = $"[DiffWatch] Change detected: {safeWatchName}";

        var bodyBuilder = new BodyBuilder();
        string? overlayContentId = null;

        if (hasOverlayImage)
        {
            var imagePart = bodyBuilder.LinkedResources.Add(
                "diff-overlay.png",
                request.DiffOverlayPng!,
                new ContentType("image", "png"));
            imagePart.ContentId = MimeUtils.GenerateMessageId();
            imagePart.ContentDisposition = new ContentDisposition(ContentDisposition.Inline)
            {
                FileName = "diff-overlay.png"
            };
            overlayContentId = imagePart.ContentId;
        }

        bodyBuilder.TextBody = BuildDiffAlertTextBody(request, utcText, diffPercentText, hasOverlayImage, hasAiSummary, hasTextDiff);
        bodyBuilder.HtmlBody = BuildDiffAlertHtmlBody(request, utcText, diffPercentText, overlayContentId, hasAiSummary, hasTextDiff);

        message.Body = bodyBuilder.ToMessageBody();
        return message;
    }

    public MimeMessage ComposeAutoPausedAlertEmail(SmtpOptions options, AutoPausedAlertEmailRequest request)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(request);

        var recipient = ResolveRecipient(request.RecipientEmailOverride, options);
        var safeWatchName = SanitizeHeaderText(request.WatchName);
        var utcText = FormatUtc(request.PausedAt);
        var lastError = string.IsNullOrWhiteSpace(request.LastError)
            ? "Unknown error"
            : request.LastError;

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(options.AlertEmail));
        message.To.Add(MailboxAddress.Parse(recipient));
        message.Subject = $"[DiffWatch] Watch auto-paused: {safeWatchName}";

        var bodyBuilder = new BodyBuilder
        {
            TextBody = $"""
                DiffWatch auto-paused a watch after repeated failures.

                Watch: {request.WatchName}
                URL: {request.WatchUrl}
                Consecutive Failures: {request.ConsecutiveFailures}
                Last Error: {lastError}
                Paused At: {utcText}
                """,
            HtmlBody = $"""
                <!DOCTYPE html>
                <html lang="en">
                <body style="font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif; color: #111827; line-height: 1.5;">
                  <h2 style="margin-bottom: 8px; color: #b91c1c;">Watch Auto-Paused</h2>
                  <p>DiffWatch paused <strong>{WebUtility.HtmlEncode(request.WatchName)}</strong> after repeated failures.</p>
                  <ul style="padding-left: 20px;">
                    <li><strong>URL:</strong> {BuildHtmlUrl(request.WatchUrl)}</li>
                    <li><strong>Consecutive Failures:</strong> {request.ConsecutiveFailures}</li>
                    <li><strong>Last Error:</strong> {WebUtility.HtmlEncode(lastError)}</li>
                    <li><strong>Paused At:</strong> {WebUtility.HtmlEncode(utcText)}</li>
                  </ul>
                </body>
                </html>
                """
        };

        message.Body = bodyBuilder.ToMessageBody();
        return message;
    }

    private static string BuildDiffAlertTextBody(
        DiffAlertEmailRequest request,
        string utcText,
        string? diffPercentText,
        bool hasOverlayImage,
        bool hasAiSummary,
        bool hasTextDiff)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"DiffWatch detected a change on {request.WatchName}.");
        sb.AppendLine();
        sb.AppendLine($"URL: {request.WatchUrl}");
        sb.AppendLine($"Detected At: {utcText}");

        if (diffPercentText is not null)
        {
            sb.AppendLine($"Pixel Diff: {diffPercentText}");
        }

        if (hasAiSummary)
        {
            sb.AppendLine();
            sb.AppendLine("AI Summary:");
            sb.AppendLine(request.AiSummary);
        }

        if (hasTextDiff)
        {
            sb.AppendLine();
            sb.AppendLine("Text Diff Excerpt:");
            sb.AppendLine(request.TextDiffExcerpt);
        }

        if (hasOverlayImage)
        {
            sb.AppendLine();
            sb.AppendLine("Diff overlay image is embedded in the HTML version of this email.");
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildDiffAlertHtmlBody(
        DiffAlertEmailRequest request,
        string utcText,
        string? diffPercentText,
        string? overlayContentId,
        bool hasAiSummary,
        bool hasTextDiff)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<body style=\"font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif; color: #111827; line-height: 1.5;\">");
        sb.AppendLine($"  <h2 style=\"margin-bottom: 8px;\">Change Detected: {WebUtility.HtmlEncode(request.WatchName)}</h2>");
        sb.AppendLine("  <ul style=\"padding-left: 20px;\">");
        sb.AppendLine($"    <li><strong>URL:</strong> {BuildHtmlUrl(request.WatchUrl)}</li>");
        sb.AppendLine($"    <li><strong>Detected At:</strong> {WebUtility.HtmlEncode(utcText)}</li>");

        if (diffPercentText is not null)
        {
            sb.AppendLine($"    <li><strong>Pixel Diff:</strong> {WebUtility.HtmlEncode(diffPercentText)}</li>");
        }

        sb.AppendLine("  </ul>");

        if (hasAiSummary)
        {
            sb.AppendLine("  <div style=\"margin: 16px 0; padding: 12px; background: #f3f4f6; border-left: 4px solid #2563eb;\">");
            sb.AppendLine("    <strong>AI Summary</strong>");
            sb.AppendLine($"    <p style=\"margin: 4px 0 0 0;\">{WebUtility.HtmlEncode(request.AiSummary)}</p>");
            sb.AppendLine("  </div>");
        }

        if (overlayContentId is not null)
        {
            sb.AppendLine("  <h3 style=\"margin: 16px 0 8px 0;\">Diff Overlay</h3>");
            sb.AppendLine($"  <img src=\"cid:{WebUtility.HtmlEncode(overlayContentId)}\" alt=\"Diff overlay\" style=\"max-width: 100%; height: auto; border: 1px solid #d1d5db; border-radius: 4px;\" />");
        }

        if (hasTextDiff)
        {
            sb.AppendLine("  <h3 style=\"margin: 16px 0 8px 0;\">Text Diff Excerpt</h3>");
            sb.AppendLine($"  <pre style=\"padding: 12px; background: #111827; color: #f9fafb; border-radius: 4px; overflow-x: auto; font-size: 13px;\">{WebUtility.HtmlEncode(request.TextDiffExcerpt)}</pre>");
        }

        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private static string FormatUtc(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    // strip line breaks so user-supplied watch names cannot inject SMTP headers
    private static string SanitizeHeaderText(string value) =>
        value.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();

    private static string BuildHtmlUrl(string url)
    {
        var encoded = WebUtility.HtmlEncode(url);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return $"<a href=\"{encoded}\">{encoded}</a>";
        }

        return encoded;
    }
}
