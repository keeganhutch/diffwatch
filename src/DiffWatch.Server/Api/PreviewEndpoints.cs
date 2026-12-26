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
        group.MapGet("/{id:guid}", GetPreview);
        group.MapPost("/test-selector", TestSelectorAsync);

        return app;
    }

    private static async Task<IResult> CapturePreviewAsync(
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
            return Results.ValidationProblem(errors.ToDictionary(k => k.Key, k => k.Value.ToArray()));
        }

        try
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
        }
        catch (Exception ex)
        {
            var error = TryMapCaptureError(ex, "Invalid preview request.", "Preview capture timed out.", ct);
            if (error is not null)
            {
                return error;
            }

            throw;
        }
    }

    private static IResult GetPreview(
        Guid id,
        IPreviewCache previewCache)
    {
        var stream = previewCache.TryOpenRead(id);
        return stream is null
            ? Results.NotFound()
            : Results.File(stream, "image/png");
    }

    private static async Task<IResult> TestSelectorAsync(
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
            return Results.ValidationProblem(errors.ToDictionary(k => k.Key, k => k.Value.ToArray()));
        }

        try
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
        }
        catch (Exception ex)
        {
            var error = TryMapCaptureError(ex, "Invalid selector request.", "Selector preview timed out.", ct);
            if (error is not null)
            {
                return error;
            }

            throw;
        }
    }

    // maps Playwright capture exceptions consistently across preview and selector endpoints
    private static IResult? TryMapCaptureError(
        Exception ex,
        string badRequestTitle,
        string timeoutTitle,
        CancellationToken ct)
    {
        if (ex is CaptureElementNotFoundException)
        {
            return Results.Problem(
                title: "Element not found.",
                detail: ex.Message,
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        if (ex is ArgumentException)
        {
            return Results.Problem(
                title: badRequestTitle,
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (ex is TimeoutException)
        {
            return Results.Problem(
                title: timeoutTitle,
                detail: ex.Message,
                statusCode: StatusCodes.Status504GatewayTimeout);
        }

        if (ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Results.Problem(
                title: timeoutTitle,
                detail: "The capture exceeded the configured timeout.",
                statusCode: StatusCodes.Status504GatewayTimeout);
        }

        if (ex is PlaywrightException)
        {
            return Results.Problem(
                title: "Browser capture failed.",
                detail: ex.Message,
                statusCode: StatusCodes.Status502BadGateway);
        }

        return null;
    }
}
