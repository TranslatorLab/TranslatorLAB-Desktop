using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class ProjectOfflineTranslationTests
{
    [Fact]
    public async Task CancelledCatalogProducerCannotAdmitOldSourceAfterFocusReset()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var intercepted = 0;
        var entries = new[] { Entry("Old blocked", "game/a.rpy", 1), Entry("Old unrelated", "game/a.rpy", 2) }
            .Concat(Enumerable.Range(1, 90).Select(index => Entry("Current source " + index, "game/z.rpy", index))).ToArray();
        await using var fixture = new Fixture(entries, blocked: text => text == "Old blocked", initialCacheMissObserved: text =>
        {
            if (text == "Old unrelated" && Interlocked.Increment(ref intercepted) == 1)
            {
                entered.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(8)))
                    throw new TimeoutException("Test did not release old producer admission");
            }
        });
        try
        {
            fixture.Runtime.SetOfflineTranslationEnabled(true);
            fixture.Runtime.TryStartBackgroundWork();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await fixture.Provider.WaitStarted("Old blocked");
            fixture.Capture("Current source 1", "game/z.rpy", 1);
            await Until(() => fixture.ReanchorCount() == 1);
            await fixture.Provider.WaitStarted("Current source 1");
            await fixture.Provider.WaitCancelled("Old blocked");

            // Pause inside RequestWithState before its admission lock, then
            // release only after cancellation and the old queue reset finished.
            // Polling the token before RequestWithState cannot close this race.
            release.Set();
            await fixture.Provider.WaitStarted("Current source 90");
            await Until(() => fixture.Runtime.OfflineProgressSnapshot.CompletedLines >= 90);
            var starts = fixture.Provider.StartedTexts;
            fixture.SaveTrace("old-producer-admission-after-reset.json");
            var currentIndex = Array.IndexOf(starts, "Current source 1");
            Assert.True(currentIndex >= 0);
            Assert.DoesNotContain("Old unrelated", starts.Skip(currentIndex));
            Assert.Equal(Enumerable.Range(1, 90).Select(index => "Current source " + index), starts.Skip(currentIndex));
            Assert.False(fixture.Runtime.TranslationCache.TryGet("en", "zh-CN", "dialogue", "", "Old unrelated", out _));
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task EnablingOfflineCancelsDelayedLegacyCatalogAdmissionAndStartsNumericProjectOrder()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseAdmission = new ManualResetEventSlim(false);
        var intercepted = 0;
        await using var fixture = new Fixture(
        [
            Entry("Legacy blocked", "game/a.rpy", 30),
            Entry("Legacy delayed", "game/a.rpy", 40),
            Entry("First numeric", "game/a.rpy", 10),
        ], blocked: text => text == "Legacy blocked", initialCacheMissObserved: text =>
        {
            if (text == "Legacy delayed" && Interlocked.Increment(ref intercepted) == 1)
            {
                entered.SetResult();
                if (!releaseAdmission.Wait(TimeSpan.FromSeconds(8)))
                    throw new TimeoutException("Test did not release legacy catalog admission");
            }
        });
        try
        {
            fixture.Runtime.TryStartBackgroundWork();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await fixture.Provider.WaitStarted("Legacy blocked");
            fixture.Runtime.SetOfflineTranslationEnabled(true);
            await fixture.Provider.WaitCancelled("Legacy blocked");
            releaseAdmission.Set();
            await fixture.Provider.WaitStarted("First numeric");
            fixture.Provider.Release.SetResult();
            await Until(() => fixture.Runtime.ActivitySnapshot.Catalog.Processed);
            fixture.SaveTrace("mode-enable-cancels-old-catalog-admission.json");
            AssertCancelledBeforeAdmission(fixture, "Legacy delayed");
            Assert.Equal(["Legacy blocked", "First numeric", "Legacy blocked", "Legacy delayed"], fixture.Provider.StartedTexts);
            Assert.Equal(3, fixture.Runtime.OfflineProgressSnapshot.CompletedLines);
        }
        finally { releaseAdmission.Set(); fixture.Provider.Release.TrySetResult(); }
    }

    [Fact]
    public async Task DetachingLiveGameCancelsDelayedSuffixAdmissionThenRestartsWholeProjectOrder()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseAdmission = new ManualResetEventSlim(false);
        var intercepted = 0;
        var initial = Enumerable.Range(1, 48).Select(index => Entry("Initial " + index, "game/a.rpy", index)).ToArray();
        var suffix = new[] { Entry("Live current", "game/z.rpy", 10), Entry("Live delayed", "game/z.rpy", 20), Entry("Live end", "game/z.rpy", 30) };
        await using var fixture = new Fixture(initial.Concat(suffix).ToArray(),
            blocked: text => text is "Initial 1" or "Live current", initialCacheMissObserved: text =>
            {
                // Lookahead may join this key too. Pause specifically the project
                // producer, whose lifetime must not survive the detach transition.
                var projectProducer = new StackTrace().GetFrames().Any(frame =>
                    frame.GetMethod()?.DeclaringType?.Name.Contains("PretranslateProjectAsync", StringComparison.Ordinal) == true);
                if (text == "Live delayed" && projectProducer && Interlocked.Increment(ref intercepted) == 1)
                {
                    entered.SetResult();
                    if (!releaseAdmission.Wait(TimeSpan.FromSeconds(8)))
                        throw new TimeoutException("Test did not release live suffix admission");
                }
            });
        try
        {
            fixture.Runtime.SetOfflineTranslationEnabled(true);
            fixture.Runtime.TryStartBackgroundWork();
            await fixture.Provider.WaitStarted("Initial 1");
            fixture.Capture("Live current", "game/z.rpy", 10);
            await fixture.Provider.WaitCancelled("Initial 1");
            await fixture.Provider.WaitStarted("Live current");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var beforeDetachStarts = fixture.Provider.StartedTexts.Length;
            fixture.DetachLiveGame();
            await fixture.Provider.WaitCancelled("Live current");
            releaseAdmission.Set();
            await Until(() => fixture.Provider.Items.Count(item => item.Text == "Initial 1") == 2);
            fixture.Provider.Release.SetResult();
            await Until(() => fixture.Runtime.ActivitySnapshot.Catalog.Processed);
            fixture.SaveTrace("detach-cancels-old-catalog-admission.json");
            AssertCancelledBeforeAdmission(fixture, "Live delayed");
            Assert.Equal(TranslationSessionMode.OfflineOnly, fixture.Runtime.SessionMode);
            Assert.Equal(initial.Concat(suffix).Select(entry => entry.Text), fixture.Provider.StartedTexts.Skip(beforeDetachStarts));
            Assert.Equal(51, fixture.Runtime.OfflineProgressSnapshot.CompletedLines);
        }
        finally { releaseAdmission.Set(); fixture.Provider.Release.TrySetResult(); }
    }

    private static void AssertCancelledBeforeAdmission(Fixture fixture, string text)
    {
        var events = fixture.TimelineEvents();
        var request = events.First(value => value.GetProperty("event").GetString() == "request_received"
            && value.TryGetProperty("text", out var content) && content.GetString() == text
            && value.TryGetProperty("priority", out var priority) && priority.GetString() == "Background");
        var traceId = request.GetProperty("traceId").GetString();
        Assert.Contains(events, value => value.GetProperty("event").GetString() == "request_cancelled_before_admission"
            && value.TryGetProperty("traceId", out var trace) && trace.GetString() == traceId);
        Assert.DoesNotContain(events, value => value.GetProperty("event").GetString() is "queue_enqueued" or "provider_request_start" or "cache_publish"
            && value.TryGetProperty("traceId", out var trace) && trace.GetString() == traceId);
    }

    [Fact]
    public async Task ResetBetweenWorkerClaimAndAttemptRegistrationCannotSubmitRemovedOwner()
    {
        var pausedClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var currentEofHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRegistration = new ManualResetEventSlim(false);
        var phases = 0;
        await using var fixture = new Fixture(
        [
            Entry("Old blocked", "game/a.rpy", 1), Entry("Old unrelated", "game/a.rpy", 2),
            Entry("Current cached", "game/z.rpy", 1),
        ], blocked: text => text == "Old blocked");
        fixture.Runtime.TranslationCache.Set("en", "zh-CN", "dialogue", "", "Current cached", "当前已译");
        fixture.Coordinator.StatusChanged += message =>
        {
            if (message.Contains("已组成批次，正在保护", StringComparison.Ordinal) && Interlocked.Increment(ref phases) == 2)
            {
                pausedClaim.SetResult();
                if (!releaseRegistration.Wait(TimeSpan.FromSeconds(8)))
                    throw new TimeoutException("Test did not release worker attempt registration");
            }
        };
        fixture.Runtime.StatusChanged += message =>
        {
            if (message.Contains("等待下一剧情锚点", StringComparison.Ordinal)) currentEofHeld.TrySetResult();
        };
        try
        {
            fixture.Runtime.SetOfflineTranslationEnabled(true);
            fixture.Runtime.TryStartBackgroundWork();
            await fixture.Provider.WaitStarted("Old blocked");
            fixture.Provider.Release.SetResult();
            await pausedClaim.Task.WaitAsync(TimeSpan.FromSeconds(8));
            fixture.Capture("Current cached", "game/z.rpy", 1);
            await currentEofHeld.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.False(fixture.Coordinator.HasForegroundTranslationWork);
            Assert.False(fixture.Coordinator.IsColdBackgroundSuspended);

            releaseRegistration.Set();
            // A background-only sentinel uses the same serial worker AFTER the
            // paused claim. Its completion proves that the old attempt drained;
            // it cannot hide the bug by adding a foreground cancellation reason.
            var sentinel = fixture.Coordinator.RequestWithState("ui", "Drain sentinel",
                priority: TranslationCoordinator.RequestPriority.Background);
            await sentinel.Completion.WaitAsync(TimeSpan.FromSeconds(8));
            fixture.SaveTrace("worker-claim-reset-before-registration.json");
            Assert.Equal(["Old blocked", "Drain sentinel"], fixture.Provider.StartedTexts);
            Assert.False(fixture.Runtime.TranslationCache.TryGet("en", "zh-CN", "dialogue", "", "Old unrelated", out _));
        }
        finally { releaseRegistration.Set(); fixture.Provider.Release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdCatalogDeduplicatesTypedRowsWithinTheCurrentLanguageOnly(bool sequential)
    {
        const string text = "Charge";
        await using var fixture = new Fixture([
            Entry(text, "game/a.rpy", 1), Entry(text, "game/a.rpy", 2),
            new("menu", text, "", "game/a.rpy", "line:3"),
            new("name", text, "character", "game/cast.rpy", "line:1"),
            new("ui", text, "screen:hud", "game/screens.rpy", "line:4"),
            new("ui", text, "", "LiveTranslatorData/runtime-misses.tsv", "runtime:1")
        ]);
        fixture.Runtime.SetSequentialTranslation(sequential);
        fixture.Coordinator.SetNativeSourceLanguageHint("en", "english");
        var layer = fixture.Coordinator.NativeIdentityContext("ui");
        var cache = fixture.Runtime.TranslationCache;
        cache.Set("en", "zh-CN", "ui", layer, text, "充能");
        cache.Set("en", "zh-CN", "menu", text, "旧语层");
        Assert.True(fixture.Runtime.TryStartBackgroundWork());
        await Until(() => fixture.Runtime.ActivitySnapshot.Catalog.Processed);
        var done = fixture.Runtime.ActivitySnapshot.Catalog;
        Assert.Equal(4, done.Total);
        Assert.Equal(1, done.Cached);
        Assert.Equal(3, done.Translated);
        Assert.Equal(0, done.Failed);
        Assert.Equal(sequential ? new[] { "name", "menu", "dialogue" } : new[] { "menu", "name", "dialogue" },
            fixture.Provider.Items.Select(i => i.Kind));
        foreach (var kind in new[] { "menu", "ui", "name", "dialogue" })
            Assert.True(cache.TryGet("en", "zh-CN", kind, layer, text, out _));
        Assert.True(cache.TryGet("en", "zh-CN", "menu", text, out var original));
        Assert.Equal("旧语层", original);
    }

    [Fact]
    public async Task OfflineProjectReadsNumericSourceOrderAndContinuesWithoutPlayback()
    {
        await using var fixture = new Fixture(
        [
            Entry("Ten", "game/a.rpy", 10), Entry("Two", "game/a.rpy", 2),
            new("menu", "Candidate", "", "game/a.rpy", "line:3"),
            Entry("One", "game/a.rpy", 1), Entry("Other source", "game/b.rpy", 1),
            Entry("One", "game/b.rpy", 2),
        ]);
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        Assert.True(fixture.Runtime.TryStartBackgroundWork());
        await Until(() => fixture.Runtime.ActivitySnapshot.Catalog.Processed);
        Assert.Equal(["Candidate", "One", "Two", "Ten", "Other source"], fixture.Provider.StartedTexts);
        Assert.Equal(5, fixture.Runtime.OfflineProgressSnapshot.CompletedLines);
        Assert.True(fixture.Runtime.ActivitySnapshot.KnownCatalogCompleted);
        var ten = fixture.Provider.Items.Single(item => item.Text == "Ten");
        Assert.Contains("One", ten.GameContext!.Previous);
        Assert.Contains("Two", ten.GameContext.Previous);
        Assert.DoesNotContain("Candidate", ten.GameContext.Previous);
        Assert.DoesNotContain("Other source", ten.GameContext.Following);
        Assert.Equal("line:10", ten.NodeId);
        fixture.SaveTrace("offline-continuous-sources.json");
    }

    [Fact]
    public async Task PauseAfterCompletionAndResumeReuseExactCacheAndWriter()
    {
        await using var fixture = new Fixture([Entry("Only", "game/a.rpy", 1)]);
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        fixture.Runtime.TryStartBackgroundWork();
        await Until(() => fixture.Runtime.ActivitySnapshot.Catalog.Processed);
        var cache = fixture.Runtime.TranslationCache;
        fixture.Runtime.SetOfflineTranslationEnabled(false);
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        await Until(() => fixture.Runtime.ActivitySnapshot.Catalog.Processed && fixture.Runtime.ActivitySnapshot.Catalog.Cached == 1);
        Assert.Same(cache, fixture.Runtime.TranslationCache);
        Assert.Single(fixture.Provider.StartedTexts);
        Assert.True(fixture.Runtime.OfflineTranslationEnabled);
    }

    [Fact]
    public async Task LiveCurrentCancelsOldCatalogThenReadsWholeCurrentSuffixWithoutPlayerAdvance()
    {
        var entries = new[] { Entry("Old blocked", "game/a.rpy", 1), Entry("Old unrelated", "game/a.rpy", 2) }
            .Concat(Enumerable.Range(1, 150).Select(index => Entry("Current source " + index, "game/z.rpy", index))).ToArray();
        await using var fixture = new Fixture(entries, blocked: text => text == "Old blocked");
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        fixture.Runtime.TryStartBackgroundWork();
        await fixture.Provider.WaitStarted("Old blocked");
        fixture.Capture("Current source 1", "game/z.rpy", 1);
        await fixture.Provider.WaitCancelled("Old blocked");
        await fixture.Provider.WaitStarted("Current source 150");
        await Until(() => fixture.Runtime.OfflineProgressSnapshot.CompletedLines >= 150);
        var starts = fixture.Provider.StartedTexts;
        var currentIndex = Array.IndexOf(starts, "Current source 1");
        fixture.SaveTrace("live-current-continuous-suffix.json");
        Assert.True(currentIndex >= 0);
        Assert.DoesNotContain("Old unrelated", starts.Skip(currentIndex));
        Assert.Contains("Current source 121", starts.Skip(currentIndex));
        Assert.False(fixture.Runtime.ActivitySnapshot.KnownCatalogCompleted);
    }

    [Fact]
    public async Task RandomJumpCancelsOldCurrentAndItsSourceThenContinuesNewSuffix()
    {
        var entries = Enumerable.Range(1, 8).Select(index => Entry("Old source " + index, "game/a.rpy", index))
            .Concat(Enumerable.Range(1, 12).Select(index => Entry("Jump source " + index, "game/z.rpy", index))).ToArray();
        await using var fixture = new Fixture(entries, blocked: text => text.StartsWith("Old source", StringComparison.Ordinal));
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        fixture.Runtime.TryStartBackgroundWork();
        await fixture.Provider.WaitStarted("Old source 1");
        fixture.Capture("Old source 2", "game/a.rpy", 2);
        await fixture.Provider.WaitStarted("Old source 2");
        fixture.Capture("Jump source 5", "game/z.rpy", 5);
        await fixture.Provider.WaitCancelled("Old source 2");
        await fixture.Provider.WaitStarted("Jump source 12");
        await Until(() => fixture.Runtime.OfflineProgressSnapshot.CompletedLines >= 8);
        var starts = fixture.Provider.StartedTexts;
        var jumpIndex = Array.IndexOf(starts, "Jump source 5");
        Assert.True(jumpIndex >= 0);
        Assert.DoesNotContain(starts.Skip(jumpIndex), text => text.StartsWith("Old source", StringComparison.Ordinal));
        Assert.DoesNotContain("Jump source 1", starts.Skip(jumpIndex));
        Assert.DoesNotContain("Old source", fixture.Provider.Items.Last(item => item.Text == "Jump source 5").GameContext!.Previous);
        fixture.SaveTrace("random-jump-cancels-old-source.json");
    }

    [Fact]
    public async Task QueuedOwnerWidensAnAlreadyRunningSuffixAndTerminatesAfterSavingAllSources()
    {
        await using var fixture = new Fixture([
            Entry("Earlier blocked", "game/a.rpy", 1), Entry("Earlier note", "game/a.rpy", 2),
            Entry("Chapter opening", "game/z.rpy", 1), Entry("Current line", "game/z.rpy", 2),
            Entry("Next line", "game/z.rpy", 3)], blocked:text => text == "Earlier blocked");
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        Assert.True(fixture.Runtime.TryStartBackgroundWork());
        await fixture.Provider.WaitStarted("Earlier blocked");
        fixture.Capture("Current line", "game/z.rpy", 2);
        await fixture.Provider.WaitCancelled("Earlier blocked");
        await fixture.WaitCached("Next line");
        Assert.False(fixture.Runtime.OfflineProgressSnapshot.IsFinished);
        fixture.Provider.Release.TrySetResult();
        fixture.Runtime.SetQueuedTranslationEnabled(true);
        fixture.Runtime.SetQueuedTranslationEnabled(true);
        await Until(() => fixture.Runtime.OfflineProgressSnapshot.IsFinished);
        var terminal = fixture.Runtime.OfflineProgressSnapshot;
        Assert.False(terminal.HasError);
        Assert.Equal(5, terminal.CompletedLines);
        Assert.Equal(0, terminal.RemainingLines);
        Assert.Equal(1, fixture.Provider.StartedTexts.Count(t => t == "Next line"));
        Assert.Equal(1, fixture.Provider.StartedTexts.Count(t => t == "Earlier note"));
        Assert.Equal(1, fixture.Provider.StartedTexts.Count(t => t == "Chapter opening"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveRequestPreemptsTheQueueWithoutReplacingItsWholeProjectPass(bool anchored)
    {
        await using var fixture = new Fixture([
            Entry("Background blocked", "game/a.rpy", 1), Entry("Still queued", "game/a.rpy", 2),
            Entry("Active line", "game/z.rpy", 1)], blocked:text => text == "Background blocked");
        fixture.Runtime.SetQueuedTranslationEnabled(true);
        Assert.True(fixture.Runtime.TryStartBackgroundWork());
        await fixture.Provider.WaitStarted("Background blocked");
        var visible = anchored ? "Active line" : "Dynamic current";
        fixture.Capture(visible, anchored ? "game/z.rpy" : "game/unknown.rpy", 1);
        await fixture.Provider.WaitCancelled("Background blocked");
        await fixture.WaitCached(visible);
        Assert.DoesNotContain("Still queued", fixture.Provider.StartedTexts);
        fixture.Provider.Release.TrySetResult();
        await Until(() => fixture.Runtime.OfflineProgressSnapshot.IsFinished);
        var terminal = fixture.Runtime.OfflineProgressSnapshot;
        Assert.False(terminal.HasError);
        Assert.Equal(3, terminal.CompletedLines);
        Assert.Equal(1, fixture.Provider.StartedTexts.Count(t => t == "Still queued"));
        Assert.Equal(0, fixture.ReanchorCount());
    }

    [Fact]
    public async Task UnresolvedDynamicCurrentHoldsOldSuffixAndTranslatesOnlyExactCurrent()
    {
        await using var fixture = new Fixture([Entry("Old blocked", "game/a.rpy", 1), Entry("Old next", "game/a.rpy", 2)],
            blocked: text => text == "Old blocked");
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        fixture.Runtime.TryStartBackgroundWork();
        await fixture.Provider.WaitStarted("Old blocked");
        fixture.Capture("Dynamic unknown current", "game/dynamic.rpy", 999);
        await fixture.Provider.WaitCancelled("Old blocked");
        await fixture.Provider.WaitStarted("Dynamic unknown current");
        await Until(() => !fixture.Runtime.OfflineProgressSnapshot.IsScanning);
        Assert.DoesNotContain("Old next", fixture.Provider.StartedTexts);
        Assert.False(fixture.Runtime.ActivitySnapshot.KnownCatalogCompleted);
        fixture.SaveTrace("dynamic-unknown-holds-unrelated-catalog.json");
    }

    [Fact]
    public async Task SameSourceLargeJumpCancelsOldAnchorAndContinuesFromNumericNewPosition()
    {
        var entries = Enumerable.Range(1, 150).Select(index => Entry("Position " + index, "game/a.rpy", index)).ToArray();
        await using var fixture = new Fixture(entries, blocked: text => text is "Position 1" or "Position 20");
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        fixture.Runtime.TryStartBackgroundWork();
        await fixture.Provider.WaitStarted("Position 1");
        fixture.Capture("Position 20", "game/a.rpy", 20);
        await fixture.Provider.WaitStarted("Position 20");
        fixture.Capture("Position 100", "game/a.rpy", 100);
        await fixture.Provider.WaitCancelled("Position 20");
        await fixture.Provider.WaitStarted("Position 150");
        var starts = fixture.Provider.StartedTexts;
        var newIndex = Array.IndexOf(starts, "Position 100");
        Assert.True(newIndex >= 0);
        Assert.All(starts.Skip(newIndex), text => Assert.True(int.Parse(text["Position ".Length..]) >= 100));
        fixture.SaveTrace("same-source-jump-numeric-suffix.json");
    }

    [Fact]
    public void DlssStoresCanPrepareNewAttachmentAfterStopWithoutLosingSubscribers()
    {
        var startup = new Dlss5StartupStateStore(true);
        var states = new List<Dlss5StartupState>();
        startup.Changed += snapshot => states.Add(snapshot.State);
        startup.Stop();
        startup.PrepareForAttach();
        startup.Succeed();
        Assert.Equal([Dlss5StartupState.Stopped, Dlss5StartupState.WaitingForPresentation, Dlss5StartupState.Succeeded], states);
        var display = new Dlss5DisplayStateStore(true);
        display.Stop();
        display.PrepareForAttach();
        Assert.False(display.Snapshot.IsStopped);
        Assert.True(display.Toggle((_, _) => true));
        display.Stop();
    }

    [Fact]
    public async Task OldDlssExitGraceCannotFailNewAttachment()
    {
        var startup = new Dlss5StartupStateStore(true);
        var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldFailure = startup.FailAfterExitGraceAsync("connection_closed", grace.Task, () => false);
        startup.Stop();
        startup.PrepareForAttach();
        grace.SetResult();
        await oldFailure;
        Assert.Equal(Dlss5StartupState.WaitingForPresentation, startup.Snapshot.State);
    }

    [Fact]
    public async Task DlssExitPredicateDoesNotHoldStateGateDuringNewAttachment()
    {
        var startup = new Dlss5StartupStateStore(true);
        var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var predicateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releasePredicate = new ManualResetEventSlim(false);
        var oldFailure = startup.FailAfterExitGraceAsync("connection_closed", grace.Task, () =>
        {
            predicateEntered.SetResult();
            releasePredicate.Wait();
            return false;
        });
        grace.SetResult();
        await predicateEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            // A callback waiting on the process gate cannot retain the DLSS
            // state gate. Preparing a new attachment must finish independently.
            await Task.Run(startup.PrepareForAttach).WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { releasePredicate.Set(); await oldFailure.WaitAsync(TimeSpan.FromSeconds(3)); }
        Assert.Equal(Dlss5StartupState.WaitingForPresentation, startup.Snapshot.State);
    }

    [Fact]
    public async Task PlaybackWithinCompletedBufferDoesNotCancelAheadProducerOrResetItsFrontier()
    {
        var entries = Enumerable.Range(1, 160).Select(index => Entry("Buffered " + index, "game/a.rpy", index)).ToArray();
        await using var fixture = new Fixture(entries, blocked: text => text is "Buffered 1" or "Buffered 140");
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        fixture.Runtime.TryStartBackgroundWork();
        await fixture.Provider.WaitStarted("Buffered 1");
        fixture.Capture("Buffered 2", "game/a.rpy", 2);
        await fixture.Provider.WaitStarted("Buffered 140");
        await fixture.WaitCached("Buffered 139");
        var anchorBefore = fixture.ReanchorCount();
        fixture.Capture("Buffered 15", "game/a.rpy", 15);
        await fixture.WaitObserved("Buffered 15");
        fixture.Capture("Buffered 35", "game/a.rpy", 35);
        await fixture.WaitObserved("Buffered 35");
        fixture.Provider.Release.SetResult();
        await fixture.Provider.WaitStarted("Buffered 160");
        await Until(() => fixture.Runtime.OfflineProgressSnapshot.CompletedLines >= 159);
        Assert.False(fixture.Provider.HasCancelled("Buffered 140"));
        Assert.Equal(anchorBefore, fixture.ReanchorCount());
        Assert.Equal(1, fixture.Provider.StartedTexts.Count(text => text == "Buffered 140"));
        Assert.Contains("Buffered 31", fixture.Provider.StartedTexts);
        Assert.Contains("Buffered 61", fixture.Provider.StartedTexts);
        Assert.Contains("Buffered 91", fixture.Provider.StartedTexts);
        fixture.SaveTrace("playback-inside-completed-buffer-continues-frontier.json");
    }

    [Fact]
    public async Task SameCurrentInsideBackgroundBatchRetainsSingleFlightAndLateCancelledResultsCannotCommit()
    {
        using var files = new Files();
        var provider = new Provider(text => text == "First background", maximumBatch: 4, emitCancelled: true);
        var settings = Settings();
        var cache = new TranslationCache(Path.Combine(files.Directory, "cache.json"));
        await using var coordinator = new TranslationCoordinator(cache, provider, settings, minimumRequestInterval: TimeSpan.Zero);
        coordinator.SetProjectPretranslationEnabled(true);
        var first = coordinator.RequestAsync("dialogue", "First background");
        var background = coordinator.RequestAsync("dialogue", "Current in same batch");
        await provider.WaitStarted("First background");
        var current = coordinator.RequestAsync("dialogue", "Current in same batch", priority: TranslationCoordinator.RequestPriority.Live);
        Assert.Same(background, current);
        await provider.WaitCancelled("First background");
        Assert.Equal("译文 Current in same batch", await current.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "", "Current in same batch", out var result));
        Assert.Equal("译文 Current in same batch", result);
        provider.Release.TrySetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "", "First background", out var firstResult));
        Assert.Equal("译文 First background", firstResult);
    }

    [Fact]
    public async Task RejectedAndEmptyProjectCannotReportAllCompletedOrRetryForever()
    {
        await using var empty = new Fixture([]);
        empty.Runtime.SetOfflineTranslationEnabled(true);
        empty.Runtime.TryStartBackgroundWork();
        await Until(() => empty.Runtime.ActivitySnapshot.Catalog.Processed);
        Assert.True(empty.Runtime.ActivitySnapshot.Catalog.HasError);
        Assert.False(empty.Runtime.ActivitySnapshot.KnownCatalogCompleted);
        await using var rejected = new Fixture([Entry("Reject this", "game/a.rpy", 1)], reject: true);
        rejected.Runtime.SetOfflineTranslationEnabled(true);
        rejected.Runtime.TryStartBackgroundWork();
        await Until(() => rejected.Runtime.ActivitySnapshot.Catalog.Processed);
        Assert.Equal(1, rejected.Runtime.ActivitySnapshot.Catalog.Failed);
        Assert.False(rejected.Runtime.ActivitySnapshot.KnownCatalogCompleted);
        Assert.InRange(rejected.Provider.StartedTexts.Length, 1, 2); // One bounded repair pass is existing provider policy.
    }

    [Fact]
    public async Task FailedLiveAttachKeepsOfflineRuntimeAndLeaseUsable()
    {
        await using var fixture = new Fixture([Entry("Only", "game/a.rpy", 1)]);
        fixture.Runtime.SetOfflineTranslationEnabled(true);
        fixture.Runtime.TryStartBackgroundWork();
        await Until(() => fixture.Runtime.ActivitySnapshot.Catalog.Processed);
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Runtime.AttachLiveGameAsync());
        Assert.Equal(TranslationSessionMode.OfflineOnly, fixture.Runtime.SessionMode);
        Assert.True(fixture.Runtime.OfflineTranslationEnabled);
        Assert.False(fixture.Runtime.HasTerminalGameExited);
        Assert.Throws<InvalidOperationException>(() => TranslationRuntime.AcquireWriterLease(fixture.DataDirectory));
    }

    [Fact]
    public async Task AttachWaitsForPublishedDetachBarrierBeforeOpeningAnyGameProcess()
    {
        await using var fixture = new Fixture([]);
        var detach = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.PublishPendingDetach(detach);
        using var cancel = new CancellationTokenSource();
        var attach = fixture.Runtime.AttachLiveGameAsync(cancellationToken: cancel.Token);
        Assert.False(attach.IsCompleted); // Invalid synthetic executable would fail immediately without the barrier.
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attach);
        Assert.False(detach.Task.IsCompleted); // Cancelling an attach cannot release somebody else's cleanup barrier.
        detach.TrySetResult();
        Assert.Equal(TranslationSessionMode.OfflineOnly, fixture.Runtime.SessionMode);
    }

    [Fact]
    public void JumpHistoryKeepsOnlyNewCurrentAsReferenceForItsFollowingSentence()
    {
        var store = new GameTranslationContextStore();
        static BridgeRuntimeTextObservation At(string text, string node) =>
            new(node, "dialogue", text, "", node, node, "source", true, "same-connection");
        store.Observe(At("Old scene", "a"));
        store.Observe(At("Jump current", "b"));
        store.ClearPlaybackHistory(retainCurrent: true);
        store.Observe(At("Next sentence", "c"));
        var context = store.Resolve(new("c", "dialogue", "Next sentence", NodeId: "c"));
        Assert.Equal("Jump current", context.Previous);
        store.ClearPlaybackHistory(retainCurrent: false);
        store.Observe(At("New session", "d"));
        Assert.Empty(store.Resolve(new("d", "dialogue", "New session", NodeId: "d")).Previous);
    }

    private static CatalogEntry Entry(string text, string source, int line) => new("dialogue", text, "", source, "line:" + line);
    private static AppSettings Settings() => new() { SourceLanguage = "en", TargetLanguage = "zh-CN", PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt2", WorkerParallelism = 1 };
    private static async Task Until(Func<bool> predicate)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!predicate()) await Task.Delay(10, limit.Token);
    }

    private sealed class Files : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "project-offline-tests-" + Guid.NewGuid().ToString("N"));
        public Files() => System.IO.Directory.CreateDirectory(Directory);
        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Files _files = new();
        private readonly TranslationTimeline _timeline;
        public Fixture(CatalogEntry[] entries, Func<string, bool>? blocked = null, bool reject = false,
            Action<string>? initialCacheMissObserved = null)
        {
            DataDirectory = Path.Combine(_files.Directory, "LiveTranslatorData");
            Directory.CreateDirectory(DataDirectory);
            var settings = Settings();
            Provider = new Provider(blocked ?? (_ => false), reject: reject);
            var cache = new TranslationCache(Path.Combine(DataDirectory, "translations.json"));
            _timeline = new TranslationTimeline(Path.Combine(DataDirectory, "timeline.jsonl"), maximumEntries: 10000);
            var coordinator = new TranslationCoordinator(cache, Provider, settings, minimumRequestInterval: TimeSpan.Zero,
                initialCacheMissObserved: initialCacheMissObserved, timeline: _timeline);
            Coordinator = coordinator;
            var server = new BridgeServer(coordinator, timeline: _timeline);
            var game = new GameInfo(GameEngineKind.UnityMono, Path.Combine(_files.Directory, "never-launched.exe"), _files.Directory, DataDirectory, "isolated");
            var constructor = typeof(TranslationRuntime).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            Runtime = (TranslationRuntime)constructor.Invoke([coordinator, server, _timeline, TextWriter.Null,
                Path.Combine(DataDirectory, "debug.log"), DataDirectory, game, cache, settings]);
            Set("_writerLease", TranslationRuntime.AcquireWriterLease(DataDirectory));
            Set("_catalogEntries", entries);
            Set("_catalogSourceBatchIndex", new CatalogSourceBatchIndex(entries));
            Set("_liveAttached", 0);
        }
        public string DataDirectory { get; }
        public TranslationRuntime Runtime { get; }
        public TranslationCoordinator Coordinator { get; }
        public Provider Provider { get; }
        public void PublishPendingDetach(TaskCompletionSource completion) => Set("_liveDetachCompletion", completion);
        public void DetachLiveGame()
        {
            Set("_liveAttached", 0);
            typeof(TranslationRuntime).GetMethod("ResumeOfflineAfterDetach", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Runtime, null);
        }
        private void Set(string name, object value) => typeof(TranslationRuntime).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Runtime, value);
        public void Capture(string text, string source, int line)
        {
            Set("_liveAttached", 1);
            typeof(TranslationRuntime).GetMethod("BridgeRuntimeTextObserved", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Runtime,
                [new BridgeRuntimeTextObservation(Guid.NewGuid().ToString("N"), "dialogue", text, "", source + ":" + line + "#say", source + ":" + line, source, true)]);
        }
        public async Task WaitCached(string text) => await Until(() => Runtime.TranslationCache.TryGet("en", "zh-CN", "dialogue", "", text, out _));
        public async Task WaitObserved(string text) => await Until(() =>
        {
            _timeline.Flush();
            return ReadTimeline().Any(line => line.Contains("progress_resolved", StringComparison.Ordinal)
                && line.Contains(text, StringComparison.Ordinal));
        });
        public int ReanchorCount()
        {
            _timeline.Flush();
            return ReadTimeline().Count(line => line.Contains("offline_catalog_reanchored", StringComparison.Ordinal));
        }
        private string[] ReadTimeline()
        {
            using var stream = new FileStream(_timeline.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        public JsonElement[] TimelineEvents()
        {
            _timeline.Flush();
            return ReadTimeline().Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        }
        public void SaveTrace(string file)
        {
            var directory = Environment.GetEnvironmentVariable("EN_CN_LT_TEST_TRACE_DIRECTORY")
                ?? Path.Combine(Path.GetTempPath(), "project-offline-traces", Environment.ProcessId.ToString());
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, file), JsonSerializer.Serialize(Provider.Trace.ToArray(), new JsonSerializerOptions { WriteIndented = true }));
            _timeline.Flush();
            File.Copy(_timeline.Path, Path.Combine(directory, Path.ChangeExtension(file, ".timeline.jsonl")), overwrite: true);
        }
        public async ValueTask DisposeAsync() { await Runtime.DisposeAsync(); _files.Dispose(); }
    }

    private sealed class Provider(Func<string, bool> blocked, int maximumBatch = 1, bool emitCancelled = false, bool reject = false)
        : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _started = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _cancelled = new();
        public ConcurrentQueue<TranslationRequestItem> Items { get; } = new();
        public ConcurrentQueue<object> Trace { get; } = new();
        public string[] StartedTexts => Items.Select(static item => item.Text).ToArray();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string DisplayName => "Controlled project provider";
        public int MaximumBatchItems => maximumBatch;
        public long MaximumBatchUtf8Bytes => 1000000;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task WaitStarted(string text) => _started.GetOrAdd(text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(8));
        public Task WaitCancelled(string text) => _cancelled.GetOrAdd(text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(8));
        public bool HasCancelled(string text) => _cancelled.TryGetValue(text, out var value) && value.Task.IsCompleted;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) =>
            TranslateStreamingAsync(items, settings, progress, null, cancellationToken);
        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            foreach (var item in items)
            {
                Items.Enqueue(item);
                Trace.Enqueue(new { phase = "submitted", item.Text, source = item.BranchPath, node = item.NodeId, sourceContext = item.GameContext });
                _started.GetOrAdd(item.Text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            }
            try
            {
                if (items.Any(item => blocked(item.Text))) await Release.Task.WaitAsync(cancellationToken);
                if (reject) return new Dictionary<string, string>();
                foreach (var item in items)
                {
                    itemCompleted?.Invoke(new(item.Id, "译文 " + item.Text));
                    Trace.Enqueue(new { phase = "completed", item.Text, source = item.BranchPath, node = item.NodeId });
                }
                return new Dictionary<string, string>();
            }
            catch (OperationCanceledException)
            {
                foreach (var item in items)
                {
                    if (emitCancelled) itemCompleted?.Invoke(new(item.Id, "过时结果 " + item.Text));
                    Trace.Enqueue(new { phase = "cancelled", item.Text, source = item.BranchPath, node = item.NodeId });
                    _cancelled.GetOrAdd(item.Text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                }
                throw;
            }
        }
    }
}
