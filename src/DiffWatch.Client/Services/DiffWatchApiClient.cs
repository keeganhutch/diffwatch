using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DiffWatch.Shared.DTOs;

namespace DiffWatch.Client.Services;

public sealed class DiffWatchApiClient(HttpClient httpClient)
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<List<WatchSummaryDto>> GetWatchesAsync(CancellationToken ct = default) =>
        await SendAsync<List<WatchSummaryDto>>(HttpMethod.Get, "/api/watches", ct: ct) ?? [];

    public Task<WatchDetailDto> GetWatchAsync(Guid id, CancellationToken ct = default) =>
        SendRequiredAsync<WatchDetailDto>(HttpMethod.Get, $"/api/watches/{id:D}", ct: ct);

    public Task<WatchDetailDto> CreateWatchAsync(CreateWatchRequest request, CancellationToken ct = default) =>
        SendRequiredAsync<WatchDetailDto>(HttpMethod.Post, "/api/watches", request, ct);

    public Task<WatchDetailDto> UpdateWatchAsync(Guid id, UpdateWatchRequest request, CancellationToken ct = default) =>
        SendRequiredAsync<WatchDetailDto>(HttpMethod.Put, $"/api/watches/{id:D}", request, ct);

    public Task DeleteWatchAsync(Guid id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"/api/watches/{id:D}", ct);

    public Task<WatchDetailDto> CheckNowAsync(Guid id, CancellationToken ct = default) =>
        SendRequiredAsync<WatchDetailDto>(HttpMethod.Post, $"/api/watches/{id:D}/check-now", ct: ct);

    public Task<WatchDetailDto> PauseWatchAsync(Guid id, CancellationToken ct = default) =>
        SendRequiredAsync<WatchDetailDto>(HttpMethod.Post, $"/api/watches/{id:D}/pause", ct: ct);

    public Task<WatchDetailDto> ResumeWatchAsync(Guid id, CancellationToken ct = default) =>
        SendRequiredAsync<WatchDetailDto>(HttpMethod.Post, $"/api/watches/{id:D}/resume", ct: ct);

    public Task<WatchDetailDto> ResetBaselineAsync(Guid id, CancellationToken ct = default) =>
        SendRequiredAsync<WatchDetailDto>(HttpMethod.Post, $"/api/watches/{id:D}/reset-baseline", ct: ct);

    public Task<PreviewResponse> CapturePreviewAsync(CreatePreviewRequest request, CancellationToken ct = default) =>
        SendRequiredAsync<PreviewResponse>(HttpMethod.Post, "/api/preview", request, ct);

    public Task<TestSelectorResponse> TestSelectorAsync(TestSelectorRequest request, CancellationToken ct = default) =>
        SendRequiredAsync<TestSelectorResponse>(HttpMethod.Post, "/api/preview/test-selector", request, ct);

    public Task<TestEmailResponse> SendTestEmailAsync(CancellationToken ct = default) =>
        SendRequiredAsync<TestEmailResponse>(HttpMethod.Post, "/api/settings/test-email", ct: ct);

    public async Task<List<CheckRunSummaryDto>> GetWatchRunsAsync(
        Guid watchId,
        int? limit = null,
        int? offset = null,
        CancellationToken ct = default)
    {
        var query = new List<string>(2);
        if (limit.HasValue)
        {
            query.Add($"limit={limit.Value}");
        }

        if (offset.HasValue)
        {
            query.Add($"offset={offset.Value}");
        }

        var url = query.Count > 0
            ? $"/api/watches/{watchId:D}/runs?{string.Join("&", query)}"
            : $"/api/watches/{watchId:D}/runs";

        return await SendAsync<List<CheckRunSummaryDto>>(HttpMethod.Get, url, ct: ct) ?? [];
    }

    public Task<CheckRunDetailDto> GetRunAsync(Guid runId, CancellationToken ct = default) =>
        SendRequiredAsync<CheckRunDetailDto>(HttpMethod.Get, $"/api/runs/{runId:D}", ct: ct);

    private async Task<T> SendRequiredAsync<T>(
        HttpMethod method,
        string url,
        object? payload = null,
        CancellationToken ct = default) =>
        (await SendAsync<T>(method, url, payload, ct))!;

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string url,
        object? payload = null,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, url);
        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload);
        }

        using var response = await httpClient.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<T>(ct);
    }

    private async Task SendAsync(HttpMethod method, string url, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, url);
        using var response = await httpClient.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
    }

    // parses RFC 9457 ProblemDetails and ValidationProblem responses into ApiException
    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var fallbackMessage = string.IsNullOrWhiteSpace(response.ReasonPhrase)
            ? $"Request failed with HTTP {(int)response.StatusCode}."
            : response.ReasonPhrase;

        var body = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new ApiException(response.StatusCode, fallbackMessage);
        }

        try
        {
            var problem = JsonSerializer.Deserialize<ProblemPayload>(body, WebJsonOptions);
            var message = !string.IsNullOrWhiteSpace(problem?.Detail)
                ? problem.Detail
                : !string.IsNullOrWhiteSpace(problem?.Title)
                    ? problem.Title
                    : fallbackMessage;

            throw new ApiException(response.StatusCode, message, problem?.Errors);
        }
        catch (JsonException)
        {
            throw new ApiException(response.StatusCode, fallbackMessage);
        }
    }

    private sealed record ProblemPayload(
        string? Title,
        string? Detail,
        Dictionary<string, string[]>? Errors);
}

public sealed class ApiException(
    HttpStatusCode statusCode,
    string message,
    IReadOnlyDictionary<string, string[]>? fieldErrors = null) : Exception(message)
{
    private static readonly IReadOnlyDictionary<string, string[]> EmptyErrors =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

    public HttpStatusCode StatusCode { get; } = statusCode;

    public IReadOnlyDictionary<string, string[]> FieldErrors { get; } =
        fieldErrors is null
            ? EmptyErrors
            : new Dictionary<string, string[]>(fieldErrors, StringComparer.OrdinalIgnoreCase);

    public string? GetFieldError(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return null;
        }

        return FieldErrors.TryGetValue(fieldName, out var messages) && messages.Length > 0
            ? string.Join(" ", messages)
            : null;
    }
}
