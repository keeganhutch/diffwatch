using System.Net;
using System.Text;
using System.Text.Json;
using DiffWatch.Client.Services;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;

namespace DiffWatch.Tests.Client;

public sealed class DiffWatchApiClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WatchEndpoints_SendExpectedMethodsAndPaths()
    {
        var watchId = Guid.NewGuid();
        var calls = new List<string>();
        var detailJson = JsonSerializer.Serialize(CreateDetail(watchId));

        var handler = new StubHttpMessageHandler(req =>
        {
            calls.Add($"{req.Method} {req.RequestUri!.PathAndQuery}");
            if (req.RequestUri.AbsolutePath == "/api/watches" && req.Method == HttpMethod.Get)
            {
                return JsonResponse("[]");
            }

            if (req.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return JsonResponse(detailJson);
        });

        var client = new DiffWatchApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost") });

        await client.GetWatchesAsync(Ct);
        await client.CreateWatchAsync(new WatchWriteRequest { Name = "Test", Url = "https://example.com" }, Ct);
        await client.UpdateWatchAsync(watchId, new WatchWriteRequest { Name = "Test2", Url = "https://example.com" }, Ct);
        await client.CheckNowAsync(watchId, Ct);
        await client.PauseWatchAsync(watchId, Ct);
        await client.ResumeWatchAsync(watchId, Ct);
        await client.ResetBaselineAsync(watchId, Ct);
        await client.DeleteWatchAsync(watchId, Ct);

        Assert.Equal(
        [
            "GET /api/watches",
            "POST /api/watches",
            $"PUT /api/watches/{watchId:D}",
            $"POST /api/watches/{watchId:D}/check-now",
            $"POST /api/watches/{watchId:D}/pause",
            $"POST /api/watches/{watchId:D}/resume",
            $"POST /api/watches/{watchId:D}/reset-baseline",
            $"DELETE /api/watches/{watchId:D}"
        ], calls);
    }

    [Fact]
    public async Task PreviewSelectorAndTestEmail_ReturnParsedDtos()
    {
        var calls = new List<string>();
        var sentAt = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

        var handler = new StubHttpMessageHandler(req =>
        {
            calls.Add($"{req.Method} {req.RequestUri!.PathAndQuery}");
            return req.RequestUri.AbsolutePath switch
            {
                "/api/preview" => JsonResponse(JsonSerializer.Serialize(new PreviewResponse("/api/preview/1", 1280, 900, 1200))),
                "/api/preview/test-selector" => JsonResponse(JsonSerializer.Serialize(new TestSelectorResponse("/api/preview/2", 1, "Hello", 200, 40))),
                "/api/settings/test-email" => JsonResponse(JsonSerializer.Serialize(new TestEmailResponse("me@example.com", "Sent", sentAt))),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var client = new DiffWatchApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost") });

        var preview = await client.CapturePreviewAsync(new CreatePreviewRequest { Url = "https://example.com" }, Ct);
        var selector = await client.TestSelectorAsync(new TestSelectorRequest { Url = "https://example.com", CssSelector = "#app" }, Ct);
        var email = await client.SendTestEmailAsync(Ct);

        Assert.Equal("/api/preview/1", preview.ImageUrl);
        Assert.Equal(1, selector.MatchCount);
        Assert.Equal("me@example.com", email.RecipientEmail);
        Assert.Equal(["POST /api/preview", "POST /api/preview/test-selector", "POST /api/settings/test-email"], calls);
    }

    // verifies run history query params and single-run detail deserialization
    [Fact]
    public async Task RunEndpoints_FormatPaginationQueryAndParseDtos()
    {
        var watchId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var createdAt = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var calls = new List<string>();

        var summary = new CheckRunSummaryDto(
            Id: runId,
            WatchId: watchId,
            Status: CheckRunStatus.Changed,
            PixelDiffPercent: 1.84,
            SnapshotUrl: $"/api/artifacts/{watchId:D}/{runId:D}.png",
            DiffImageUrl: $"/api/artifacts/{watchId:D}/{runId:D}_diff.png",
            AiSummary: "Pro price changed.",
            AiShouldAlert: true,
            ErrorMessage: null,
            DurationMs: 1420,
            CreatedAt: createdAt);

        var detail = new CheckRunDetailDto(
            Id: runId,
            WatchId: watchId,
            Status: CheckRunStatus.Changed,
            PixelDiffPercent: 1.84,
            SnapshotUrl: summary.SnapshotUrl,
            DiffImageUrl: summary.DiffImageUrl,
            PreviousSnapshotUrl: $"/api/artifacts/{watchId:D}/prev.png",
            ExtractedText: "Pro $49/mo",
            TextDiffJson: "[]",
            AiSummary: summary.AiSummary,
            AiShouldAlert: true,
            ErrorMessage: null,
            DurationMs: 1420,
            CreatedAt: createdAt);

        var handler = new StubHttpMessageHandler(req =>
        {
            calls.Add($"{req.Method} {req.RequestUri!.PathAndQuery}");
            if (req.RequestUri.AbsolutePath == $"/api/watches/{watchId:D}/runs")
            {
                return JsonResponse(JsonSerializer.Serialize(new[] { summary }));
            }

            if (req.RequestUri.AbsolutePath == $"/api/runs/{runId:D}")
            {
                return JsonResponse(JsonSerializer.Serialize(detail));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new DiffWatchApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost") });

        var defaultRuns = await client.GetWatchRunsAsync(watchId, ct: Ct);
        var pagedRuns = await client.GetWatchRunsAsync(watchId, limit: 11, offset: 10, ct: Ct);
        var loadedDetail = await client.GetRunAsync(runId, Ct);

        Assert.Single(defaultRuns);
        Assert.Equal(runId, pagedRuns[0].Id);
        Assert.Equal(detail.PreviousSnapshotUrl, loadedDetail.PreviousSnapshotUrl);
        Assert.Equal(
        [
            $"GET /api/watches/{watchId:D}/runs",
            $"GET /api/watches/{watchId:D}/runs?limit=11&offset=10",
            $"GET /api/runs/{runId:D}"
        ], calls);
    }

    // parses both ValidationProblem field errors and standard ProblemDetails responses
    [Fact]
    public async Task EnsureSuccessAsync_ParsesValidationProblemAndProblemDetails()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/watches")
            {
                return JsonResponse(
                    """{"title":"One or more validation errors occurred.","errors":{"url":["URL is required."],"cropW":["CropW must be greater than 0."]}}""",
                    HttpStatusCode.BadRequest);
            }

            return JsonResponse(
                """{"title":"Element not found.","detail":"No element matched '#missing'."}""",
                HttpStatusCode.UnprocessableEntity);
        });

        var client = new DiffWatchApiClient(new HttpClient(handler) { BaseAddress = new Uri("http://localhost") });

        var validationEx = await Assert.ThrowsAsync<ApiException>(
            () => client.CreateWatchAsync(new WatchWriteRequest(), Ct));
        Assert.Equal(HttpStatusCode.BadRequest, validationEx.StatusCode);
        Assert.Equal("URL is required.", validationEx.GetFieldError("url"));
        Assert.Equal("CropW must be greater than 0.", validationEx.GetFieldError("cropW"));

        var problemEx = await Assert.ThrowsAsync<ApiException>(
            () => client.TestSelectorAsync(new TestSelectorRequest { Url = "https://example.com", CssSelector = "#missing" }, Ct));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, problemEx.StatusCode);
        Assert.Equal("No element matched '#missing'.", problemEx.Message);
    }

    private static WatchDetailDto CreateDetail(Guid id) =>
        new(
            Id: id,
            Name: "Test",
            Url: "https://example.com",
            SelectorMode: SelectorMode.Box,
            CropX: 0,
            CropY: 0,
            CropW: 100,
            CropH: 100,
            CssSelector: null,
            SettleDelayMs: 1500,
            PixelThresholdPercent: 0.1,
            Enabled: true,
            IntervalMinutes: 5,
            NextRunAt: DateTimeOffset.UtcNow,
            ManualTriggerRequestedAt: null,
            IsRunning: false,
            ConsecutiveFailures: 0,
            IsAutoPaused: false,
            BaselineRunId: null,
            BaselineSnapshotUrl: null,
            AiPrompt: null,
            RecipientEmailOverride: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow);

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    // minimal stub handler to assert outbound requests without mocking frameworks
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
