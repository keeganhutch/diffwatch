using DiffWatch.Server.Configuration;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace DiffWatch.Server.Services.Alerting;

public sealed class MailKitEmailSender(
    AlertEmailComposer composer,
    IOptions<SmtpOptions> smtpOptions,
    TimeProvider timeProvider,
    ILogger<MailKitEmailSender> logger) : IEmailSender
{
    public async Task SendTestEmailAsync(CancellationToken cancellationToken = default)
    {
        var options = smtpOptions.Value;
        var message = composer.ComposeTestEmail(options, timeProvider.GetUtcNow());

        logger.LogInformation(
            "Sending SMTP test email to {Recipient} via {Host}:{Port}.",
            options.AlertEmail,
            options.Host,
            options.Port);

        await SendMessageAsync(message, options, cancellationToken);
    }

    public async Task SendDiffAlertAsync(
        DiffAlertEmailRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var options = smtpOptions.Value;
        var recipient = AlertEmailComposer.ResolveRecipient(request.RecipientEmailOverride, options);
        var message = composer.ComposeDiffAlertEmail(options, request);

        logger.LogInformation(
            "Sending diff alert email for {WatchName} to {Recipient} via {Host}:{Port}.",
            request.WatchName,
            recipient,
            options.Host,
            options.Port);

        await SendMessageAsync(message, options, cancellationToken);
    }

    public async Task SendAutoPausedAlertAsync(
        AutoPausedAlertEmailRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var options = smtpOptions.Value;
        var recipient = AlertEmailComposer.ResolveRecipient(request.RecipientEmailOverride, options);
        var message = composer.ComposeAutoPausedAlertEmail(options, request);

        logger.LogInformation(
            "Sending auto-paused alert email for {WatchName} to {Recipient} via {Host}:{Port}.",
            request.WatchName,
            recipient,
            options.Host,
            options.Port);

        await SendMessageAsync(message, options, cancellationToken);
    }

    private static async Task SendMessageAsync(
        MimeMessage message,
        SmtpOptions options,
        CancellationToken cancellationToken)
    {
        using var client = new SmtpClient();
        var secureOption = options.Port == 465
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.Auto;

        await client.ConnectAsync(options.Host, options.Port, secureOption, cancellationToken);

        if (!string.IsNullOrWhiteSpace(options.User))
        {
            await client.AuthenticateAsync(options.User, options.Pass ?? string.Empty, cancellationToken);
        }

        await client.SendAsync(new SmtpSendRequest(message), cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }
}

public static class AlertingServiceCollectionExtensions
{
    public static IServiceCollection AddDiffWatchAlerting(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<AlertEmailComposer>();
        services.TryAddSingleton<IEmailSender, MailKitEmailSender>();
        return services;
    }
}
