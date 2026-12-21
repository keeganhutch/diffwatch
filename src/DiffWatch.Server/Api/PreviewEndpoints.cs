using DiffWatch.Server.Services.Capture;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Shared.DTOs;
using Microsoft.Playwright;

namespace DiffWatch.Server.Api;

public static class PreviewEndpoints
{
    public static IEndpointRouteBuilder MapPreviewEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/preview");

        group.MapPost("/", CapturePreviewAsync);
        group.MapGet("/{id:guid}", GetPreviewAsync);
        group.MapPost("/test-selector", TestSelectorAsync);

        return app;
    }

    private static Task<IResult> CapturePreviewAsync(
        CreatePreviewRequest request,
        IPageCaptureService captureService,
        IPreviewCache previewCache,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        EndpointMappings.ValidateHttpUrl(request.Url, errors);
        EndpointMappings.ValidateSettleDelay(request.SettleDelayMs, errors);

        if (errors.Count > 0)
        {
            return Task.FromResult(Results.ValidationProblem(errors.ToDictionary(k => k.Key, k => k.Value.ToArray())));
        }

        return ExecuteCaptureAsync(async () =>
        {
            var result = await captureService.CapturePreviewAsync(
                request.Url.Trim(),
                request.SettleDelayMs,
                cancellationToken: ct);

            var previewId = await previewCache.StoreAsync(result.ScreenshotPng, cancellationToken: ct);
            return Results.Ok(new PreviewResponse(
                EndpointMappings.ToPreviewUrl(previewId),
                result.ViewportWidth,
                result.CapturedHeight,
                result.FullPageHeight));
        }, "Invalid preview request.", "Preview capture timed out.", ct);
    }

    private static async Task<IResult> GetPreviewAsync(
        Guid id,
        IPreviewCache previewCache,
        CancellationToken ct)
    {
        var stream = await previewCache.TryOpenReadAsync(id, ct);
        return stream is null
            ? Results.NotFound()
            : Results.File(stream, "image/png");
    }

    private static Task<IResult> TestSelectorAsync(
        TestSelectorRequest request,
        IPageCaptureService captureService,
        IPreviewCache previewCache,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        EndpointMappings.ValidateHttpUrl(request.Url, errors);
        EndpointMappings.ValidateCssSelector(request.CssSelector, errors);
        EndpointMappings.ValidateSettleDelay(request.SettleDelayMs, errors);

        if (errors.Count > 0)
        {
            return Task.FromResult(Results.ValidationProblem(errors.ToDictionary(k => k.Key, k => k.Value.ToArray())));
        }

        return ExecuteCaptureAsync(async () =>
        {
            var result = await captureService.TestSelectorAsync(
                request.Url.Trim(),
                request.CssSelector.Trim(),
                request.SettleDelayMs,
                cancellationToken: ct);

            var previewId = await previewCache.StoreAsync(result.ScreenshotPng, cancellationToken: ct);
            return Results.Ok(new TestSelectorResponse(
                EndpointMappings.ToPreviewUrl(previewId),
                result.MatchCount,
                result.ExtractedText,
                result.ImageWidth,
                result.ImageHeight));
        }, "Invalid selector request.", "Selector preview timed out.", ct);
    }

    // maps Playwright capture exceptions consistently across preview and selector endpoints
    private static async Task<IResult> ExecuteCaptureAsync(
        Func<Task<IResult>> action,
        string badRequestTitle,
        string timeoutTitle,
        CancellationToken ct)
    {
        try
        {
            return await action();
        }
        catch (CaptureElementNotFoundException ex)
        {
            return Results.Problem(
                title: "Element not found.",
                detail: ex.Message,
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(
                title: badRequestTitle,
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }
        catch (TimeoutException ex)
        {
            return Results.Problem(
                title: timeoutTitle,
                detail: ex.Message,
                statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.Problem(
                title: timeoutTitle,
                detail: "The capture exceeded the configured timeout.",
                statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (PlaywrightException ex)
        {
            return Results.Problem(
                title: "Browser capture failed.",
                detail: ex.Message,
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
