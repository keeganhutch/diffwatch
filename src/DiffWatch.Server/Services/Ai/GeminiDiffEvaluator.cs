using System.Globalization;
using System.Text;
using System.Text.Json;
using DiffWatch.Server.Configuration;
using Google.GenAI.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using GenAiClient = Google.GenAI.Client;
using GenAiType = Google.GenAI.Types.Type;

namespace DiffWatch.Server.Services.Ai;

// thin wrapper around Google.GenAI so evaluator logic can be unit tested without live API calls
public interface IGeminiContentClient
{
    Task<string?> GenerateEvaluationJsonAsync(
        string prompt,
        byte[]? diffOverlayPng,
        CancellationToken cancellationToken = default);
}

public sealed class GoogleGenAiClient : IGeminiContentClient, IDisposable
{
    private static readonly GenerateContentConfig ResponseConfig = new()
    {
        ResponseMimeType = "application/json",
        Temperature = 0.1f,
        ResponseSchema = new Schema
        {
            Type = GenAiType.Object,
            Properties = new Dictionary<string, Schema>
            {
                ["shouldAlert"] = new Schema { Type = GenAiType.Boolean, Description = "True when the user should be alerted; false when the change is noise." },
                ["summary"] = new Schema { Type = GenAiType.String, Description = "A concise 1-2 sentence plain-English summary of what changed." }
            },
            Required = ["shouldAlert", "summary"]
        }
    };

    private readonly GenAiClient _client;
    private readonly string _model;

    public GoogleGenAiClient(IOptions<GeminiOptions> geminiOptions)
    {
        ArgumentNullException.ThrowIfNull(geminiOptions);

        var options = geminiOptions.Value;
        if (!options.IsEnabled)
        {
            throw new InvalidOperationException("GEMINI_API_KEY must be configured to use GoogleGenAiClient.");
        }

        _client = new GenAiClient(apiKey: options.ApiKey!.Trim());
        _model = options.EffectiveModel;
    }

    public async Task<string?> GenerateEvaluationJsonAsync(
        string prompt,
        byte[]? diffOverlayPng,
        CancellationToken cancellationToken = default)
    {
        var parts = new List<Part> { Part.FromText(prompt) };
        if (diffOverlayPng is not null && diffOverlayPng.Length > 0)
        {
            parts.Add(Part.FromBytes(diffOverlayPng, "image/png"));
        }

        var response = await _client.Models.GenerateContentAsync(
            _model,
            new Content { Role = "user", Parts = parts },
            ResponseConfig,
            cancellationToken);

        return response.Text;
    }

    public void Dispose() => _client.Dispose();
}

public sealed class GeminiDiffEvaluator : IDiffEvaluator
{
    public const string FailOpenSummary = "AI evaluation unavailable; alert sent (fail-open).";

    private static readonly TimeSpan DefaultEvaluationTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly DiffEvalResult FailOpenResult = new(ShouldAlert: true, Summary: FailOpenSummary);

    private readonly IGeminiContentClient _contentClient;
    private readonly ILogger<GeminiDiffEvaluator> _logger;
    private readonly TimeSpan _evaluationTimeout;

    public GeminiDiffEvaluator(
        IGeminiContentClient contentClient,
        ILogger<GeminiDiffEvaluator> logger,
        TimeSpan? evaluationTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(contentClient);
        ArgumentNullException.ThrowIfNull(logger);

        var timeout = evaluationTimeout ?? DefaultEvaluationTimeout;
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(evaluationTimeout), "Evaluation timeout must be greater than zero.");
        }

        _contentClient = contentClient;
        _logger = logger;
        _evaluationTimeout = timeout;
    }

    public async Task<DiffEvalResult> EvaluateAsync(
        DiffEvalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_evaluationTimeout);

        string? rawResponse;
        try
        {
            rawResponse = await _contentClient.GenerateEvaluationJsonAsync(
                BuildPrompt(request),
                request.DiffOverlayPng,
                timeoutCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var reason = ex is OperationCanceledException ? "timed out" : "failed";
            _logger.LogWarning(ex, "Gemini evaluation {Reason} for {WatchName}; failing open.", reason, request.WatchName);
            return FailOpenResult;
        }

        if (!TryParseResponse(rawResponse, out var parsed))
        {
            _logger.LogWarning("Gemini returned an invalid evaluation payload for {WatchName}; failing open.", request.WatchName);
            return FailOpenResult;
        }

        return parsed;
    }

    private static string BuildPrompt(DiffEvalRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"""
            You are evaluating a detected website change for a self-hosted monitoring tool.
            Decide whether the change is meaningful enough to alert the user, and write a concise 1-2 sentence summary.
            Return JSON with keys "shouldAlert" (boolean) and "summary" (non-empty string).

            Watch Name: {request.WatchName}
            URL: {request.Url}
            Pixel Diff Percent: {request.PixelDiffPercent.ToString("0.00", CultureInfo.InvariantCulture)}%
            """);

        if (!string.IsNullOrWhiteSpace(request.AiPrompt))
        {
            sb.AppendLine().AppendLine("User Alert Criteria:").AppendLine(request.AiPrompt.Trim());
        }

        if (!string.IsNullOrWhiteSpace(request.TextDiffExcerpt))
        {
            sb.AppendLine().AppendLine("Normalized Text Diff Excerpt:").AppendLine(request.TextDiffExcerpt.Trim());
        }

        if (request.DiffOverlayPng is not null && request.DiffOverlayPng.Length > 0)
        {
            sb.AppendLine().AppendLine("An image overlay of the diff is attached; highlighted pink areas mark changed pixels.");
        }

        return sb.ToString();
    }

    private static bool TryParseResponse(string? rawResponse, out DiffEvalResult result)
    {
        result = FailOpenResult;
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            return false;
        }

        try
        {
            var json = StripCodeFence(rawResponse.Trim());
            var payload = JsonSerializer.Deserialize<GeminiEvalPayload>(json, JsonOptions);
            if (payload is null || !payload.ShouldAlert.HasValue || string.IsNullOrWhiteSpace(payload.Summary))
            {
                return false;
            }

            result = new DiffEvalResult(payload.ShouldAlert.Value, payload.Summary.Trim());
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // models occasionally wrap JSON responses in ```json ... ``` fences even when asked for JSON
    private static string StripCodeFence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal))
        {
            return text;
        }

        var firstNewline = text.IndexOf('\n');
        var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
        return firstNewline >= 0 && lastFence > firstNewline
            ? text[(firstNewline + 1)..lastFence].Trim()
            : text;
    }

    private sealed record GeminiEvalPayload(bool? ShouldAlert, string? Summary);
}

public static class AiServiceCollectionExtensions
{
    public static IServiceCollection AddDiffWatchAi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<NoOpDiffEvaluator>();
        services.TryAddSingleton<IGeminiContentClient, GoogleGenAiClient>();
        services.TryAddSingleton<GeminiDiffEvaluator>();
        services.TryAddSingleton<IDiffEvaluator>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<GeminiOptions>>().Value;
            return options.IsEnabled
                ? sp.GetRequiredService<GeminiDiffEvaluator>()
                : sp.GetRequiredService<NoOpDiffEvaluator>();
        });

        return services;
    }
}
