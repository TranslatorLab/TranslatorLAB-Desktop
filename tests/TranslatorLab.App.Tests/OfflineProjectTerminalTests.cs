using System.Reflection;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class OfflineProjectTerminalTests
{
    private sealed class Session : IAsyncDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("tlab-offline-terminal-").FullName;
        internal readonly TranslationRuntime Runtime;
        internal readonly TranslationCache Cache;
        internal TranslationCache ReadSaved() => new(Path.Combine(_root, "translations.json"));
        internal int Calls;

        internal Session(CatalogEntry[] rows, TranslationCoordinator.GroupSubmit submit, int cached = 0,
            IReadOnlyList<CatalogEntry>? scan = null)
        {
            var settings = new AppSettings();
            Cache = new TranslationCache(Path.Combine(_root, "translations.json"));
            for (var i = 0; i < cached; i++)
                Cache.Set("en", "zh-CN", rows[i].Kind, rows[i].Text, $"已校订第{i}行。");
            var coordinator = new TranslationCoordinator(Cache,
                new OfflineTranslationProvider(Path.Combine(_root, "no-runtime")), settings);
            coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy, submitGroup:(jobs, options, done, token, live, progress) =>
            {
                Interlocked.Increment(ref Calls);
                return submit(jobs, options, done, token, live, progress);
            });
            var timeline = new TranslationTimeline(Path.Combine(_root, "timeline.jsonl"), maximumEntries:1000);
            var game = new GameInfo(GameEngineKind.RenPy, Path.Combine(_root, "never-launched.exe"), _root, _root, "test");
            var constructor = typeof(TranslationRuntime).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            Runtime = (TranslationRuntime)constructor.Invoke([coordinator, new BridgeServer(coordinator, timeline:timeline),
                timeline, TextWriter.Null, Path.Combine(_root, "debug.log"), _root, game, Cache, settings]);
            void Set(string key, object value) => typeof(TranslationRuntime).GetField(key,
                BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Runtime, value);
            Set("_catalogEntries", scan ?? rows);
            Set("_catalogSourceBatchIndex", new CatalogSourceBatchIndex(rows));
            Set("_liveAttached", 0);
            Runtime.SetOfflineTranslationEnabled(true);
            Assert.True(Runtime.TryStartBackgroundWork());
        }

        internal async Task<OfflineTranslationSnapshot> End()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (!Runtime.OfflineProgressSnapshot.IsFinished) await Task.Delay(10, timeout.Token);
            var snapshot = Runtime.OfflineProgressSnapshot;
            Assert.True(Runtime.ActivitySnapshot.Catalog.Processed);
            Assert.False(snapshot.IsScanning);
            Assert.False(snapshot.WasCancelled);
            Assert.Equal(snapshot.TotalLines, snapshot.CompletedLines + snapshot.RemainingLines);
            Assert.Equal(snapshot.TotalLines, Runtime.ProgressSnapshot.TotalKnownLines);
            Assert.Equal(snapshot.CompletedLines, Runtime.ProgressSnapshot.TranslatedLines);
            Assert.Equal(snapshot.RemainingLines, snapshot.FailedLines);
            return snapshot;
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            ChapterProgress.Clear(_root);
            Directory.Delete(_root, recursive:true);
        }
    }

    private static CatalogEntry Line(int i, string text, string chapter = "start") =>
        new("dialogue", text, "label:" + chapter, "game/story.rpy", "line:" + (i + 1));
    private static CatalogEntry[] AlmostDone(string last) =>
        [..Enumerable.Range(0,999).Select(i => Line(i,$"This is page {i}.")), Line(999,last)];

    [Fact]
    public async Task NativeLastLineCompletesWithoutCreatingAFakeTranslationOrLoadingTheWorker()
    {
        CatalogEntry[] rows = [..AlmostDone("这行已经是中文。"), Line(1000,"  \r\n "), Line(1001,"This is page 1.")];
        await using var run = new Session(rows, (_,_,_,_,_,_) => throw new InvalidOperationException(), cached:999);
        var result = await run.End();
        Assert.False(result.HasError);
        Assert.True(run.Runtime.ActivitySnapshot.KnownCatalogCompleted);
        Assert.Equal(1000, result.TotalLines);
        Assert.Equal(1000, result.CompletedLines);
        Assert.Equal(100, run.Runtime.ProgressSnapshot.CompletionPercent);
        Assert.True(result.ProgressVersion > 0);
        Assert.False(run.Cache.TryGet("en", "zh-CN", "dialogue", "", rows[999].Text, out _));
        Assert.Equal(0, run.Calls);
    }

    [Fact]
    public async Task RejectedLastLineFinishesAtNinetyNinePointNineWithoutSplittingOrRetrying()
    {
        var rows = AlmostDone("The final page.");
        int submitted = 0;
        await using var run = new Session(rows, (inputs, _, complete, _, _, _) =>
        {
            submitted = Assert.Single(inputs).Texts.Count;
            complete(0, null, "CHAPTER_ALIGNMENT");
            return Task.CompletedTask;
        }, cached:999);
        var result = await run.End();
        Assert.True(result.HasError);
        Assert.False(run.Runtime.ActivitySnapshot.KnownCatalogCompleted);
        Assert.Equal(1, result.RemainingLines);
        Assert.Equal(99.9, run.Runtime.ProgressSnapshot.CompletionPercent, precision:1);
        Assert.Equal(1000, submitted);
        Assert.Equal(1, run.Calls);
        Assert.False(run.Cache.TryGet("en", "zh-CN", "dialogue", "", rows[999].Text, out _));
    }

    [Fact]
    public async Task IdenticalDialogueCannotMaskMissingUiTextAtCompletion()
    {
        const string text = "Follow me home.";
        CatalogEntry[] rows = [Line(0, text), new("ui", text, "", "game/ui.rpy", "line:1"),
            new("ui", text, "", "game/ui.rpy", "line:2")];
        await using var run = new Session(rows, (inputs, _, complete, _, _, _) =>
        {
            Assert.Single(inputs);
            complete(0, null, "CHAPTER_ALIGNMENT");
            return Task.CompletedTask;
        }, cached:1);
        var result = await run.End();
        Assert.True(run.Cache.TryGet("en", "zh-CN", "dialogue", "", text, out _));
        Assert.False(run.Cache.TryGet("en", "zh-CN", "ui", "", text, out _));
        Assert.Equal(2, result.TotalLines);
        Assert.Equal(1, result.CompletedLines);
        Assert.Equal(1, result.RemainingLines);
        Assert.True(result.HasError);
        Assert.False(run.Runtime.ActivitySnapshot.KnownCatalogCompleted);
        Assert.Equal(2, run.Calls); // One attempt and one bounded UI repair, counted once.
    }

    [Fact]
    public async Task RepeatedSourceLessUiIsSubmittedOnceEvenWhenDialogueWasAlreadyCached()
    {
        const string text = "Follow me home.";
        var ui = new CatalogEntry("ui", text, "", "", "");
        await using var run = new Session([Line(0, text), ui, ui], (inputs, _, complete, _, _, _) =>
        {
            Assert.Single(Assert.Single(inputs).Texts);
            complete(0, ["跟我回家。"], null);
            return Task.CompletedTask;
        }, cached:1);
        var result = await run.End();
        Assert.True(run.Cache.TryGet("en", "zh-CN", "ui", "", text, out var translated));
        Assert.Equal("跟我回家。", translated);
        Assert.Equal(2, result.TotalLines);
        Assert.Equal(2, result.CompletedLines);
        Assert.False(result.HasError);
        Assert.Equal(1, run.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedChapterKeepsOldKeysIntactAndCountsOnlyNewMenuTranslation(bool earlySuccess)
    {
        const string text = "Follow me home.";
        CatalogEntry[] rows = [Line(0, text), Line(1, text) with { Kind = "menu" }, Line(2, text)];
        OfflineChapterInput? sent = null;
        await using var run = new Session(rows, (inputs, _, complete, _, _, _) =>
        {
            sent = Assert.Single(inputs);
            if (sent.Contexts!=null)
            {
                Assert.Equal("choice",Assert.Single(sent.Contexts).Kind);
                Assert.Equal(text,Assert.Single(sent.Texts));
                complete(0,[earlySuccess ? "跟我回家。" : ""],null);
            }
            else complete(0, [text, "跟我回家。", text], null);
            return Task.CompletedTask;
        }, cached:1);
        var result = await run.End();
        Assert.NotNull(sent);
        if (!earlySuccess)
        {
            Assert.Equal(new[] { text, text, text }, sent.Texts);
            Assert.Equal(new[] { 0, 2 }, sent.Known);
        }
        Assert.Equal(earlySuccess ? 1 : 3, run.Calls);
        Assert.Equal(2, result.TotalLines);
        Assert.Equal(2, result.CompletedLines);
        Assert.False(result.HasError);
        Assert.Equal(1, run.Runtime.ActivitySnapshot.Catalog.Cached);
        Assert.Equal(1, run.Runtime.ActivitySnapshot.Catalog.Translated);
        Assert.Equal(1, run.Runtime.ProgressSnapshot.SessionNewlyTranslatedLines);
        Assert.Equal(100, run.Runtime.ProgressSnapshot.CompletionPercent);
        var saved = run.ReadSaved();
        Assert.True(saved.TryGet("en", "zh-CN", "dialogue", "", text, out var dialogue));
        Assert.Equal("已校订第0行。", dialogue);
        Assert.True(saved.TryGet("en", "zh-CN", "menu", "", text, out var menu));
        Assert.Equal("跟我回家。", menu);
    }

    [Fact]
    public async Task AlreadyCachedMixedKindsSkipWorkerAndKeepSessionNewCountAtZero()
    {
        const string text = "Follow me home.";
        CatalogEntry[] rows = [Line(0, text), Line(1, text) with { Kind = "menu" }, Line(2, text)];
        await using var run = new Session(rows, (_,_,_,_,_,_) => throw new InvalidOperationException(), cached:2);
        var result = await run.End();
        Assert.False(result.HasError);
        Assert.Equal(0, run.Calls);
        Assert.Equal(2, result.TotalLines);
        Assert.Equal(2, result.CompletedLines);
        Assert.Equal(2, run.Runtime.ActivitySnapshot.Catalog.Cached);
        Assert.Equal(0, run.Runtime.ProgressSnapshot.SessionNewlyTranslatedLines);
    }

    [Fact]
    public async Task LooseBytecodeAliasesDoNotReopenAlreadyTranslatedSourceDialogue()
    {
        const string text = "Follow me home.";
        CatalogEntry[] rows = [Line(0, text),
            new("script", text, "compiled:story.rpyc", "game/story.rpyc", "pickle@0xA"),
            new("ui", text, "compiled:story.rpyc", "game/story.rpyc", "pickle@0xB"),
            new("ui", text, "compiled-literal:story.rpyc:", "game/story.rpyc", "pickle@0xC/literal:1")];
        await using var run = new Session(rows, (_,_,_,_,_,_) => throw new InvalidOperationException(), cached:1);
        var result = await run.End();
        Assert.False(result.HasError);
        Assert.Equal(1, result.TotalLines);
        Assert.Equal(1, result.CompletedLines);
        Assert.Equal(0, run.Calls);
    }

    [Theory]
    [InlineData("pickle@0xA/marked:1", "compiled-marked", "Follow me home.")]
    [InlineData("pickle@0xB/literal:1", "compiled-literal:story.rpyc:", "An unrelated label.")]
    public async Task MarkedAndUniqueBytecodeLabelsStillReachTheWorker(string node, string context, string label)
    {
        CatalogEntry[] rows = [Line(0, "Follow me home."), new("ui", label, context, "game/story.rpyc", node)];
        await using var run = new Session(rows, (inputs, _, complete, _, _, _) =>
        {
            Assert.Equal(label, Assert.Single(Assert.Single(inputs).Texts));
            complete(0, ["显示界面文字。"], null);
            return Task.CompletedTask;
        }, cached:1);
        var result = await run.End();
        Assert.False(result.HasError);
        Assert.Equal(2, result.TotalLines);
        Assert.Equal(1, run.Calls);
    }

    [Fact]
    public async Task LaterWholeChapterCanSatisfyAnEarlierFailureWithTheSameOriginal()
    {
        CatalogEntry[] rows = [Line(0,"Please wait."), Line(1,"Please wait.","next"), Line(2,"Good morning.","next")];
        await using var run = new Session(rows, (inputs, _, complete, _, _, _) =>
        {
            Assert.Equal(2, inputs.Count);
            Assert.Equal("Please wait.", inputs[1].Texts[0]);
            complete(0, null, "CHAPTER_ALIGNMENT");
            complete(1, ["请稍候。", "早上好。"], null);
            return Task.CompletedTask;
        });
        var result = await run.End();
        Assert.Equal(2, result.TotalLines);
        Assert.Equal(2, result.CompletedLines);
        Assert.Equal(0, result.FailedLines);
        Assert.False(result.HasError);
        Assert.True(run.Runtime.ActivitySnapshot.KnownCatalogCompleted);
        Assert.Equal(1, run.Calls);
    }

    private sealed class BrokenCatalog : IReadOnlyList<CatalogEntry>
    {
        public int Count => 1;
        public CatalogEntry this[int index] => throw new IOException("private path");
        public IEnumerator<CatalogEntry> GetEnumerator() => throw new IOException("private path");
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task UnreadableCatalogMarksScanFailureBeforeAnyCountIsPublished()
    {
        await using var run = new Session([], (_,_,_,_,_,_) => throw new InvalidOperationException(),
            scan:new BrokenCatalog());
        var result = await run.End();
        Assert.True(result.HasError);
        Assert.Equal(0, result.TotalLines);
        Assert.Equal(OfflineFaultStage.Scan, result.FaultStage);
        Assert.DoesNotContain("private path", System.Text.Json.JsonSerializer.Serialize(result));
        Assert.Equal(0, run.Calls);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("malformed")]
    [InlineData("no-result")]
    [InlineData("worker-exit")]
    public async Task EmptyOrFailedPassHasATerminalStateWithoutFalseSuccess(string kind)
    {
        CatalogEntry[] rows = kind switch
        {
            "empty" => [],
            "blank" => [Line(0,"  "), Line(1,"\t\r\n")],
            _ => [Line(0,"The first line."), Line(1,"The second line.")]
        };
        await using var run = new Session(rows, (_, _, complete, _, _, _) =>
        {
            if (kind == "worker-exit") throw OfflineTranslationProvider.Failure("Worker exited.", "PROCESS_FAILED");
            if (kind == "malformed") complete(0, ["不能单独写入。"], null);
            return Task.CompletedTask;
        });
        var result = await run.End();
        Assert.True(result.HasError);
        Assert.False(run.Runtime.ActivitySnapshot.KnownCatalogCompleted);
        Assert.Equal(0, result.CompletedLines);
        Assert.Equal(kind is "empty" or "blank" ? 0 : 2, result.FailedLines);
        Assert.Equal(kind == "worker-exit" ? OfflineFaultStage.Translate : (OfflineFaultStage?)null, result.FaultStage);
        Assert.Equal(kind is "empty" or "blank" ? 0 : 1, run.Calls);
    }

    [Fact]
    public async Task ProcessExitAfterASuccessfulSiblingSavesItBeforeTheQueueAdvances()
    {
        CatalogEntry[] rows = [Line(0,"First page."), Line(1,"Last page.","end")];
        await using var run = new Session(rows, (_, _, done, _, _, _) =>
        {
            done(0, ["第一页。"], null);
            throw OfflineTranslationProvider.Failure("Worker exited.", "PROCESS_FAILED");
        });
        var result = await run.End();
        Assert.True(result.HasError);
        Assert.Equal(1, result.CompletedLines);
        Assert.Equal(1, result.FailedLines);
        var saved = run.ReadSaved();
        Assert.True(saved.TryGet("en", "zh-CN", "dialogue", "", rows[0].Text, out var translation));
        Assert.Equal("第一页。", translation);
        Assert.False(saved.TryGet("en", "zh-CN", "dialogue", "", rows[1].Text, out _));
    }

    [Fact]
    public async Task PauseAndResumeNeverReuseAnOldTerminalState()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        await using var run = new Session([Line(0,"The last line.")], async (_, _, done, token, _, _) =>
        {
            if (++attempts == 1)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            done(0, ["最后一行。"], null);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        run.Runtime.SetOfflineTranslationEnabled(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!run.Runtime.OfflineProgressSnapshot.WasCancelled) await Task.Delay(10, timeout.Token);
        Assert.False(run.Runtime.OfflineProgressSnapshot.IsFinished);
        run.Runtime.SetOfflineTranslationEnabled(true);
        Assert.False(run.Runtime.OfflineProgressSnapshot.WasCancelled);
        Assert.False((await run.End()).HasError);
        Assert.Equal(2, attempts);
        run.Runtime.SetOfflineTranslationEnabled(false);
        Assert.False(run.Runtime.OfflineProgressSnapshot.IsFinished);
    }
}
