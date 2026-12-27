using System.Net;
using System.Net.Http.Json;
using DiffWatch.Server.Services.Alerting;
using DiffWatch.Server.Api;
using DiffWatch.Server.Services.Capture;
using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data;
using DiffWatch.Server.Data.Entities;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using DiffWatch.Tests.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DiffWatch.Tests.Api;

[Collection(PostgresDatabaseCollection.Name)]
public sealed class MinimalApiAndSignalRTests(PostgresDatabaseFixture dbFixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly byte[] SamplePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    // truncates tables and starts a local test host wired to Postgres and fake capture/email services
    private async Task<ApiTestHost> CreateHostAsync()
    {
        await using var db = dbFixture.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE alert_deliveries, check_runs, watches RESTART IDENTITY CASCADE;",
            Ct);
        return await ApiTestHost.StartAsync(dbFixture.DbContextFactory, Ct);
    }

    private static WatchWriteRequest ValidBoxWatch() => new()
    {
        Name = "Pricing Box",
        Url = "https://example.com/pricing",
        SelectorMode = SelectorMode.Box,
        CropX = 10,
        CropY = 20,
        CropW = 300,
        CropH = 200,
        SettleDelayMs = 1500,
        PixelThresholdPercent = 0.25,
        IntervalMinutes = 10,
        Enabled = true
    };

    private static WatchWriteRequest ToWriteRequest(WatchDetailDto w) => new()
    {
        Name = w.Name,
        Url = w.Url,
        SelectorMode = w.SelectorMode,
        CropX = w.CropX,
        CropY = w.CropY,
        CropW = w.CropW,
        CropH = w.CropH,
        CssSelector = w.CssSelector,
        SettleDelayMs = w.SettleDelayMs,
        PixelThresholdPercent = w.PixelThresholdPercent,
        IntervalMinutes = w.IntervalMinutes,
        Enabled = w.Enabled,
        AiPrompt = w.AiPrompt,
        RecipientEmailOverride = w.RecipientEmailOverride
    };

    private static async Task<WatchDetailDto> CreateWatchAsync(ApiTestHost host, WatchWriteRequest? req = null)
    {
        var resp = await host.Client.PostAsJsonAsync("/api/watches", req ?? ValidBoxWatch(), Ct);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<WatchDetailDto>(Ct))!;
    }

    private static async Task<WatchDetailDto> PostActionAsync(ApiTestHost host, Guid watchId, string action)
    {
        var resp = await host.Client.PostAsync($"/api/watches/{watchId:D}/{action}", null, Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<WatchDetailDto>(Ct))!;
    }

    // inserts a baseline run and pins it on the watch so update/reset tests have a baseline to clear
    private async Task SeedBaselineAsync(Guid watchId, int consecutiveFailures = 0, bool enabled = true)
    {
        var runId = Guid.NewGuid();
        var path = $"{watchId:D}/{runId:D}.png";
        await using var db = dbFixture.CreateDbContext();
        db.CheckRuns.Add(new CheckRun
        {
            Id = runId,
            WatchId = watchId,
            Status = CheckRunStatus.Baseline,
            SnapshotPath = path,
            ExtractedText = "Original text",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(Ct);

        var watch = await db.Watches.SingleAsync(w => w.Id == watchId, Ct);
        watch.BaselineRunId = runId;
        watch.BaselineSnapshotPath = path;
        watch.BaselineText = "Original text";
        watch.ConsecutiveFailures = consecutiveFailures;
        watch.Enabled = enabled;
        watch.ManualTriggerRequestedAt = null;
        await db.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task Preview_CapturesAndServesPng_AndRejectsInvalidUrl()
    {
        await using var host = await CreateHostAsync();

        var ok = await host.Client.PostAsJsonAsync("/api/preview", new CreatePreviewRequest { Url = "https://example.com" }, Ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var preview = (await ok.Content.ReadFromJsonAsync<PreviewResponse>(Ct))!;

        var img = await host.Client.GetAsync(preview.ImageUrl, Ct);
        Assert.Equal(HttpStatusCode.OK, img.StatusCode);
        Assert.Equal("image/png", img.Content.Headers.ContentType?.MediaType);
        Assert.Equal(SamplePng, await img.Content.ReadAsByteArrayAsync(Ct));

        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync($"/api/preview/{Guid.NewGuid():D}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsJsonAsync("/api/preview", new CreatePreviewRequest { Url = "ftp://bad" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Preview_TestSelector_ReturnsMatchAndHandlesMissingElement()
    {
        await using var host = await CreateHostAsync();
        host.CaptureService.SelectorResult = new SelectorTestResult(SamplePng, "Status: Healthy", 2, 320, 180, 40);

        var ok = await host.Client.PostAsJsonAsync(
            "/api/preview/test-selector",
            new TestSelectorRequest { Url = "https://example.com", CssSelector = ".card" },
            Ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var result = (await ok.Content.ReadFromJsonAsync<TestSelectorResponse>(Ct))!;
        Assert.Equal(2, result.MatchCount);
        Assert.Equal("Status: Healthy", result.ExtractedText);
        Assert.Equal(SamplePng, await host.Client.GetByteArrayAsync(result.ImageUrl, Ct));

        host.CaptureService.SelectorException = new CaptureElementNotFoundException("#missing");
        var missing = await host.Client.PostAsJsonAsync(
            "/api/preview/test-selector",
            new TestSelectorRequest { Url = "https://example.com", CssSelector = "#missing" },
            Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);

        var blank = await host.Client.PostAsJsonAsync(
            "/api/preview/test-selector",
            new TestSelectorRequest { Url = "https://example.com", CssSelector = "  " },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
    }

    [Fact]
    public async Task Watches_CrudAndValidation_WorkEndToEnd()
    {
        await using var host = await CreateHostAsync();

        var created = await CreateWatchAsync(host);
        Assert.Null(created.BaselineRunId);
        Assert.NotNull(created.ManualTriggerRequestedAt);

        var list = (await host.Client.GetFromJsonAsync<List<WatchSummaryDto>>("/api/watches", Ct))!;
        Assert.Contains(list, w => w.Id == created.Id);

        var fetched = await host.Client.GetFromJsonAsync<WatchDetailDto>($"/api/watches/{created.Id:D}", Ct);
        Assert.Equal("Pricing Box", fetched!.Name);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync($"/api/watches/{Guid.NewGuid():D}", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.DeleteAsync($"/api/watches/{created.Id:D}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.DeleteAsync($"/api/watches/{created.Id:D}", Ct)).StatusCode);

        // basic validation checks
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsJsonAsync("/api/watches", ValidBoxWatch() with { Name = "" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsJsonAsync("/api/watches", ValidBoxWatch() with { Url = "not-a-url" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsJsonAsync("/api/watches", ValidBoxWatch() with { IntervalMinutes = 1 }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsJsonAsync("/api/watches", ValidBoxWatch() with { SelectorMode = SelectorMode.Css, CssSelector = "" }, Ct)).StatusCode);
    }

    // renaming or changing the interval keeps the baseline; changing URL or crop resets it
    [Fact]
    public async Task Watches_Update_ResetsBaselineOnlyWhenTargetChanges()
    {
        await using var host = await CreateHostAsync();
        var watch = await CreateWatchAsync(host);
        await SeedBaselineAsync(watch.Id);

        var before = (await host.Client.GetFromJsonAsync<WatchDetailDto>($"/api/watches/{watch.Id:D}", Ct))!;
        var renamed = (await (await host.Client.PutAsJsonAsync(
                $"/api/watches/{watch.Id:D}",
                ToWriteRequest(before) with { Name = "Renamed", IntervalMinutes = 15 }, Ct))
            .Content.ReadFromJsonAsync<WatchDetailDto>(Ct))!;
        Assert.Equal(before.BaselineRunId, renamed.BaselineRunId);
        Assert.Null(renamed.ManualTriggerRequestedAt);

        var urlChanged = (await (await host.Client.PutAsJsonAsync(
                $"/api/watches/{watch.Id:D}",
                ToWriteRequest(renamed) with { Url = "https://example.com/v2" }, Ct))
            .Content.ReadFromJsonAsync<WatchDetailDto>(Ct))!;
        Assert.Null(urlChanged.BaselineRunId);
        Assert.NotNull(urlChanged.ManualTriggerRequestedAt);

        await SeedBaselineAsync(watch.Id);
        var cropChanged = (await (await host.Client.PutAsJsonAsync(
                $"/api/watches/{watch.Id:D}",
                ToWriteRequest(urlChanged) with { CropW = 350 }, Ct))
            .Content.ReadFromJsonAsync<WatchDetailDto>(Ct))!;
        Assert.Null(cropChanged.BaselineRunId);
        Assert.NotNull(cropChanged.ManualTriggerRequestedAt);
    }

    [Fact]
    public async Task Watches_Actions_CheckNowPauseResumeAndResetBaseline()
    {
        await using var host = await CreateHostAsync();
        var watch = await CreateWatchAsync(host);
        await SeedBaselineAsync(watch.Id, consecutiveFailures: 10, enabled: false);

        Assert.NotNull((await PostActionAsync(host, watch.Id, "check-now")).ManualTriggerRequestedAt);

        var resumed = await PostActionAsync(host, watch.Id, "resume");
        Assert.True(resumed.Enabled);
        Assert.Equal(0, resumed.ConsecutiveFailures);

        Assert.False((await PostActionAsync(host, watch.Id, "pause")).Enabled);

        var reset = await PostActionAsync(host, watch.Id, "reset-baseline");
        Assert.Null(reset.BaselineRunId);
        Assert.NotNull(reset.ManualTriggerRequestedAt);
    }

    [Fact]
    public async Task Runs_ListForWatchAndGetDetail_ReturnExpectedHistory()
    {
        await using var host = await CreateHostAsync();
        var watch = await CreateWatchAsync(host);
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);

        var baseline = new CheckRun { Id = Guid.NewGuid(), WatchId = watch.Id, Status = CheckRunStatus.Baseline, SnapshotPath = $"{watch.Id:D}/base.png", CreatedAt = t0 };
        var changed = new CheckRun { Id = Guid.NewGuid(), WatchId = watch.Id, Status = CheckRunStatus.Changed, PixelDiffPercent = 5.5, SnapshotPath = $"{watch.Id:D}/new.png", TextDiffJson = """{"added":["v2"]}""", CreatedAt = t0.AddMinutes(5) };

        await using (var db = dbFixture.CreateDbContext())
        {
            db.CheckRuns.AddRange(baseline, changed);
            await db.SaveChangesAsync(Ct);
        }

        var runs = (await host.Client.GetFromJsonAsync<List<CheckRunSummaryDto>>($"/api/watches/{watch.Id:D}/runs", Ct))!;
        Assert.Equal([changed.Id, baseline.Id], runs.Select(r => r.Id).ToList());

        var detail = (await host.Client.GetFromJsonAsync<CheckRunDetailDto>($"/api/runs/{changed.Id:D}", Ct))!;
        Assert.Equal($"/api/artifacts/{baseline.SnapshotPath}", detail.PreviousSnapshotUrl);
        Assert.Contains("v2", detail.TextDiffJson);

        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync($"/api/watches/{Guid.NewGuid():D}/runs", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync($"/api/runs/{Guid.NewGuid():D}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Artifacts_StreamsSavedPngAndRejectsInvalidPaths()
    {
        await using var host = await CreateHostAsync();
        var watchId = Guid.NewGuid();
        string relPath;
        using (var batch = host.SnapshotStore.BeginWriteBatch())
        {
            relPath = await batch.SaveSnapshotAsync(watchId, Guid.NewGuid(), SamplePng, Ct);
            batch.Keep();
        }

        var ok = await host.Client.GetAsync($"/api/artifacts/{relPath}", Ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("image/png", ok.Content.Headers.ContentType?.MediaType);
        Assert.Equal(SamplePng, await ok.Content.ReadAsByteArrayAsync(Ct));

        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync($"/api/artifacts/{watchId:D}/missing.png", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.GetAsync("/api/artifacts/..%2Fescape.png", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.GetAsync("/api/artifacts/C:evil.png", Ct)).StatusCode);
    }

    [Fact]
    public async Task Settings_TestEmail_ReturnsOkAndHandlesSmtpFailure()
    {
        await using var host = await CreateHostAsync();

        var ok = await host.Client.PostAsync("/api/settings/test-email", null, Ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var payload = (await ok.Content.ReadFromJsonAsync<TestEmailResponse>(Ct))!;
        Assert.Equal("alerts@example.com", payload.RecipientEmail);
        Assert.Equal(1, host.EmailSender.SendCount);

        host.EmailSender.ExceptionToThrow = new InvalidOperationException("SMTP auth failed");
        Assert.Equal(HttpStatusCode.BadGateway, (await host.Client.PostAsync("/api/settings/test-email", null, Ct)).StatusCode);
    }

    // connects a real SignalR client to check API WatchUpdated and hub CheckStarted/CheckCompleted events
    [Fact]
    public async Task SignalRHub_DeliversWatchAndCheckEvents()
    {
        await using var host = await CreateHostAsync();
        var watchUpdated = new TaskCompletionSource<WatchUpdatedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkStarted = new TaskCompletionSource<CheckStartedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkCompleted = new TaskCompletionSource<CheckCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var connection = new HubConnectionBuilder()
            .WithUrl($"{host.BaseUrl}{WatchUpdateEventNames.HubPath}")
            .Build();
        connection.On<WatchUpdatedEvent>(WatchUpdateEventNames.WatchUpdated, e => watchUpdated.TrySetResult(e));
        connection.On<CheckStartedEvent>(WatchUpdateEventNames.CheckStarted, e => checkStarted.TrySetResult(e));
        connection.On<CheckCompletedEvent>(WatchUpdateEventNames.CheckCompleted, e => checkCompleted.TrySetResult(e));
        await connection.StartAsync(Ct);

        var created = await CreateWatchAsync(host);
        var updatedEvt = await watchUpdated.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(created.Id, updatedEvt.WatchId);
        Assert.Equal("created", updatedEvt.Reason);

        var hub = host.App.Services.GetRequiredService<IHubContext<WatchUpdatesHub, IWatchUpdatesClient>>();
        var now = DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid();
        await hub.Clients.All.CheckStarted(new CheckStartedEvent(created.Id, created.Name, now));
        await hub.Clients.All.CheckCompleted(new CheckCompletedEvent(
            created.Id, runId, CheckRunStatus.Changed, 2.5, null, null, "Updated.", true, 200, now));

        Assert.Equal(created.Id, (await checkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct)).WatchId);
        Assert.Equal(runId, (await checkCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct)).CheckRunId);
    }

    // minimal in-process Kestrel host wiring real endpoints, SignalR hub, and temp disk storage
    private sealed class ApiTestHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Client { get; init; }
        public required string BaseUrl { get; init; }
        public required string TempRoot { get; init; }
        public required FakePageCaptureService CaptureService { get; init; }
        public required FakeEmailSender EmailSender { get; init; }
        public required ISnapshotStore SnapshotStore { get; init; }

        public static async Task<ApiTestHost> StartAsync(IDbContextFactory<DiffWatchDbContext> dbFactory, CancellationToken ct)
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"diffwatch-api-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);

            var captureService = new FakePageCaptureService();
            var emailSender = new FakeEmailSender();

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddProblemDetails();
            builder.Services.AddSignalR();
            builder.Services.AddSingleton(dbFactory);
            builder.Services.AddScoped(sp =>
                sp.GetRequiredService<IDbContextFactory<DiffWatchDbContext>>().CreateDbContext());
            builder.Services.AddSingleton<IPageCaptureService>(captureService);
            builder.Services.AddSingleton<IEmailSender>(emailSender);
            builder.Services.AddSingleton(Options.Create(new RuntimeOptions { SnapshotStoragePath = tempRoot, MinIntervalMinutes = 5 }));
            builder.Services.AddSingleton(Options.Create(new SmtpOptions { Host = "smtp.example.com", AlertEmail = "alerts@example.com" }));
            builder.Services.AddDiffWatchStorage();

            var app = builder.Build();
            app.MapPreviewEndpoints();
            app.MapWatchEndpoints();
            app.MapRunEndpoints();
            app.MapArtifactEndpoints();
            app.MapSettingsEndpoints();
            app.MapHub<WatchUpdatesHub>(WatchUpdateEventNames.HubPath);
            await app.StartAsync(ct);

            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
            return new ApiTestHost
            {
                App = app,
                Client = new HttpClient { BaseAddress = new Uri(address) },
                BaseUrl = address,
                TempRoot = tempRoot,
                CaptureService = captureService,
                EmailSender = emailSender,
                SnapshotStore = app.Services.GetRequiredService<ISnapshotStore>()
            };
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
            if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, recursive: true);
        }
    }

    private sealed class FakePageCaptureService : IPageCaptureService
    {
        public SelectorTestResult SelectorResult { get; set; } = new(SamplePng, "Sample", 1, 200, 100, 40);
        public Exception? SelectorException { get; set; }

        public Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PreviewCaptureResult> CapturePreviewAsync(string url, int settleDelayMs = 1500, TimeSpan? timeout = null, CancellationToken ct = default) =>
            Task.FromResult(new PreviewCaptureResult(SamplePng, 1280, 720, 720, 50));
        public Task<SelectorTestResult> TestSelectorAsync(string url, string cssSelector, int settleDelayMs = 1500, TimeSpan? timeout = null, CancellationToken ct = default) =>
            SelectorException is not null ? Task.FromException<SelectorTestResult>(SelectorException) : Task.FromResult(SelectorResult);
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public int SendCount { get; private set; }
        public Exception? ExceptionToThrow { get; set; }

        public Task SendTestEmailAsync(CancellationToken ct = default)
        {
            if (ExceptionToThrow is not null) return Task.FromException(ExceptionToThrow);
            SendCount++;
            return Task.CompletedTask;
        }

        public Task SendDiffAlertAsync(DiffAlertEmailRequest request, CancellationToken ct = default)
        {
            if (ExceptionToThrow is not null) return Task.FromException(ExceptionToThrow);
            SendCount++;
            return Task.CompletedTask;
        }

        public Task SendAutoPausedAlertAsync(AutoPausedAlertEmailRequest request, CancellationToken ct = default)
        {
            if (ExceptionToThrow is not null) return Task.FromException(ExceptionToThrow);
            SendCount++;
            return Task.CompletedTask;
        }
    }
}
