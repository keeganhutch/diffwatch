using System.Net;
using DiffWatch.Server.Configuration;
using DiffWatch.Server.Services.Ai;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DiffWatch.Tests.Ai;

public sealed class DiffEvaluatorTests
{
    private static readonly byte[] SampleOverlayPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A
    ];

    private static DiffEvalRequest CreateRequest(byte[]? overlayPng = null) => new(
        WatchName: "Pricing Page",
        Url: "https://example.com/pricing",
        AiPrompt: "Ignore footer copyright updates; alert on price changes.",
        PixelDiffPercent: 1.75,
        TextDiffExcerpt: "- $10/mo\n+ $12/mo",
        DiffOverlayPng: overlayPng);

    // verifies both alert=true and alert=false parse strictly and forward request details
    [Theory]
    [InlineData(true, """{"shouldAlert":true,"summary":"Monthly price increased from $10 to $12."}""", "Monthly price increased from $10 to $12.")]
    [InlineData(false, """{"shouldAlert":false,"summary":"Only the footer year changed."}""", "Only the footer year changed.")]
    public async Task EvaluateAsync_ParsesValidAlertAndSuppressResponses(
        bool expectedShouldAlert,
        string jsonResponse,
        string expectedSummary)
    {
        var fakeClient = new FakeGeminiContentClient { Response = jsonResponse };
        var evaluator = new GeminiDiffEvaluator(fakeClient, NullLogger<GeminiDiffEvaluator>.Instance);

        var result = await evaluator.EvaluateAsync(CreateRequest(SampleOverlayPng), TestContext.Current.CancellationToken);

        Assert.Equal(expectedShouldAlert, result.ShouldAlert);
        Assert.Equal(expectedSummary, result.Summary);
        Assert.NotNull(fakeClient.LastPrompt);
        Assert.Contains("Pricing Page", fakeClient.LastPrompt);
        Assert.Contains("https://example.com/pricing", fakeClient.LastPrompt);
        Assert.Contains("1.75%", fakeClient.LastPrompt);
        Assert.Contains("Ignore footer copyright updates", fakeClient.LastPrompt);
        Assert.Contains("- $10/mo", fakeClient.LastPrompt);
        Assert.Equal(SampleOverlayPng, fakeClient.LastOverlayPng);
    }

    [Fact]
    public async Task EvaluateAsync_UnwrapsMarkdownFencedJsonResponse()
    {
        var fakeClient = new FakeGeminiContentClient
        {
            Response = """
                ```json
                {"shouldAlert": false, "summary": "Minor spacing adjustment."}
                ```
                """
        };
        var evaluator = new GeminiDiffEvaluator(fakeClient, NullLogger<GeminiDiffEvaluator>.Instance);

        var result = await evaluator.EvaluateAsync(CreateRequest(), TestContext.Current.CancellationToken);

        Assert.False(result.ShouldAlert);
        Assert.Equal("Minor spacing adjustment.", result.Summary);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("""{"summary":"Missing shouldAlert."}""")]
    [InlineData("""{"shouldAlert":"true","summary":"Wrong type for shouldAlert."}""")]
    [InlineData("""{"shouldAlert":false}""")]
    [InlineData("""{"shouldAlert":false,"summary":"   "}""")]
    public async Task EvaluateAsync_FailsOpenOnMalformedOrIncompleteJson(string rawResponse)
    {
        var fakeClient = new FakeGeminiContentClient { Response = rawResponse };
        var evaluator = new GeminiDiffEvaluator(fakeClient, NullLogger<GeminiDiffEvaluator>.Instance);

        var result = await evaluator.EvaluateAsync(CreateRequest(), TestContext.Current.CancellationToken);

        Assert.True(result.ShouldAlert);
        Assert.Equal(GeminiDiffEvaluator.FailOpenSummary, result.Summary);
    }

    [Fact]
    public async Task EvaluateAsync_FailsOpenOnApiAndRateLimitExceptions()
    {
        var rateLimitClient = new FakeGeminiContentClient
        {
            ExceptionToThrow = new HttpRequestException("Rate limited", inner: null, statusCode: HttpStatusCode.TooManyRequests)
        };
        var errorClient = new FakeGeminiContentClient
        {
            ExceptionToThrow = new InvalidOperationException("Upstream failure")
        };

        var rateLimitResult = await new GeminiDiffEvaluator(rateLimitClient, NullLogger<GeminiDiffEvaluator>.Instance)
            .EvaluateAsync(CreateRequest(), TestContext.Current.CancellationToken);
        var errorResult = await new GeminiDiffEvaluator(errorClient, NullLogger<GeminiDiffEvaluator>.Instance)
            .EvaluateAsync(CreateRequest(), TestContext.Current.CancellationToken);

        Assert.True(rateLimitResult.ShouldAlert);
        Assert.Equal(GeminiDiffEvaluator.FailOpenSummary, rateLimitResult.Summary);
        Assert.True(errorResult.ShouldAlert);
        Assert.Equal(GeminiDiffEvaluator.FailOpenSummary, errorResult.Summary);
    }

    // internal timeout fails open, while explicit caller cancellation must still propagate
    [Fact]
    public async Task EvaluateAsync_FailsOpenOnTimeout_ButRethrowsCallerCancellation()
    {
        var slowClient = new FakeGeminiContentClient { Delay = TimeSpan.FromSeconds(5) };
        var timeoutEvaluator = new GeminiDiffEvaluator(
            slowClient,
            NullLogger<GeminiDiffEvaluator>.Instance,
            evaluationTimeout: TimeSpan.FromMilliseconds(50));

        var timeoutResult = await timeoutEvaluator.EvaluateAsync(CreateRequest(), TestContext.Current.CancellationToken);
        Assert.True(timeoutResult.ShouldAlert);
        Assert.Equal(GeminiDiffEvaluator.FailOpenSummary, timeoutResult.Summary);

        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        var normalEvaluator = new GeminiDiffEvaluator(slowClient, NullLogger<GeminiDiffEvaluator>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => normalEvaluator.EvaluateAsync(CreateRequest(), callerCts.Token));
    }

    [Fact]
    public async Task NoOpDiffEvaluator_AlwaysAlertsWithNullSummary()
    {
        var evaluator = new NoOpDiffEvaluator();

        var result = await evaluator.EvaluateAsync(CreateRequest(), TestContext.Current.CancellationToken);

        Assert.True(result.ShouldAlert);
        Assert.Null(result.Summary);
    }

    [Theory]
    [InlineData(null, typeof(NoOpDiffEvaluator))]
    [InlineData("   ", typeof(NoOpDiffEvaluator))]
    [InlineData("test-gemini-key", typeof(GeminiDiffEvaluator))]
    public void AddDiffWatchAi_SelectsEvaluatorBasedOnGeminiApiKey(string? apiKey, Type expectedType)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Options.Create(new GeminiOptions { ApiKey = apiKey }));
        services.AddDiffWatchAi();

        using var provider = services.BuildServiceProvider();
        var evaluator = provider.GetRequiredService<IDiffEvaluator>();

        Assert.IsType(expectedType, evaluator);
    }

    private sealed class FakeGeminiContentClient : IGeminiContentClient
    {
        public string? Response { get; set; }
        public Exception? ExceptionToThrow { get; set; }
        public TimeSpan? Delay { get; set; }
        public string? LastPrompt { get; private set; }
        public byte[]? LastOverlayPng { get; private set; }

        public async Task<string?> GenerateEvaluationJsonAsync(
            string prompt,
            byte[]? diffOverlayPng,
            CancellationToken cancellationToken = default)
        {
            LastPrompt = prompt;
            LastOverlayPng = diffOverlayPng;

            if (Delay.HasValue)
            {
                await Task.Delay(Delay.Value, cancellationToken);
            }

            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            return Response;
        }
    }
}
