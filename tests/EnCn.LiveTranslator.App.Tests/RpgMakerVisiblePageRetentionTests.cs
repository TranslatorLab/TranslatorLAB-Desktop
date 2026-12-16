using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed partial class RpgMakerScreenRuntimeTests
{
    [Fact]
    public async Task ASettlingNewPageBecomesCurrentWhileLegacyHudKeepsChanging()
    {
        await using var fixture = new Fixture(Enumerable.Range(1, 65).Select(i => Entry("Settling story " + i, i)).ToArray(),
            blocked: "Settling story 3");
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Settling story 1", 1), Row("Settling story 2", 2)));
        await fixture.Provider.WaitStarted("Settling story 3");
        const string current = "Actual new page while the clock keeps changing";
        await fixture.Send(Page(2, 2, Row(current, 10) with { context = "rpgm:runtime:dialogue:" + current }));
        await fixture.Provider.WaitCancelled("Settling story 3");
        using var stopHud = new CancellationTokenSource();
        var changes = 0;
        var changingHud = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    stopHud.Token.ThrowIfCancellationRequested();
                    await fixture.SendHud("Settling clock tick " + Interlocked.Increment(ref changes));
                    await Task.Delay(25, stopHud.Token);
                }
            }
            catch (OperationCanceledException) when (stopHud.IsCancellationRequested) { }
        });
        try
        {
            // Bound both the local settle policy and the 500 ms standard policy.
            // A HUD must not renew the actual page's stability deadline.
            await fixture.Provider.WaitStarted(current).WaitAsync(TimeSpan.FromMilliseconds(1600));
            await Task.Delay(500);
            Assert.False(changingHud.IsCompleted);
            Assert.True(Volatile.Read(ref changes) >= 10);
            var afterOld = fixture.Provider.Starts.SkipWhile(text => text != "Settling story 3").Skip(1)
                .First(text => !text.StartsWith("Settling clock tick ", StringComparison.Ordinal));
            Assert.Equal(current, afterOld);
            Assert.False(fixture.Cached("Settling story 3"));
        }
        finally
        {
            stopHud.Cancel();
            await changingHud;
            fixture.SaveTrace("settling-new-page-survives-continuously-changing-hud.json");
        }
    }

    [Fact]
    public void CurrentPageSurvivesConsumedDeltaButClearAndDisconnectCannotBeResurrectedByFileHistory()
    {
        var inbox = new TranslationRuntime.RuntimeRpgMakerScreenInbox();
        var page = Parse(Page(1, 1, Row("Visible first", 1), Row("Visible second", 2)), "first-connection");
        Assert.True(inbox.Offer(page));
        Assert.Same(page, inbox.TakeLatest([]));
        Assert.Null(inbox.TakeLatest([]));
        Assert.Same(page, inbox.CurrentPage);
        Assert.False(inbox.Offer(page));
        Assert.True(inbox.IsLatest(page.ScreenId, page.ScreenRevision));

        var clear = Parse(Page(2, 2), "first-connection");
        Assert.True(inbox.Offer(clear));
        Assert.Null(inbox.CurrentPage);
        Assert.Same(clear, inbox.TakeLatest([]));
        Assert.Null(inbox.TakeLatest([]));
        Assert.True(TranslationRuntime.TryParseRuntimeProgressEntries(FileRow(Page(1, 1, Row("Late old", 1))), out var oldFile));
        Assert.Null(inbox.TakeLatest(oldFile));
        Assert.Null(inbox.CurrentPage);
        Assert.False(inbox.IsLatest(page.ScreenId, page.ScreenRevision));

        var next = Parse(Page(3, 3, Row("After clear", 3)), "first-connection");
        Assert.True(inbox.Offer(next));
        Assert.Same(next, inbox.CurrentPage);
        inbox.Disconnect("first-connection");
        Assert.Null(inbox.CurrentPage);
        Assert.Null(inbox.TakeLatest([]));
        Assert.False(inbox.IsLatest(next.ScreenId, next.ScreenRevision));
        Assert.True(TranslationRuntime.TryParseRuntimeProgressEntries(FileRow(Page(4, 4, Row("Late post-disconnect file", 4))), out var lateFile));
        Assert.Null(inbox.TakeLatest(lateFile));
        Assert.Null(inbox.CurrentPage);

        var reconnect = Parse(Page(5, 5, Row("Current reconnected", 5)), "new-connection");
        Assert.True(inbox.Offer(reconnect));
        inbox.Disconnect("first-connection");
        Assert.Same(reconnect, inbox.CurrentPage);
        Assert.Same(reconnect, inbox.TakeLatest(lateFile));
        Assert.Null(inbox.TakeLatest(lateFile));
        Assert.True(inbox.IsLatest(reconnect.ScreenId, reconnect.ScreenRevision));
    }

    [Fact]
    public void DurableStartupSnapshotIsRetainedAndNewSocketSessionRetiresItsOldPage()
    {
        var inbox = new TranslationRuntime.RuntimeRpgMakerScreenInbox();
        Assert.True(TranslationRuntime.TryParseRuntimeProgressEntries(FileRow(Page(1, 1, Row("Durable current", 1))), out var file));
        var initial = inbox.TakeLatest(file);
        Assert.Equal("Durable current", Assert.Single(initial!.Entries).Text);
        Assert.Same(initial, inbox.CurrentPage);
        Assert.Null(inbox.TakeLatest(file));
        var next = Parse(Page(1, 1, Row("New process page", 1)) with { screen_id = "rpgm:second-process:1" }, "next-connection");
        Assert.True(inbox.Offer(next));
        Assert.Same(next, inbox.TakeLatest(file));
        Assert.Same(next, inbox.CurrentPage);
        Assert.False(inbox.Offer(initial with { ConnectionId = "old-connection" }));
        Assert.Same(next, inbox.CurrentPage);
    }

    [Fact]
    public async Task HudOnlyPollCannotCancelVisiblePageOrItsSafeSourceBuffer()
    {
        await using var fixture = new Fixture(Enumerable.Range(1, 65).Select(i => Entry("Buffered story " + i, i)).ToArray(),
            blocked: "Buffered story 1");
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Buffered story 1", 1), Row("Buffered story 2", 2)));
        await fixture.Provider.WaitStarted("Buffered story 1");
        await fixture.SendHud("Visible clock marker");
        // The HUD request is admitted by the actual monitor after it classifies
        // this poll. The current dialogue must still own the occupied worker.
        await fixture.WaitRequested("Visible clock marker");
        Assert.False(fixture.Provider.HasCancelled("Buffered story 1"));
        fixture.Provider.Release.TrySetResult();
        await fixture.WaitCached("Buffered story 65");
        Assert.Equal(1, fixture.Provider.Starts.Count(text => text == "Buffered story 1"));
        Assert.False(fixture.Provider.HasCancelled("Buffered story 1"));
        var story = fixture.Provider.Starts.Where(text => text.StartsWith("Buffered story ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["Buffered story 1", "Buffered story 2"], story.Take(2).OrderBy(text => text));
        Assert.Equal(Enumerable.Range(3, 63).Select(i => "Buffered story " + i), story.Skip(2));
        fixture.SaveTrace("visible-page-survives-hud-and-continues-safe-source-through-65.json");
    }

    [Fact]
    public async Task UnresolvedPageSurvivesChangingHudWithoutStartingUnrelatedCatalog()
    {
        await using var fixture = new Fixture(Enumerable.Range(1, 30).Select(i => Entry("Unrelated catalog " + i, i)).ToArray(),
            blocked: "Dynamic visible story");
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Dynamic visible story", 401), Row("Visible page sibling", 402)));
        await fixture.Provider.WaitStarted("Dynamic visible story");
        for (var i = 0; i < TranslationRuntime.UntrustedFastForwardScreenThreshold + 4; i++)
        {
            var marker = "Changed clock marker " + i;
            await fixture.SendHud(marker);
            await fixture.WaitRequested(marker);
        }
        Assert.False(fixture.Provider.HasCancelled("Dynamic visible story"));
        fixture.Provider.Release.TrySetResult();
        await fixture.WaitCached("Visible page sibling");
        Assert.Contains("Dynamic visible story", fixture.Provider.Starts);
        Assert.DoesNotContain(fixture.Provider.Starts, text => text.StartsWith("Unrelated catalog ", StringComparison.Ordinal));
        fixture.SaveTrace("unresolved-page-survives-changing-hud-current-only.json");
    }

    [Fact]
    public async Task ExplicitOfflineContinuationKeepsItsCurrentPageAnchorAcrossHudPolls()
    {
        var entries = new[] { new CatalogEntry("dialogue", "Old unrelated directory item", "", "www/data/Map001.json",
            "$.events[0].pages[0].list[1].parameters[0]") }
            .Concat(Enumerable.Range(1, 65).Select(i => Entry("Offline buffered story " + i, i))).ToArray();
        await using var fixture = new Fixture(entries, blocked: "Old unrelated directory item");
        await fixture.Start(continuous: true);
        await fixture.Provider.WaitStarted("Old unrelated directory item");
        await fixture.Send(Page(1, 1, Row("Offline buffered story 1", 1), Row("Offline buffered story 2", 2)));
        await fixture.Provider.WaitCancelled("Old unrelated directory item");
        await fixture.Provider.WaitStarted("Offline buffered story 1");
        await fixture.SendHud("Offline visible clock marker");
        await fixture.WaitRequested("Offline visible clock marker");
        await fixture.WaitCached("Offline buffered story 65");
        Assert.All(Enumerable.Range(1, 65), i => Assert.Equal(1, fixture.Provider.Starts.Count(text => text == "Offline buffered story " + i)));
        var story = fixture.Provider.Starts.Where(text => text.StartsWith("Offline buffered story ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["Offline buffered story 1", "Offline buffered story 2"], story.Take(2).OrderBy(text => text));
        Assert.Equal(Enumerable.Range(3, 63).Select(i => "Offline buffered story " + i), story.Skip(2));
        fixture.SaveTrace("offline-current-page-survives-hud-and-continues-through-65.json");
    }
}
