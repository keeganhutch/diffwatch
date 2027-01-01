using DiffWatch.Shared.Enums;
using Microsoft.Playwright;

namespace DiffWatch.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class BrowserUiE2ETests(E2ETestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // drives the full Blazor WASM journey: preview + cropper drag -> live SignalR baseline & change -> all 4 DiffViewer modes
    [Fact]
    public async Task CreateBoundingBoxWatch_DetectChangeLiveViaSignalR_AndInspectAllDiffViewerModes()
    {
        await fixture.ResetStateAsync(Ct);
        await using var ui = await fixture.OpenUiPageAsync();
        var page = ui.Page;

        // 1. open dashboard and navigate to watch creation
        await page.GotoAsync(fixture.ServerBaseUrl);
        await page.GetByRole(AriaRole.Heading, new() { Name = "No watches configured yet" }).WaitForAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "+ New watch" }).ClickAsync();
        await page.GetByRole(AriaRole.Heading, new() { Name = "New watch" }).WaitForAsync();

        // 2. configure target, capture preview, and drag a crop box via cropper.js
        await FillCommonWatchFieldsAsync(page, "Pricing Monitor");
        await page.GetByRole(AriaRole.Button, new() { Name = "Capture preview" }).ClickAsync();

        var previewImg = page.Locator(".cropper-img");
        await previewImg.WaitForAsync();
        await WaitForLoadedImageAsync(page, ".cropper-img", expectedWidth: 1280);
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        await DragCropSelectionAsync(page, previewImg);
        await page.Locator(".cropper-box").WaitForAsync();
        Assert.True(int.Parse(await page.Locator("#crop-w").InputValueAsync()) > 0);
        Assert.True(int.Parse(await page.Locator("#crop-h").InputValueAsync()) > 0);

        // align coordinates to #pricing-box for deterministic diff assertions
        await page.Locator("#crop-x").FillAsync("40");
        await page.Locator("#crop-y").FillAsync("60");
        await page.Locator("#crop-w").FillAsync("420");
        await page.Locator("#crop-h").FillAsync("320");
        await page.GetByRole(AriaRole.Button, new() { Name = "Create watch" }).ClickAsync();

        // 3. wait for live SignalR Baseline update on dashboard without reloading
        var row = page.Locator(".watch-row", new() { HasTextString = "Pricing Monitor" });
        await row.WaitForAsync();
        await row.GetByText("Baseline").WaitForAsync();

        // 4. mutate target page, click Check, and verify live SignalR moves row into Needs attention
        fixture.MockTarget.SetVariant(MockPageVariant.MeaningfulChange);
        fixture.GeminiClient.SetNextEvaluation(true, "Pro price increased to $69.99.");

        await ClickRowCheckAsync(row);
        await page.Locator(".section-row.attention").WaitForAsync();
        await row.GetByText("Changed").WaitForAsync();
        await row.GetByText("Pro price increased to $69.99.").WaitForAsync();

        // 5. open Watch History and verify timeline, AI strip, and all 4 DiffViewer modes
        await row.ClickAsync();
        await page.GetByRole(AriaRole.Heading, new() { Name = "Pricing Monitor" }).WaitForAsync();
        Assert.Equal(2, await page.Locator(".run-item").CountAsync());
        await page.Locator(".ai-strip").GetByText("AI alert").WaitForAsync();
        await page.Locator(".ai-strip").GetByText("Pro price increased to $69.99.").WaitForAsync();

        // Overlay mode (default)
        await WaitForLoadedImageAsync(page, ".stage-img");

        // Side by side mode
        await SelectDiffModeAsync(page, "Side by side");
        await page.WaitForFunctionAsync(
            "() => { const imgs = document.querySelectorAll('.sbs-frame img'); return imgs.length === 2 && [...imgs].every(i => i.complete && i.naturalWidth > 0); }");

        // Curtain mode (verifies curtainSlider.js attachment and keyboard interaction)
        await SelectDiffModeAsync(page, "Curtain");
        var curtainStage = page.Locator(".curtain-stage");
        await curtainStage.WaitForAsync();
        await page.WaitForFunctionAsync(
            "() => document.querySelector('.curtain-stage')?.style.getPropertyValue('--split') === '50%'");
        Assert.Equal("50%", (await page.Locator(".curtain-head .mono").InnerTextAsync()).Trim());

        await curtainStage.FocusAsync();
        await page.Keyboard.PressAsync("Shift+ArrowRight");
        Assert.Equal("60%", (await page.Locator(".curtain-head .mono").InnerTextAsync()).Trim());

        // Text diff mode + Extracted text toggle
        await SelectDiffModeAsync(page, "Text diff");
        await page.Locator(".diff-line.deleted", new() { HasTextString = "$49.99" }).WaitForAsync();
        await page.Locator(".diff-line.inserted", new() { HasTextString = "$69.99" }).WaitForAsync();

        await page.Locator(".stage-toolbar .seg-btn", new() { HasTextString = "Extracted text" }).ClickAsync();
        await page.Locator(".extracted-pre", new() { HasTextString = "$69.99" }).WaitForAsync();

        ui.AssertNoPageErrors();
    }

    // verifies CSS selector Test selector preview in WatchEditor and AI-filtered run inspection in WatchHistory
    [Fact]
    public async Task CreateCssSelectorWatch_TestSelector_AndViewFilteredRunInHistory()
    {
        await fixture.ResetStateAsync(Ct);
        await using var ui = await fixture.OpenUiPageAsync();
        var page = ui.Page;

        await page.GotoAsync($"{fixture.ServerBaseUrl}/watches/new");
        await page.GetByRole(AriaRole.Heading, new() { Name = "New watch" }).WaitForAsync();

        await FillCommonWatchFieldsAsync(page, "Status Card Watch");
        await page.Locator(".segmented .seg-btn", new() { HasTextString = "CSS selector" }).ClickAsync();
        await page.Locator("#css-selector").FillAsync("#status-card");
        await page.GetByRole(AriaRole.Button, new() { Name = "Test selector" }).ClickAsync();

        await page.Locator(".selector-result").GetByText("1 match").WaitForAsync();
        await WaitForLoadedImageAsync(page, ".element-img");
        await page.Locator(".extracted-text", new() { HasTextString = "Status: Operational" }).WaitForAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "Create watch" }).ClickAsync();

        var row = page.Locator(".watch-row", new() { HasTextString = "Status Card Watch" });
        await row.WaitForAsync();
        await row.GetByText("Baseline").WaitForAsync();

        // cosmetic change filtered by AI updates dashboard row and history filter tab
        fixture.MockTarget.SetVariant(MockPageVariant.CosmeticChange);
        fixture.GeminiClient.SetNextEvaluation(false, "Cosmetic timestamp update.");

        await ClickRowCheckAsync(row);
        await row.GetByText("Filtered").WaitForAsync();

        await row.ClickAsync();
        await page.GetByRole(AriaRole.Heading, new() { Name = "Status Card Watch" }).WaitForAsync();
        await page.Locator(".ai-strip").GetByText("Filtered by AI").WaitForAsync();
        await page.Locator(".ai-strip").GetByText("Cosmetic timestamp update.").WaitForAsync();

        await page.Locator(".timeline-panel .filter-tab", new() { HasTextString = "Filtered" }).ClickAsync();
        Assert.Equal(1, await page.Locator(".run-item").CountAsync());
        await page.Locator(".timeline-count", new() { HasTextString = "1 matching" }).WaitForAsync();

        ui.AssertNoPageErrors();
    }

    // verifies dashboard pause/resume + filter tab, edit baseline-reset warning banner, and inline delete confirmation
    [Fact]
    public async Task DashboardActions_PauseResumeEditResetAndDelete()
    {
        await fixture.ResetStateAsync(Ct);
        await using var signalR = await fixture.ConnectSignalRAsync(Ct);

        var watch = await fixture.CreateBoxWatchAsync("Managed Watch", Ct);
        var initialBaseline = await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Baseline, Ct);

        await using var ui = await fixture.OpenUiPageAsync();
        var page = ui.Page;

        await page.GotoAsync(fixture.ServerBaseUrl);
        var row = page.Locator(".watch-row", new() { HasTextString = "Managed Watch" });
        await row.WaitForAsync();

        // 1. pause via row menu and verify Paused filter tab count
        await ClickRowMenuItemAsync(row, "Pause");
        await page.Locator(".banner-ok", new() { HasTextString = "Watch paused." }).WaitForAsync();
        await row.GetByText("Paused").WaitForAsync();

        var pausedTab = page.Locator(".filter-tab", new() { HasTextString = "Paused" });
        Assert.Equal("1", (await pausedTab.Locator(".filter-count").InnerTextAsync()).Trim());

        // 2. resume via row menu
        await ClickRowMenuItemAsync(row, "Resume");
        await page.Locator(".banner-ok", new() { HasTextString = "Watch resumed." }).WaitForAsync();
        Assert.Equal("0", (await pausedTab.Locator(".filter-count").InnerTextAsync()).Trim());

        // 3. edit watch and change crop width -> baseline-reset warning banner appears -> save re-baselines
        await ClickRowMenuItemAsync(row, "Edit");
        await page.GetByRole(AriaRole.Heading, new() { Name = "Edit watch" }).WaitForAsync();

        await page.Locator("#crop-w").FillAsync("380");
        await page.Locator("#crop-w").BlurAsync();
        await page.Locator(".banner-warn", new() { HasTextString = "resets the current baseline" }).WaitForAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "Save watch" }).ClickAsync();
        await row.WaitForAsync();

        // wait for the reset baseline check to finish cleanly before deleting
        await signalR.WaitForCompletedAsync(watch.Id, CheckRunStatus.Baseline, Ct, excludingRunId: initialBaseline.CheckRunId);

        // 4. delete via inline confirmation menu and verify empty state returns
        await ClickRowMenuItemAsync(row, "Delete");
        await row.Locator(".menu-dropdown .menu-item", new() { HasTextString = "Confirm delete" }).ClickAsync();

        await page.GetByRole(AriaRole.Heading, new() { Name = "No watches configured yet" }).WaitForAsync();
        ui.AssertNoPageErrors();
    }

    private async Task FillCommonWatchFieldsAsync(IPage page, string name)
    {
        await page.Locator("#watch-name").FillAsync(name);
        await page.Locator("#settle-delay").FillAsync("0");
        await page.Locator("#target-url").FillAsync(fixture.PricingUrl);
    }

    private static async Task DragCropSelectionAsync(IPage page, ILocator previewImg)
    {
        var box = await previewImg.BoundingBoxAsync();
        Assert.NotNull(box);
        await page.Mouse.MoveAsync(box.X + 40, box.Y + 40);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(box.X + 260, box.Y + 200, new MouseMoveOptions { Steps = 5 });
        await page.Mouse.UpAsync();
    }

    // hover reveals the row Check button (pointer-events stay disabled until .watch-row:hover)
    private static async Task ClickRowCheckAsync(ILocator row)
    {
        await row.HoverAsync();
        await row.Locator(".row-check-btn").ClickAsync();
    }

    private static async Task ClickRowMenuItemAsync(ILocator row, string label)
    {
        await row.Locator(".menu-btn").ClickAsync();
        await row.Locator(".menu-dropdown .menu-item", new() { HasTextString = label }).ClickAsync();
    }

    private static Task SelectDiffModeAsync(IPage page, string label) =>
        page.Locator(".inspector-bar .seg-btn", new() { HasTextString = label }).ClickAsync();

    private static Task WaitForLoadedImageAsync(IPage page, string selector, int? expectedWidth = null) =>
        page.WaitForFunctionAsync(
            "([sel, expectedW]) => { const img = document.querySelector(sel); return img && img.complete && (expectedW ? img.naturalWidth === expectedW : img.naturalWidth > 0); }",
            new object?[] { selector, expectedWidth });
}
