using System.Reflection;

namespace TranslatorLab.App.Tests;

public sealed class FailedChapterRetryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-retry-").FullName;
    private static readonly CatalogEntry[] Rows =
    [
        new("dialogue","Wait here.","label:first","game/story.rpy","line:1") { StoryChapter=1 },
        new("dialogue","Look, [player]!","label:first","game/story.rpy","line:2") { StoryChapter=1 },
        new("dialogue","Time to go.","label:second","game/story.rpy","line:3") { StoryChapter=2 },
        new("ui","Return to the map.","","game/screen.rpy","line:10")
    ];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private TranslationRuntime Open(TranslationCoordinator.ChapterSubmit submit,
        out TranslationCoordinator coordinator, out TranslationCache cache, CatalogEntry[]? rows = null,
        string? folder = null, bool standalone = true)
    {
        folder ??= _root;
        Directory.CreateDirectory(folder);
        var settings = new AppSettings { SourceLanguage="en", TargetLanguage="zh-CN", WorkerParallelism=1,
            PrimaryTranslationEngine="offline", OfflineTranslationModel="hy-mt3" };
        cache = new TranslationCache(Path.Combine(folder,"translations.json"),
            new RenPyNativeTranslationStore(folder,"en","zh-CN"));
        var timeline = new TranslationTimeline(Path.Combine(folder,"timeline.jsonl"));
        coordinator = new TranslationCoordinator(cache,
            new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(folder,"no-runtime"))),
            settings,timeline:timeline);
        var server = new BridgeServer(coordinator,timeline:timeline);
        var game = new GameInfo(GameEngineKind.RenPy,Path.Combine(folder,"never-launched.exe"),folder,folder,"test");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var runtime = (TranslationRuntime)typeof(TranslationRuntime).GetConstructors(flags).Single()
            .Invoke([coordinator,server,timeline,TextWriter.Null,Path.Combine(folder,"debug.log"),folder,game,cache,settings]);
        if (standalone)
        {
            typeof(TranslationRuntime).GetField("_liveAttached",flags)!.SetValue(runtime,0);
            runtime.SetOfflineTranslationEnabled(true);
        }
        coordinator.AttachChapters(rows ?? Rows,folder,GameEngineKind.RenPy,submit);
        return runtime;
    }

    private static Task<IReadOnlyList<string>> Reject() => Task.FromResult<IReadOnlyList<string>>([]);

    private static TranslationChapterIdentity Failed(TranslationGroupDetails details, int chapter)
    {
        Assert.True(details.TryGetChapterIdentity(chapter,out var identity));
        Assert.True(details.IsFailedChapter(identity));
        return identity;
    }

    private async Task<TranslationGroupDetails> ClosedHistory()
    {
        await using var runtime = Open((_,_,_,_,_) => Reject(),out var coordinator,out _);
        Assert.False(await coordinator.EnsureChapterAsync(0,default));
        Assert.False(await coordinator.EnsureChapterAsync(1,default));
        return runtime.TranslationDetails;
    }

    [Fact]
    public async Task LiveRetryClearsOnlyOneCooldownPreservesAcceptedRowsAndConfirmsTheEntireChapter()
    {
        int calls = 0;
        await using var runtime = Open((input,_,_,progress,_) =>
        {
            if (++calls <= 2) return Reject();
            Assert.Equal(new[] { "Wait here.", "Look, [V001]!" },input);
            progress(2);
            return Task.FromResult<IReadOnlyList<string>>(["忽略这条。","快看，[V001]！"]);
        },out var coordinator,out var cache,standalone:false);
        cache.Set("en","zh-CN","dialogue","",Rows[0].Text,"请在这里等。");
        Assert.False(await coordinator.EnsureChapterAsync(0,default));
        Assert.False(await coordinator.EnsureChapterAsync(1,default));
        var view = runtime.TranslationDetails;
        var first = Failed(view,1);
        Assert.Equal(ChapterRetryResult.Completed,await runtime.RetryFailedChapterAsync(view,first,default));
        Assert.False(await coordinator.EnsureChapterAsync(1,default));
        Assert.Equal(ChapterRetryResult.Stale,await runtime.RetryFailedChapterAsync(view,first,default));
        Assert.Equal(3,calls);
        Assert.Equal(2,Failed(view,2).Chapter);
        Assert.True(cache.TryGet("en","zh-CN","dialogue","",Rows[0].Text,out var original));
        Assert.Equal("请在这里等。",original);
        Assert.True(cache.TryGet("en","zh-CN","dialogue","",Rows[1].Text,out var translated));
        Assert.Equal("快看，[player]！",translated);
        Assert.Equal(2,runtime.TranslationGroups.StoryLines.Completed);
        // Both the manual cache.Set above and this chapter published this session.
        Assert.Equal(2,runtime.ProgressSnapshot.SessionNewlyTranslatedLines);
    }

    [Fact]
    public async Task NewOfflineSessionRestoresOtherFailuresWithoutStartingTheQueueOrPublishingBadMarkers()
    {
        var history = await ClosedHistory();
        var identity = Failed(history,1);
        int calls = 0;
        await using var runtime = Open((input,_,_,_,_) =>
        {
            Assert.Equal(2,input.Count);
            return Task.FromResult<IReadOnlyList<string>>(["在这里等。",++calls == 1 ? "快看！" : "快看，[V001]！"]);
        },out _,out var cache);
        Assert.Equal(ChapterRetryResult.Failed,await runtime.RetryFailedChapterAsync(history,identity,default));
        Assert.False(cache.TryGet("en","zh-CN","dialogue","",Rows[0].Text,out _));
        Assert.Equal(2,runtime.OfflineProgressSnapshot.Failure!.FailedChapters);
        Assert.Equal("CHAPTER_OUTPUT_REJECTED",runtime.OfflineProgressSnapshot.Failure!.Chapters.First().Code);
        var current = runtime.TranslationDetails;
        Assert.Equal(ChapterRetryResult.Completed,await runtime.RetryFailedChapterAsync(current,Failed(current,1),default));
        Assert.Equal(2,calls);
        Assert.Equal(2,Failed(current,2).Chapter);
        Assert.False(runtime.ActivitySnapshot.BackgroundStarted);
        Assert.True(runtime.OfflineProgressSnapshot.IsFinished);
        Assert.Equal(2,runtime.OfflineProgressSnapshot.RemainingLines);
        Assert.Equal(1,runtime.OfflineProgressSnapshot.FailedLines);
        Assert.Equal(2,Assert.Single(runtime.OfflineProgressSnapshot.Failure!.Chapters).Chapter);
        Assert.Equal(4,runtime.ProgressSnapshot.TotalKnownLines);
        Assert.Equal(2,runtime.ProgressSnapshot.TranslatedLines);
        Assert.Equal(2,runtime.ProgressSnapshot.SessionNewlyTranslatedLines);
        Assert.Equal(1,runtime.TranslationGroups.Interface.Pending);
        var kinds = runtime.OfflineProgressSnapshot.Failure!.RemainingByKind!;
        Assert.Equal(1,kinds["dialogue"]);
        Assert.Equal(1,kinds["ui"]);
        Assert.Equal(2,kinds.Values.Sum());
    }

    [Fact]
    public async Task LastFailedChapterCanRecoverWhileAnUnattemptedChoiceIsStillPending()
    {
        CatalogEntry[] rows =
        [
            Rows[0],
            new("menu","Take the side road.","label:second","game/story.rpy","line:2")
                { StoryChapter = 2, ChoiceMenu = 1 }
        ];
        int calls = 0;
        await using var runtime = Open((_,_,_,_,_) => ++calls == 1
            ? Reject() : Task.FromResult<IReadOnlyList<string>>(["在这里等。"]),
            out var coordinator,out _,rows:rows);
        Assert.False(await coordinator.EnsureChapterAsync(0,default));
        var details = runtime.TranslationDetails;
        Assert.Equal(ChapterRetryResult.Completed,await runtime.RetryFailedChapterAsync(details,Failed(details,1),default));
        var progress = runtime.OfflineProgressSnapshot;
        Assert.Equal(2,progress.TotalLines);
        Assert.Equal(1,progress.RemainingLines);
        Assert.Equal(1,runtime.TranslationGroups.Choices.Pending);
        Assert.Equal(0,progress.FailedLines);
        Assert.Null(progress.Failure);
        Assert.Equal(2,calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryCountsCurrentUniqueKindsIncludingChoicesAndKeepsOnlyThreeExamples(bool standalone)
    {
        CatalogEntry[] rows =
        [
            Rows[0], Rows[1], Rows[2],
            Rows[0] with { Node = "line:4", StoryChapter = 2 },
            new("menu","Take the side road.","label:third","game/story.rpy","line:5")
                { StoryChapter = 3, ChoiceMenu = 1 },
            new("dialogue","Arrive before dawn.","label:fourth","game/story.rpy","line:6") { StoryChapter = 4 },
            new("ui","The train just left.","compiled-chat","game/z.rpyc","pickle@0x1") { StoryChapter = 1 },
            Rows[3],
            new("name","Amber gate","file:items.json","items.json","$.name"),
            new("description","A gate in the forest.","file:items.json","items.json","$.description"),
            new("private classifier","Painted amber.","file:items.json","items.json","$.color")
        ];
        int calls = 0;
        await using var runtime = Open((_,_,_,_,_) => ++calls <= 6
            ? Reject() : Task.FromResult<IReadOnlyList<string>>(["在这里等。","快看，[V001]！"]),
            out var coordinator,out _,rows:rows);
        Assert.Equal(5,runtime.TranslationGroups.Chapters.Total);
        Assert.Equal(1,runtime.TranslationGroups.Choices.Total);
        for (int i = 0; i < 5; i++)
            Assert.False(await coordinator.EnsureChapterAsync(i,default));
        if (!standalone)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            void Set(string field, object value) => typeof(TranslationRuntime).GetField(field,flags)!.SetValue(runtime,value);
            var terminal = new CatalogActivitySnapshot(10,Failed:10,Processed:true,HasError:true)
            {
                Failure = new OfflineFailureSummary(10,5,[])
                    { RemainingByKind = new Dictionary<string,int> { ["other"] = 10 } }
            };
            Set("_backgroundWorkStarted",1);
            Set("_catalogActivity",terminal);
            Set("_offlineTerminal",terminal);
        }
        var details = runtime.TranslationDetails;
        Assert.Equal(ChapterRetryResult.Failed,await runtime.RetryFailedChapterAsync(details,Failed(details,5),default));
        var first = runtime.OfflineProgressSnapshot.Failure!;
        Assert.Equal(5,first.FailedChapters);
        Assert.Equal(5,first.Chapters[0].Chapter);
        Assert.Equal(3,first.Chapters.Count);
        Assert.Equal(4,first.RemainingByKind!["dialogue"]);
        Assert.Equal(10,first.RemainingByKind.Values.Sum());
        Assert.Equal(ChapterRetryResult.Completed,await runtime.RetryFailedChapterAsync(details,Failed(details,1),default));
        var progress = runtime.OfflineProgressSnapshot;
        Assert.Equal(10,progress.TotalLines);
        Assert.Equal(2,progress.CompletedLines);
        Assert.Equal(8,progress.RemainingLines);
        Assert.Equal(standalone ? 4 : 8,progress.FailedLines);
        var summary = progress.Failure!;
        Assert.Equal(4,summary.FailedChapters);
        Assert.Equal(3,summary.Chapters.Count);
        Assert.DoesNotContain(summary.Chapters,c => c.Chapter == 1);
        var counts = summary.RemainingByKind!;
        Assert.Equal(2,counts["dialogue"]);
        Assert.Equal(1,counts["menu"]);
        Assert.Equal(2,counts["ui"]);
        Assert.Equal(1,counts["name"]);
        Assert.Equal(1,counts["description"]);
        Assert.Equal(1,counts["other"]);
        Assert.Equal(6,counts.Count);
        Assert.Equal(summary.RemainingLines,counts.Values.Sum());
        Assert.Equal(7,calls);
    }

    [Fact]
    public async Task StaleIdentityOtherGameNativeLayerAndNonFailureAreRejected()
    {
        var history = await ClosedHistory();
        var identity = Failed(history,1);
        static Task<IReadOnlyList<string>> Unexpected() => throw new InvalidOperationException("Unexpected submission");
        var changed = Rows.ToArray();
        changed[1] = changed[1] with { Text="Another line." };
        await using (var runtime = Open((_,_,_,_,_) => Unexpected(),out _,out _,rows:changed))
            Assert.Equal(ChapterRetryResult.Stale,await runtime.RetryFailedChapterAsync(history,identity,default));
        await using (var runtime = Open((_,_,_,_,_) => Unexpected(),out _,out _,folder:Path.Combine(_root,"other")))
            Assert.Equal(ChapterRetryResult.Stale,await runtime.RetryFailedChapterAsync(history,identity,default));
        await using var live = Open((_,_,_,_,_) => Unexpected(),out var coordinator,out _,standalone:false);
        Assert.Equal(ChapterRetryResult.Stale,await live.RetryFailedChapterAsync(live.TranslationDetails,identity,default));
        Assert.Equal(ChapterRetryResult.Stale,await live.RetryFailedChapterAsync(history,identity,default));
        coordinator.SetNativeSourceLanguageHint("fr","french");
        Assert.Equal(ChapterRetryResult.Stale,await live.RetryFailedChapterAsync(history,identity,default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentClicksAndCancellationOrShutdownDoNotLeakTheWriterOrGeneratedRows(bool close)
    {
        var history = await ClosedHistory();
        var identity = Failed(history,1);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var runtime = Open(async (_,_,_,progress,token) =>
        {
            if (++calls == 1)
            {
                progress(1);
                admitted.SetResult();
                await Task.Delay(System.Threading.Timeout.Infinite,token);
            }
            return ["在这里等。","快看，[V001]！"];
        },out var coordinator,out var cache);
        using var stop = new CancellationTokenSource();
        var pending = runtime.RetryFailedChapterAsync(history,identity,stop.Token);
        await admitted.Task.WaitAsync(Timeout);
        Assert.Equal(new TranslationChapterActivity(1,2,0,1,true),Assert.Single(runtime.TranslationGroups.ActiveChapters));
        Assert.Equal(ChapterRetryResult.Busy,await runtime.RetryFailedChapterAsync(history,identity,default));
        var view = runtime.TranslationDetails;
        if (close) await runtime.DisposeAsync().AsTask().WaitAsync(Timeout);
        else stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));
        Assert.Equal(1,calls);
        Assert.True(view.IsFailedChapter(identity));
        Assert.False(cache.TryGet("en","zh-CN","dialogue","",Rows[0].Text,out _));
        Assert.False(coordinator.HasPendingManualRetry);
        if (!close)
            Assert.Equal(ChapterRetryResult.Completed,await runtime.RetryFailedChapterAsync(view,identity,default).WaitAsync(Timeout));
    }

    [Fact]
    public async Task CancellingWhileWaitingForTheWriterKeepsOtherWorkAndTheOriginalCooldown()
    {
        var otherStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOther = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var runtime = Open(async (input,_,_,_,token) =>
        {
            if (++calls == 1) return [];
            Assert.Equal(Rows[2].Text,Assert.Single(input));
            otherStarted.SetResult();
            await releaseOther.Task.WaitAsync(token);
            return ["该出发了。"];
        },out var coordinator,out _);
        Assert.False(await coordinator.EnsureChapterAsync(0,default));
        var details = runtime.TranslationDetails;
        var identity = Failed(details,1);
        using var timeout = new CancellationTokenSource(Timeout);
        var other = coordinator.EnsureChapterAsync(1,timeout.Token);
        await otherStarted.Task.WaitAsync(timeout.Token);
        using var stop = new CancellationTokenSource();
        var pending = runtime.RetryFailedChapterAsync(details,identity,stop.Token);
        try
        {
            while (!coordinator.HasPendingManualRetry) await Task.Delay(10,timeout.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));
            Assert.False(coordinator.HasPendingManualRetry);
            Assert.True(details.IsFailedChapter(identity));
        }
        finally { releaseOther.TrySetResult(); }
        Assert.True(await other.WaitAsync(Timeout));
        Assert.False(await coordinator.EnsureChapterAsync(0,default));
        Assert.Equal(2,calls);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task RetrySavedBetweenVerificationAndFinishOnlyCorrectsTheSamePass(bool replacement, bool saveError)
    {
        int calls = 0;
        await using var runtime = Open((_,_,_,_,_) => ++calls == 1
            ? Reject() : Task.FromResult<IReadOnlyList<string>>(["在这里等。","快看，[V001]！"]),
            out var coordinator,out _,rows:Rows[..2]);
        Assert.False(await coordinator.EnsureChapterAsync(0,default));
        var details = runtime.TranslationDetails;
        // Park a producer between its last deficit count and the terminal
        // publication, without launching a scanner, game or offline worker.
        using var pass = new CancellationTokenSource();
        using var next = new CancellationTokenSource();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string field, object? value) => typeof(TranslationRuntime).GetField(field,flags)!.SetValue(runtime,value);
        Set("_backgroundWorkStarted",1);
        Set("_catalogRunCancellation",pass);
        var observed = new CatalogActivitySnapshot(Total:2,Failed:2);
        Set("_catalogActivity",observed);
        try
        {
            Assert.Equal(ChapterRetryResult.Completed,
                await runtime.RetryFailedChapterAsync(details,Failed(details,1),default));
            Assert.False(runtime.OfflineProgressSnapshot.IsFinished);
            var terminal = observed with { Processed=true, HasError=true, Failure=saveError ? null :
                new OfflineFailureSummary(2,1,[new OfflineChapterFailure(0,2,"OUTPUT_LIMIT")]) };
            var reconcile = typeof(TranslationRuntime).GetMethod("ReconcileChapterRetry",flags)!;
            var result = (CatalogActivitySnapshot)reconcile.Invoke(runtime,[terminal,replacement ? next.Token : pass.Token])!;
            if (replacement || saveError) Assert.Same(terminal,result);
            else
            {
                Assert.False(result.HasError);
                Assert.Null(result.Failure);
                Assert.Equal(2,result.Translated);
                Assert.Equal(0,result.Failed);
            }
            Assert.Same(terminal,reconcile.Invoke(runtime,[terminal,pass.Token]));
        }
        finally { Set("_catalogRunCancellation",null); }
    }

    public void Dispose()
    {
        ChapterProgress.Clear(_root);
        Directory.Delete(_root,recursive:true);
    }
}
