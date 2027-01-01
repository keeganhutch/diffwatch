using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DiffWatch.Server.Services.Ai;
using DiffWatch.Server.Services.Capture;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace DiffWatch.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class FullPipelineE2ETests(E2ETestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // walks a real bounding-box watch through health, preview, Baseline -> Unchanged -> Changed (+ email) -> ChangedFiltered
    [Fact]
    public async Task BoundingBoxWatch_FullLifecycle_BaselineUnchangedChangedFilteredAndAlertEmail()
    {
        await fixture.ResetStateAsync(Ct);

        // 1. health check confirms live DB connectivity
        var healthResp = await fixture.ApiClient.GetAsync("/api/health", Ct);
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
        using (var healthJson = JsonDocument.Parse(await healthResp.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal("ok", healthJson.RootElement.GetProperty("status").GetString());
            Assert.Equal("connected", healthJson.RootElement.GetProperty("database").GetString());
        }

        await using var signalR = await fixture.ConnectSignalRAsync(Ct);

        // 2. preview endpoint captures real 1280px PNG via Playwright and serves it from preview cache
        var previewResp = await fixture.ApiClient.PostAsJsonAsync(
            "/api/preview",
            new CreatePreviewRequest { Url = fixture.PricingUrl, SettleDelayMs = 0 },
            Ct);
        Assert.Equal(HttpStatusCode.OK, previewResp.StatusCode);
        var preview = (await previewResp.Content.ReadFromJsonAsync<PreviewResponse>(Ct))!;
        Assert.Equal(PlaywrightPageCaptureService.ViewportWidth, preview.ViewportWidth);
        Assert.Equal(PlaywrightPageCaptureService.ViewportWidth, PngHeaderReader.ReadDimensions(await AssertPngResponseAsync(preview.ImageUrl)).Width);

        // 3. create watch -> CheckSchedulerWorker automatically claims and runs silent Baseline
        var watch = await fixture.CreateBoxWatchAsync("Pricing Box", Ct, recipientEmailOverride: "pricing-ops@example.com");

        await signalR.WaitForAsync<CheckStartedEvent>(e => e.WatchId == watch.Id, Ct);
        var baselineEvt = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Baseline, Ct);

        Assert.NotNull(baselineEvt.SnapshotUrl);
        Assert.Null(baselineEvt.DiffImageUrl);
        Assert.Equal((420, 320), PngHeaderReader.ReadDimensions(await AssertPngResponseAsync(baselineEvt.SnapshotUrl!)));
        Assert.Empty(fixture.EmailSender.Messages);

        // 4. unchanged check discards snapshot, keeps baseline pinned, and sends no email
        await TriggerCheckNowAsync(watch.Id);
        var unchangedEvt = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Unchanged, Ct, excludingRunId: baselineEvt.CheckRunId);

        Assert.Null(unchangedEvt.SnapshotUrl);
        Assert.Null(unchangedEvt.DiffImageUrl);
        Assert.Equal(baselineEvt.CheckRunId, (await GetWatchAsync(watch.Id)).BaselineRunId);
        Assert.Empty(fixture.EmailSender.Messages);

        // 5. meaningful change runs SkiaSharp + DiffPlex + real GeminiDiffEvaluator + outbox email composition
        fixture.MockTarget.SetVariant(MockPageVariant.MeaningfulChange);
        fixture.GeminiClient.SetNextEvaluation(true, "Pro price rose from $49.99 to $69.99.");

        await TriggerCheckNowAsync(watch.Id);
        var changedEvt = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Changed, Ct);

        Assert.Equal("Pro price rose from $49.99 to $69.99.", changedEvt.AiSummary);
        Assert.True(changedEvt.AiShouldAlert);
        Assert.True(changedEvt.PixelDiffPercent > 0);

        var geminiCall = Assert.Single(fixture.GeminiClient.Calls);
        Assert.Contains("$49.99", geminiCall.Prompt);
        Assert.Contains("$69.99", geminiCall.Prompt);
        Assert.NotEmpty(geminiCall.DiffOverlayPng!);

        var changedDetail = await GetRunAsync(changedEvt.CheckRunId);
        Assert.Equal(baselineEvt.SnapshotUrl, changedDetail.PreviousSnapshotUrl);
        Assert.Contains("$69.99", changedDetail.TextDiffJson);
        await AssertPngResponseAsync(changedDetail.PreviousSnapshotUrl!);
        await AssertPngResponseAsync(changedDetail.SnapshotUrl!);
        await AssertPngResponseAsync(changedDetail.DiffImageUrl!);

        var alertEmail = await fixture.EmailSender.WaitForSubjectAsync("Change detected: Pricing Box", Ct);
        Assert.Equal("pricing-ops@example.com", alertEmail.To.Mailboxes.Single().Address);
        Assert.Contains("Pro price rose from $49.99 to $69.99.", alertEmail.TextBody);
        Assert.Contains("$49.99", alertEmail.HtmlBody);
        Assert.Contains("$69.99", alertEmail.HtmlBody);
        Assert.Contains("cid:", alertEmail.HtmlBody);
        var inlineOverlay = Assert.Single(alertEmail.BodyParts.OfType<MimePart>(), p => p.ContentType.IsMimeType("image", "png"));
        Assert.Equal("diff-overlay.png", inlineOverlay.FileName);

        await WaitForAlertStatusAsync(watch.Id, AlertDeliveryStatus.Sent);

        // 6. AI-filtered cosmetic change advances baseline without queuing a second alert
        fixture.MockTarget.SetVariant(MockPageVariant.CosmeticChange);
        fixture.GeminiClient.SetNextEvaluation(false, "Minor footer version tweak.");

        await TriggerCheckNowAsync(watch.Id);
        var filteredEvt = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.ChangedFiltered, Ct);

        Assert.False(filteredEvt.AiShouldAlert);
        Assert.Equal(filteredEvt.CheckRunId, (await GetWatchAsync(watch.Id)).BaselineRunId);

        await using var db = fixture.DbContextFactory.CreateDbContext();
        Assert.Equal(1, await db.AlertDeliveries.CountAsync(a => a.WatchId == watch.Id, Ct));
    }

    // verifies CSS selector preview, Gemini fail-open alerting, and target-edit baseline reset end-to-end
    [Fact]
    public async Task CssSelectorWatch_AiFailOpenAndTargetEditReset_WorkEndToEnd()
    {
        await fixture.ResetStateAsync(Ct);
        await using var signalR = await fixture.ConnectSignalRAsync(Ct);

        // 1. test-selector returns match count, scoped element PNG, and extracted DOM text
        var selectorResp = await fixture.ApiClient.PostAsJsonAsync(
            "/api/preview/test-selector",
            new TestSelectorRequest { Url = fixture.PricingUrl, CssSelector = "#status-card", SettleDelayMs = 0 },
            Ct);
        Assert.Equal(HttpStatusCode.OK, selectorResp.StatusCode);
        var selectorPreview = (await selectorResp.Content.ReadFromJsonAsync<TestSelectorResponse>(Ct))!;
        Assert.Equal(1, selectorPreview.MatchCount);
        Assert.Contains("Status: Operational", selectorPreview.ExtractedText);
        Assert.Equal((360, 180), PngHeaderReader.ReadDimensions(await AssertPngResponseAsync(selectorPreview.ImageUrl)));

        // 2. create CSS watch -> automatic Baseline
        var watch = await fixture.CreateCssWatchAsync("Service Status", "#status-card", Ct);
        var baselineEvt = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Baseline, Ct);

        // 3. mutate element while Gemini fails -> evaluator fails open and still composes change alert email
        fixture.MockTarget.SetVariant(MockPageVariant.MeaningfulChange);
        fixture.GeminiClient.SetNextFailure(new InvalidOperationException("Simulated Gemini outage"));

        await TriggerCheckNowAsync(watch.Id);
        var changedEvt = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Changed, Ct);

        Assert.Equal(GeminiDiffEvaluator.FailOpenSummary, changedEvt.AiSummary);
        Assert.True(changedEvt.AiShouldAlert);

        var failOpenEmail = await fixture.EmailSender.WaitForSubjectAsync("Service Status", Ct);
        Assert.Equal("alerts@example.com", failOpenEmail.To.Mailboxes.Single().Address);
        Assert.Contains(GeminiDiffEvaluator.FailOpenSummary, failOpenEmail.TextBody);
        Assert.Contains("Status: Degraded", failOpenEmail.HtmlBody);
        await WaitForAlertStatusAsync(watch.Id, AlertDeliveryStatus.Sent);

        // 4. editing the CSS selector resets baseline and queues a silent Baseline run (no second alert)
        var updateResp = await fixture.ApiClient.PutAsJsonAsync(
            $"/api/watches/{watch.Id:D}",
            new WatchWriteRequest
            {
                Name = watch.Name,
                Url = watch.Url,
                SelectorMode = SelectorMode.Css,
                CssSelector = "#alt-card",
                SettleDelayMs = 0,
                PixelThresholdPercent = watch.PixelThresholdPercent,
                IntervalMinutes = watch.IntervalMinutes,
                Enabled = true
            },
            Ct);
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);
        var updated = (await updateResp.Content.ReadFromJsonAsync<WatchDetailDto>(Ct))!;
        Assert.Null(updated.BaselineRunId);
        Assert.NotNull(updated.ManualTriggerRequestedAt);

        var rebaselineEvt = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Baseline, Ct, excludingRunId: baselineEvt.CheckRunId);
        Assert.Contains("Version 2.4 live", (await GetRunAsync(rebaselineEvt.CheckRunId)).ExtractedText);

        await using var db = fixture.DbContextFactory.CreateDbContext();
        Assert.Equal(1, await db.AlertDeliveries.CountAsync(a => a.WatchId == watch.Id, Ct));
    }

    // verifies real capture failure retries, auto-pause at 10 consecutive failures + email, and recovery on resume
    [Fact]
    public async Task FailingTarget_RetriesAutoPausesDispatchesAlertAndRecoversOnResume()
    {
        await fixture.ResetStateAsync(Ct);
        await using var signalR = await fixture.ConnectSignalRAsync(Ct);

        var watch = await fixture.CreateCssWatchAsync("Health Card", "#status-card", Ct);
        var baselineEvt = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Baseline, Ct);

        // 1. remove #status-card so capture exhausts retries and records a Failed run while keeping baseline pinned
        fixture.MockTarget.SetVariant(MockPageVariant.MissingSelector);
        await TriggerCheckNowAsync(watch.Id);

        var firstFail = await signalR.WaitForAsync<CheckFailedEvent>(e => e.WatchId == watch.Id && e.ConsecutiveFailures == 1, Ct);
        Assert.False(firstFail.AutoPaused);
        Assert.Contains("#status-card", firstFail.ErrorMessage);

        var afterFirstFail = await GetWatchAsync(watch.Id);
        Assert.Equal(baselineEvt.CheckRunId, afterFirstFail.BaselineRunId);
        Assert.True(afterFirstFail.Enabled);

        // 2. advance consecutive failures to 9 so the next real failure exercises auto-pause + outbox alert
        await using (var db = fixture.DbContextFactory.CreateDbContext())
        {
            var entity = await db.Watches.SingleAsync(w => w.Id == watch.Id, Ct);
            entity.ConsecutiveFailures = 9;
            await db.SaveChangesAsync(Ct);
        }

        await TriggerCheckNowAsync(watch.Id);
        var autoPauseFail = await signalR.WaitForAsync<CheckFailedEvent>(e => e.WatchId == watch.Id && e.ConsecutiveFailures == 10, Ct);
        Assert.True(autoPauseFail.AutoPaused);
        await signalR.WaitForAsync<WatchUpdatedEvent>(e => e.WatchId == watch.Id && e.Reason == "auto_paused", Ct);

        var pausedWatch = await GetWatchAsync(watch.Id);
        Assert.False(pausedWatch.Enabled);
        Assert.True(pausedWatch.IsAutoPaused);
        Assert.Equal(10, pausedWatch.ConsecutiveFailures);

        var pausedEmail = await fixture.EmailSender.WaitForSubjectAsync("Watch auto-paused: Health Card", Ct);
        Assert.Equal("alerts@example.com", pausedEmail.To.Mailboxes.Single().Address);
        Assert.Contains("10", pausedEmail.TextBody);
        Assert.Contains("#status-card", pausedEmail.HtmlBody);
        await WaitForAlertStatusAsync(watch.Id, AlertDeliveryStatus.Sent);

        // 3. restore target and resume -> scheduler picks up the watch immediately and recovers
        fixture.MockTarget.SetVariant(MockPageVariant.Baseline);
        var resumeResp = await fixture.ApiClient.PostAsync($"/api/watches/{watch.Id:D}/resume", null, Ct);
        Assert.Equal(HttpStatusCode.OK, resumeResp.StatusCode);
        var resumed = (await resumeResp.Content.ReadFromJsonAsync<WatchDetailDto>(Ct))!;
        Assert.True(resumed.Enabled);
        Assert.False(resumed.IsAutoPaused);
        Assert.Equal(0, resumed.ConsecutiveFailures);

        await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Unchanged, Ct, excludingRunId: baselineEvt.CheckRunId);
    }

    // verifies deleting a watch cascades Postgres rows, broadcasts deletion, and removes disk PNG artifacts
    [Fact]
    public async Task WatchDelete_CascadesDatabaseAndRemovesDiskArtifacts()
    {
        await fixture.ResetStateAsync(Ct);
        await using var signalR = await fixture.ConnectSignalRAsync(Ct);

        var watch = await fixture.CreateBoxWatchAsync("Disposable Watch", Ct);
        var baselineEvt = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Baseline, Ct);

        fixture.MockTarget.SetVariant(MockPageVariant.MeaningfulChange);
        fixture.GeminiClient.SetNextEvaluation(true, "Price changed.");
        await TriggerCheckNowAsync(watch.Id);
        var changedEvt = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Changed, Ct);

        // wait for the alert dispatcher to finish reading the diff overlay before deleting the watch
        await fixture.EmailSender.WaitForSubjectAsync("Disposable Watch", Ct);
        await WaitForAlertStatusAsync(watch.Id, AlertDeliveryStatus.Sent);

        string[] artifactUrls = [baselineEvt.SnapshotUrl!, changedEvt.SnapshotUrl!, changedEvt.DiffImageUrl!];
        foreach (var url in artifactUrls)
        {
            await AssertPngResponseAsync(url);
        }

        var deleteResp = await fixture.ApiClient.DeleteAsync($"/api/watches/{watch.Id:D}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);
        await signalR.WaitForAsync<WatchUpdatedEvent>(e => e.WatchId == watch.Id && e.Reason == "deleted", Ct);

        Assert.Equal(HttpStatusCode.NotFound, (await fixture.ApiClient.GetAsync($"/api/watches/{watch.Id:D}", Ct)).StatusCode);
        foreach (var url in artifactUrls)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await fixture.ApiClient.GetAsync(url, Ct)).StatusCode);
        }

        await using var db = fixture.DbContextFactory.CreateDbContext();
        Assert.Empty(await db.Watches.Where(w => w.Id == watch.Id).ToListAsync(Ct));
        Assert.Empty(await db.CheckRuns.Where(r => r.WatchId == watch.Id).ToListAsync(Ct));
        Assert.Empty(await db.AlertDeliveries.Where(a => a.WatchId == watch.Id).ToListAsync(Ct));
    }

    private async Task<WatchDetailDto> GetWatchAsync(Guid watchId) =>
        (await fixture.ApiClient.GetFromJsonAsync<WatchDetailDto>($"/api/watches/{watchId:D}", Ct))!;

    private async Task<CheckRunDetailDto> GetRunAsync(Guid runId) =>
        (await fixture.ApiClient.GetFromJsonAsync<CheckRunDetailDto>($"/api/runs/{runId:D}", Ct))!;

    private async Task TriggerCheckNowAsync(Guid watchId)
    {
        var resp = await fixture.ApiClient.PostAsync($"/api/watches/{watchId:D}/check-now", null, Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    private async Task<byte[]> AssertPngResponseAsync(string relativeUrl)
    {
        var resp = await fixture.ApiClient.GetAsync(relativeUrl, Ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("image/png", resp.Content.Headers.ContentType?.MediaType);
        var bytes = await resp.Content.ReadAsByteArrayAsync(Ct);
        Assert.NotEmpty(bytes);
        return bytes;
    }

    // polls Postgres briefly so we don't race AlertDispatcherWorker saving Status = Sent right after sending
    private async Task WaitForAlertStatusAsync(Guid watchId, AlertDeliveryStatus expectedStatus)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var db = fixture.DbContextFactory.CreateDbContext();
            var alert = await db.AlertDeliveries
                .AsNoTracking()
                .Where(a => a.WatchId == watchId)
                .OrderByDescending(a => a.CreatedAt)
                .FirstOrDefaultAsync(Ct);

            if (alert is not null && alert.Status == expectedStatus) return;
            await Task.Delay(50, Ct);
        }

        throw new TimeoutException($"Timed out waiting for alert delivery status '{expectedStatus}' for watch {watchId}.");
    }
}
