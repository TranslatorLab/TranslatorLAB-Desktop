namespace TranslatorLab.App.Tests;

// These tests time worker wake-ups and task scheduling under real deadlines.
// Keep the concurrency inside the tests independent of other suites.
[CollectionDefinition("Offline scheduling", DisableParallelization = true)]
public sealed class OfflineSchedulingCollection { }

[Collection("Offline scheduling")]
public sealed class OfflineProjectQueueTests
{
    private static readonly OfflineTranslationSnapshot Done = new(true, false, 10, 10, 0, false)
        { IsFinished = true };
    private static GameProject P(string id) => new() { Id = id, DisplayName = id };
    private sealed class Fake(Func<OfflineTranslationSnapshot> read, int cached = 0,
        Func<Task>? release = null) : IOfflineProjectSession
    {
        public OfflineTranslationSnapshot Progress => read();
        public int CachedLines => cached;
        public bool Attached, Detached;
        public bool OwnerStopping { get; init; }
        public void Attach() => Attached = true;
        public void Detach() => Detached = true;
        public TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask DisposeAsync()
        {
            if (release != null) await release();
            Disposed.TrySetResult();
        }
    }

    private readonly List<OfflineProjectResult> _results = [];
    private Task Run(OfflineProjectQueue queue, Func<GameProject, CancellationToken, Task<IOfflineProjectSession>> start,
        CancellationToken stop = default, params string[] names) =>
        queue.RunAsync(names.Select(P).ToArray(), start, (_, _, _, _) => { }, _results.Add, stop)
            .WaitAsync(TimeSpan.FromSeconds(5));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlineQueueNeverReopensAfterSharedStopOrUnfinishedWork(bool ownerStopping)
    {
        var queue = new OfflineProjectQueue { RetryUnfinished = false, RestrictToInitialProjects = true };
        int opens = 0;
        await Run(queue, (_, _) =>
        {
            opens++;
            return Task.FromResult<IOfflineProjectSession>(new Fake(() => Done with { CompletedLines = 8 })
                { OwnerStopping = ownerStopping });
        }, default, "one");
        var result = Assert.Single(_results);
        Assert.Equal(ownerStopping ? OfflineProjectOutcome.Paused : OfflineProjectOutcome.Incomplete, result.Outcome);
        Assert.False(result.Retry);
        Assert.Equal(1,opens);
    }

    [Fact]
    public async Task MissingExecutableIsClassifiedBeforeSetupAndCanReturnOnTheRetry()
    {
        var dir = Directory.CreateTempSubdirectory("tl-queue-registration-");
        try
        {
            var exe = Path.Combine(dir.FullName, "private-name", "game.exe");
            int opened = 0;
            await Run(new(), (p, _) =>
            {
                if (p.Id == "next")
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
                    File.WriteAllBytes(exe, []);
                }
                MissingOfflineGameException.Check(exe);
                opened++;
                return Task.FromResult<IOfflineProjectSession>(new Fake(() => Done));
            }, default, "missing", "next");
            Assert.Equal(2, opened);
            Assert.Equal(3, _results.Count);
            Assert.Equal(OfflineFaultStage.MissingGame, _results[0].FaultStage);
            Assert.Null(_results[0].Detail);
            Assert.True(_results[0].NeedsRetry);
            Assert.Equal("missing", _results[^1].Project.Id);
            Assert.True(_results[^1].Retry);
            Assert.Equal(OfflineProjectOutcome.Completed, _results[^1].Outcome);
            Assert.Null(_results[^1].FaultStage);
            Assert.Throws<MissingOfflineGameException>(() => MissingOfflineGameException.Check(dir.FullName));
            Assert.Throws<MissingOfflineGameException>(() => MissingOfflineGameException.Check(exe+".gone"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task LiveOnlyAndHelperExecutablesHaveDistinctReasonsAndDoNotStopTheNextGame()
    {
        var dir = Directory.CreateTempSubdirectory("tl-queue-helper-");
        try
        {
            var exe = Path.Combine(dir.FullName, "UnityCrashHandler64.exe");
            File.WriteAllBytes(exe, []);
            File.WriteAllBytes(Path.Combine(dir.FullName, "UnityPlayer.dll"), []);
            await Run(new(), (p, _) =>
            {
                if (p.Id == "helper") GameDetector.Detect(exe);
                if (p.Id == "live") throw new OfflineLiveOnlyException("do not export");
                return Task.FromResult<IOfflineProjectSession>(new Fake(() => Done));
            }, default, "live", "helper", "next");
            Assert.Equal(OfflineProjectOutcome.Completed, _results[2].Outcome);
            Assert.Equal(OfflineFaultStage.LiveOnly, _results[0].FaultStage);
            Assert.Equal(OfflineFaultStage.UnityCrashHandler, _results[1].FaultStage);
            Assert.All(_results.Where(r => r.Project.Id != "next"), r =>
            {
                Assert.Equal(OfflineProjectOutcome.Failed, r.Outcome);
                Assert.Null(r.Detail);
                Assert.NotEqual("需要处理", OfflineProgressPresentation.FaultLabel(r.FaultStage));
            });
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task MissingInternalFileIsAnOpenErrorNotAMissingGame()
    {
        await Run(new(), (_, _) => throw new FileNotFoundException("dependency"), default, "game");
        Assert.Equal(2, _results.Count);
        Assert.All(_results, r => Assert.Equal(OfflineFaultStage.Open, r.FaultStage));
    }

    [Fact]
    public async Task SingleManualOpenFailureUsesLocalizedCategoryWithoutPrivateDetails()
    {
        const string path = @"C:\private\game.exe";
        await Run(new(), (_, _) => throw new IOException(path), default, "game");
        var result = _results[^1];
        Assert.True(result.Retry);
        Assert.Equal(path, result.Detail);
        var label = OfflineProgressPresentation.SingleOpenFailureLabel(true, 1, [result]);
        Assert.Equal("无法打开游戏项目", label);
        Assert.Equal("無法開啟遊戲專案", UiStrings.Translate(label!, "zh-Hant"));
        Assert.Equal("Could not open the game project", UiStrings.Translate(label!, "en"));
        Assert.Equal("Click for details", UiStrings.Translate("点击查看详情", "en"));
        Assert.Equal("點選查看詳情", UiStrings.Translate("点击查看详情", "zh-Hant"));
        Assert.Null(OfflineProgressPresentation.SingleOpenFailureLabel(false, 1, [result]));
        Assert.Null(OfflineProgressPresentation.SingleOpenFailureLabel(true, 2, [result]));
        Assert.Null(OfflineProgressPresentation.SingleOpenFailureLabel(true, 1,
            [result with { FaultStage = OfflineFaultStage.Translate }]));
        Assert.Null(OfflineProgressPresentation.SingleOpenFailureLabel(true, 1,
            [result with { Outcome = OfflineProjectOutcome.Stalled }]));
        foreach (var stage in new[] { OfflineFaultStage.LiveOnly, OfflineFaultStage.MissingGame, OfflineFaultStage.UnityCrashHandler })
            Assert.Equal(OfflineProgressPresentation.FaultLabel(stage),
                OfflineProgressPresentation.SingleOpenFailureLabel(true, 1, [result with { FaultStage = stage }]));
    }

    [Fact]
    public async Task CachedSkippedAndOnlyProblemsRetriedOnceAfterOtherGames()
    {
        var order = new List<string>();
        Fake? previous = null;
        bool clean = true;
        await Run(new(), (p, _) =>
        {
            order.Add(p.Id);
            clean &= previous == null || previous.Detached && previous.Disposed.Task.IsCompleted;
            if (p.Id == "error") throw new IOException("locked");
            var snap = p.Id switch
            {
                "paused" => Done with { Enabled = false, IsFinished = false },
                "partial" => Done with { CompletedLines = 8, RemainingLines = 2 },
                "empty" => Done with { TotalLines = 0, CompletedLines = 0, HasError = true },
                "recover" when order.Count(a => a == p.Id) == 1 => Done with { HasError = true },
                _ => Done
            };
            previous = new Fake(() => snap, p.Id == "cached" ? 10 : 0);
            return Task.FromResult<IOfflineProjectSession>(previous);
        }, default, "error","cached","paused","partial","empty","recover","last","last");
        Assert.True(clean);
        Assert.Equal("error cached paused partial empty recover last error paused partial empty recover", string.Join(' ', order));
        Assert.Equal(OfflineProjectOutcome.Cached, _results[1].Outcome);
        Assert.Equal(OfflineProjectOutcome.Paused, _results[2].Outcome);
        Assert.Equal(OfflineProjectOutcome.Incomplete, _results[3].Outcome);
        Assert.Equal(OfflineProjectOutcome.Empty, _results[4].Outcome);
        Assert.True(_results.Last().Retry);
        Assert.Equal(OfflineProjectOutcome.Completed, _results.Last().Outcome);
    }

    [Fact]
    public async Task TerminalGapsAreIncompleteButStageAndQualityErrorsStillFail()
    {
        var gaps = Done with { CompletedLines = 8, RemainingLines = 2, FailedLines = 2, HasError = true };
        await Run(new(), (project, _) =>
        {
            var status = project.Id switch
            {
                "quality" => Done with { HasError = true },
                "save" => gaps with { FaultStage = OfflineFaultStage.Save },
                "early" => gaps with { IsFinished = false },
                _ => gaps
            };
            return Task.FromResult<IOfflineProjectSession>(new Fake(() => status));
        }, default, "gaps", "quality", "save", "early");
        Assert.Equal(8, _results.Count);
        foreach (var retry in new[] { false, true })
        {
            var attempts = _results.Where(x => x.Retry == retry).ToArray();
            Assert.Equal(new[] { OfflineProjectOutcome.Incomplete, OfflineProjectOutcome.Failed,
                OfflineProjectOutcome.Failed, OfflineProjectOutcome.Failed }, attempts.Select(x => x.Outcome));
            Assert.Equal(OfflineFaultStage.Save, attempts[2].FaultStage);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualRetryOwnsLibraryBeforeOpenDeadlineAndSurvivesStoppingQueue(bool stopEarly)
    {
        using var stop = new CancellationTokenSource();
        var manual = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new OfflineProjectQueue
        {
            ActiveChapterRetry = p => p.Id == "busy" ? manual.Task : null,
            IdleLimit = TimeSpan.FromMilliseconds(100)
        };
        var opened = new List<string>();
        var run = Run(queue, (project, token) =>
        {
            token.ThrowIfCancellationRequested();
            opened.Add(project.Id);
            return Task.FromResult<IOfflineProjectSession>(new Fake(() => Done));
        }, stop.Token, "other", "busy");
        try
        {
            await Task.Delay(250);
            Assert.False(run.IsCompleted);
            Assert.Equal(new[] { "other" }, opened);
            if (stopEarly) stop.Cancel();
            else manual.SetResult();
            await run;
            Assert.Equal(2, _results.Count);
            Assert.False(_results[1].Retry);
            Assert.Equal(stopEarly ? OfflineProjectOutcome.Stopped : OfflineProjectOutcome.Completed, _results[1].Outcome);
            Assert.Equal(stopEarly ? 1 : 2, opened.Count);
            Assert.Equal(!stopEarly, manual.Task.IsCompleted);
        }
        finally { manual.TrySetResult(); }
    }

    [Fact]
    public async Task StalledProgressSkipsButLongStreamingChapterRenewsDeadline()
    {
        long ms = 0;
        var queue = new OfflineProjectQueue { Timestamp = () => ms, Poll = _ =>
            { ms += 60_000; return Task.CompletedTask; } };
        await Run(queue, (p, _) =>
        {
            var start = ms;
            return Task.FromResult<IOfflineProjectSession>(new Fake(() => p.Id == "long" && ms-start >= 900_000
                ? Done : Done with { IsFinished = false, ProgressVersion = p.Id == "long" ? ms : 0 }));
        }, default, "frozen", "long");
        Assert.Equal(new[] { OfflineProjectOutcome.Stalled, OfflineProjectOutcome.Completed,
            OfflineProjectOutcome.Stalled }, _results.Select(r => r.Outcome));
        Assert.Equal(1_500_000L, ms);
    }

    [Fact]
    public async Task UncooperativeStartupCannotPublishAfterAnotherGameStarts()
    {
        var late = new Fake(() => Done);
        var lateOpen = new TaskCompletionSource<IOfflineProjectSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var n = 0;
        await Run(new() { IdleLimit = TimeSpan.FromMilliseconds(100) }, (p, _) =>
        {
            if (n++ == 0) return lateOpen.Task;
            lateOpen.TrySetResult(late);
            return Task.FromResult<IOfflineProjectSession>(new Fake(() => Done));
        }, default, "hung", "next");
        await late.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(late.Attached);
        Assert.False(late.Detached);
        Assert.Equal(OfflineProjectOutcome.Stalled, _results[0].Outcome);
        Assert.Equal("next", _results[1].Project.Id);
        Assert.Equal(3, _results.Count);
    }

    [Fact]
    public async Task ManualStopDuringHungOpenNeverRunsNextOrRetry()
    {
        using var stop = new CancellationTokenSource();
        var late = new Fake(() => Done);
        var opening = new TaskCompletionSource<IOfflineProjectSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Run(new(), (_, _) => opening.Task, stop.Token, "one", "two");
        stop.Cancel();
        await run;
        Assert.Equal(OfflineProjectOutcome.Stopped, Assert.Single(_results).Outcome);
        opening.SetResult(late);
        await late.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(late.Attached);
    }

    [Fact]
    public async Task HungReleaseDetachedBeforeNextProjectAndStop()
    {
        using var stop = new CancellationTokenSource();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Fake(() => Done, release: () => hold.Task);
        var second = new Fake(() => { stop.Cancel(); return Done with { IsFinished = false }; },
            release: () => hold.Task);
        var queue = new OfflineProjectQueue { ReleaseLimit = TimeSpan.FromMilliseconds(80),
            StopGrace = TimeSpan.FromMilliseconds(50) };
        try
        {
            await Run(queue, (p, _) => Task.FromResult<IOfflineProjectSession>(p.Id == "one" ? first : second),
                stop.Token, "one","two","three");
            Assert.True(first.Detached && second.Detached);
            Assert.Equal(2, _results.Count);
            Assert.Equal(OfflineProjectOutcome.ReleaseTimeout, _results[0].Outcome);
            Assert.Equal(OfflineProjectOutcome.Stopped, _results[1].Outcome);
        }
        finally { hold.SetResult(); }
    }

    [Fact]
    public async Task ZeroRowsDistinguishEmptyFromScanAndSaveFaultsAndRetryOnce()
    {
        var empty = Done with { TotalLines = 0, CompletedLines = 0, HasError = true };
        await Run(new(), (p, _) =>
        {
            var snap = p.Id switch
            {
                "scan" => empty with { FaultStage = OfflineFaultStage.Scan },
                "save" => empty with { FaultStage = OfflineFaultStage.Save },
                "open" => throw new IOException("private path"),
                _ => empty
            };
            return Task.FromResult<IOfflineProjectSession>(new Fake(() => snap));
        }, default, "scan", "save", "empty", "open");
        Assert.Equal(8, _results.Count);
        foreach (var retry in new[] { false, true })
        {
            var attempts = _results.Where(item => item.Retry == retry).ToArray();
            Assert.Equal(new[] { OfflineProjectOutcome.Failed, OfflineProjectOutcome.Failed,
                OfflineProjectOutcome.Empty, OfflineProjectOutcome.Failed }, attempts.Select(item => item.Outcome));
            Assert.Equal(new OfflineFaultStage?[] { OfflineFaultStage.Scan, OfflineFaultStage.Save,
                null, OfflineFaultStage.Open }, attempts.Select(item => item.FaultStage));
        }
    }

    [Fact]
    public void QueueLabelsHaveEnglishAndTraditionalChinese()
    {
        Assert.Equal("Translate all offline", UiStrings.Translate("全部离线翻译", "en"));
        Assert.Equal("Offline text scan failed", UiStrings.Translate("离线文本扫描失败", "en"));
        Assert.Equal("離線譯文儲存失敗", UiStrings.Translate("离线译文保存失败", "zh-Hant"));
        Assert.Equal("停止全部", UiStrings.Translate("停止全部", "zh-Hant"));
        Assert.Equal("五分鐘無進度，已跳過", UiStrings.Translate("五分钟无进度，已跳过", "zh-Hant"));
    }
}
