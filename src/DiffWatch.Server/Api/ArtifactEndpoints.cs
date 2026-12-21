using DiffWatch.Server.Services.Storage;

namespace DiffWatch.Server.Api;

public static class ArtifactEndpoints
{
    public static IEndpointRouteBuilder MapArtifactEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/artifacts/{*path}", GetArtifactAsync);
        return app;
    }

    private static async Task<IResult> GetArtifactAsync(
        string? path,
        ISnapshotStore snapshotStore,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Results.Problem(
                title: "Invalid artifact path.",
                detail: "Artifact path is required.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            // decode %2F/%5C before path validation so encoded traversal attempts return 400
            var decodedPath = Uri.UnescapeDataString(path);
            var stream = await snapshotStore.OpenReadAsync(decodedPath, ct);
            return stream is null
                ? Results.NotFound()
                : Results.File(stream, "image/png");
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(
                title: "Invalid artifact path.",
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }
    }
}
