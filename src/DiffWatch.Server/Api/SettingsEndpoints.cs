using DiffWatch.Server.Services.Alerting;
using DiffWatch.Server.Configuration;
using DiffWatch.Shared.DTOs;
using Microsoft.Extensions.Options;

namespace DiffWatch.Server.Api;

public static class SettingsEndpoints
{
    public static IEndpointRouteBuilder MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/settings/test-email", SendTestEmailAsync);
        return app;
    }

    private static async Task<IResult> SendTestEmailAsync(
        IEmailSender emailSender,
        IOptions<SmtpOptions> smtpOptions,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        try
        {
            await emailSender.SendTestEmailAsync(ct);

            var recipient = smtpOptions.Value.AlertEmail;
            return Results.Ok(new TestEmailResponse(
                RecipientEmail: recipient,
                Message: $"Test email sent to {recipient}.",
                SentAt: timeProvider.GetUtcNow()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            loggerFactory.CreateLogger(nameof(SettingsEndpoints))
                .LogWarning(ex, "Failed to send SMTP test email.");

            return Results.Problem(
                title: "Failed to send test email.",
                detail: ex.Message,
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
