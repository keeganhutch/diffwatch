namespace DiffWatch.Server.Services.Ai;

public sealed record DiffEvalRequest(
    string WatchName,
    string Url,
    string? AiPrompt,
    double PixelDiffPercent,
    string? TextDiffExcerpt,
    byte[]? DiffOverlayPng);

public sealed record DiffEvalResult(
    bool ShouldAlert,
    string? Summary);

public interface IDiffEvaluator
{
    Task<DiffEvalResult> EvaluateAsync(
        DiffEvalRequest request,
        CancellationToken cancellationToken = default);
}

// pass-through evaluator used when GEMINI_API_KEY is not configured
public sealed class NoOpDiffEvaluator : IDiffEvaluator
{
    private static readonly DiffEvalResult PassThroughResult = new(
        ShouldAlert: true,
        Summary: null);

    public Task<DiffEvalResult> EvaluateAsync(
        DiffEvalRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(PassThroughResult);
    }
}
