using DiffWatch.Server.Configuration;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace DiffWatch.Server.Services.Alerting;

public interface IEmailSender
{
    Task SendTestEmailAsync(CancellationToken cancellationToken = default);
}

public sealed class MailKitEmailSender(
    IOptions<SmtpOptions> smtpOptions,
    TimeProvider timeProvider,
    ILogger<MailKitEmailSender> logger) : IEmailSender
{
    public async Task SendTestEmailAsync(CancellationToken cancellationToken = default)
    {
        var options = smtpOptions.Value;
        var message = CreateTestEmailMessage(options, timeProvider.GetUtcNow());

        using var client = new SmtpClient();
        var secureOption = options.Port == 465
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.Auto;

        logger.LogInformation(
            "Sending SMTP test email to {Recipient} via {Host}:{Port}.",
            options.AlertEmail,
            options.Host,
            options.Port);

        await client.ConnectAsync(options.Host, options.Port, secureOption, cancellationToken);

        if (!string.IsNullOrWhiteSpace(options.User))
        {
            await client.AuthenticateAsync(options.User, options.Pass ?? string.Empty, cancellationToken);
        }

        await client.SendAsync(new SmtpSendRequest(message), cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    internal static MimeMessage CreateTestEmailMessage(SmtpOptions options, DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(options);

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(options.EffectiveFrom));
        message.To.Add(MailboxAddress.Parse(options.AlertEmail));
        message.Subject = "DiffWatch SMTP Test Email";

        var utcText = timestamp.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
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
                    <li><strong>Recipient:</strong> {System.Net.WebUtility.HtmlEncode(options.AlertEmail)}</li>
                    <li><strong>SMTP Host:</strong> {System.Net.WebUtility.HtmlEncode(options.Host)}:{options.Port}</li>
                    <li><strong>Sent At:</strong> {System.Net.WebUtility.HtmlEncode(utcText)}</li>
                  </ul>
                </body>
                </html>
                """
        };

        message.Body = bodyBuilder.ToMessageBody();
        return message;
    }
}

public static class AlertingServiceCollectionExtensions
{
    public static IServiceCollection AddDiffWatchAlerting(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IEmailSender, MailKitEmailSender>();
        return services;
    }
}
