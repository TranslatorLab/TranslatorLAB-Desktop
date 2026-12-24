using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class TranslationGroupsCoreTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-counts-").FullName;
    private readonly AppSettings _settings = new()
    {
        SourceLanguage = "en", TargetLanguage = "zh-CN", PrimaryTranslationEngine = "offline",
        OfflineTranslationModel = "hy-mt3", WorkerParallelism = 1
    };
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _coordinator;

    public TranslationGroupsCoreTests()
    {
        _cache = new TranslationCache(Path.Combine(_root,"translations.json"),
            new RenPyNativeTranslationStore(_root, "en", "zh-CN"));
        _coordinator = new TranslationCoordinator(_cache,
            new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(_root, "no-runtime"))),
            _settings);
    }

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root, recursive:true);
    }

    private static CatalogEntry Row(string text, int line, int chapter = 1, string kind = "dialogue") =>
        new(kind, text, "label:test", "game/test.rpy", $"line:{line}") { StoryChapter = chapter };
    private void Save(CatalogEntry row, string value, string layer = "") =>
        _cache.Set("en", "zh-CN", row.Kind, layer, row.Text, value);
    private TranslationGroupsSnapshot Snapshot => _coordinator.TranslationGroups;

    [Fact]
    public void StandaloneChoiceRetainsRoleWhenTheStaticIndexStripsContext()
    {
        var action = new CatalogEntry("menu","Go back","screen-choice:routes","game/actions.rpy","line:4");
        _coordinator.AttachChapters([action],_root,GameEngineKind.RenPy);
        Assert.Equal(1,Snapshot.Choices.Total);
        Assert.Equal(0,Snapshot.Interface.Total);
    }

    [Fact]
    public void StaticIndexCountsUniqueIdentitiesAndEveryOccurrenceWithoutAProjectPass()
    {
        var shared = Row("The door closed.",1);
        var choice = Row("Open the door.",2,kind:"menu");
        var native = Row("已经到站。",4,2);
        var name = Row("Nolan",5,kind:"name");
        var ui = Row("Open the door.",6,kind:"ui");
        var other = Row("Unknown inscription.",7,kind:"script");
        Save(shared, "门关上了。");
        Save(name, "诺兰");
        Assert.False(Snapshot.IsCatalogInitialized);
        _coordinator.AttachChapters([shared, choice, shared with { StoryChapter=2, Node="line:3" },
            native, name, ui, other, other with { Node="line:8" }, shared with { Kind="script" }],
            _root, GameEngineKind.RenPy);
        var start = Snapshot;
        Assert.True(start.IsCatalogInitialized);
        Assert.Equal(new TranslationGroupCount(1,1,1,0), start.Names);
        Assert.Equal(new TranslationGroupCount(1,0,0,0), start.Interface);
        Assert.Equal(new TranslationGroupCount(1,0,0,0), start.Other);
        Assert.Equal(new TranslationGroupCount(2,2,2,0), start.StoryLines);
        Assert.Equal(new TranslationGroupCount(1,0,0,0), start.Choices);
        Assert.Equal(new TranslationGroupCount(2,1,1,0), start.Chapters);
        Assert.Empty(start.ActiveChapters);
        Assert.Empty(start.RecentChapters);
        Assert.DoesNotContain("Nolan",JsonSerializer.Serialize(start));
        Assert.DoesNotContain("test.rpy",JsonSerializer.Serialize(start));
        // Index registration must not inflate the existing live throughput.
        Assert.Equal(0,_coordinator.ProgressSnapshot.TotalKnownLines);
        Save(choice,"开门。");
        Assert.Equal(new TranslationGroupCount(2,2,1,0), Snapshot.Chapters);
        Assert.True(_cache.Remove("en","zh-CN","dialogue","",shared.Text));
        Assert.Equal(new TranslationGroupCount(2,0,0,0), Snapshot.Chapters);
        Assert.Equal(new TranslationGroupCount(2,1,1,0), Snapshot.StoryLines);
        Assert.Equal(new TranslationGroupCount(1,1,0,0), Snapshot.Choices);
        Assert.Equal(1,start.Chapters.Completed);
        Save(shared,"门又关了。");
        Assert.Equal(new TranslationGroupCount(2,2,0,0),Snapshot.Chapters);
        Assert.Equal(new TranslationGroupCount(2,2,1,0),Snapshot.StoryLines);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentChaptersKeepWatermarksSeparateFromAcceptanceAndFailedKeysRecover(bool live)
    {
        var a = Row("Please wait here.",1);
        var b = Row("The sun is up.",2);
        var c = Row("Follow me.",3);
        var d = Row("The bell rang.",4,2);
        var rows = new[] { a,b,c,d,Row("Run to the gate.",5,2) };
        Save(a,"请在这里等。");
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,
            rolling:(inputs,_,complete,_,visible,progress,_) =>
            {
                Assert.Equal(live,visible);
                Assert.Equal(2,inputs.Count);
                var first = inputs[0].Texts.Count == 3 ? 0 : 1;
                var second = 1-first;
                progress!(first,2);
                progress(first,1);
                progress(first,4);
                progress(second,1);
                var active = Snapshot;
                Assert.Equal(2,active.ActiveChapters.Count);
                Assert.Contains(new TranslationChapterActivity(1,3,1,2,live),active.ActiveChapters);
                Assert.Contains(new TranslationChapterActivity(2,2,0,1,false),active.ActiveChapters);
                Assert.Equal(new TranslationGroupCount(5,1,1,0),active.StoryLines);
                var hud = ChapterProgress.Read(_root,Environment.TickCount64)?.Percent;
                progress(first,3);
                progress(second,2);
                Assert.Equal(hud,ChapterProgress.Read(_root,Environment.TickCount64)?.Percent);
                Assert.Contains(new TranslationChapterActivity(1,3,1,3,live),Snapshot.ActiveChapters);
                Assert.Equal(1,Snapshot.StoryLines.Completed);
                Assert.Equal(0,Snapshot.Chapters.Completed);
                complete(second,null,"OUTPUT_LIMIT");
                Assert.Single(Snapshot.ActiveChapters);
                Assert.Equal(new TranslationChapterActivity(2,2,0,0,false),Assert.Single(Snapshot.RecentChapters));
                complete(first,[a.Text,"太阳升起来了。","跟我来。"],null);
                return Task.CompletedTask;
            });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default,
            liveSession:live);
        var end = Snapshot;
        Assert.Empty(end.ActiveChapters);
        Assert.Equal(new TranslationGroupCount(5,3,1,2),end.StoryLines);
        Assert.Equal(new TranslationGroupCount(2,1,0,1),end.Chapters);
        Assert.Equal(new[]{1,2},end.RecentChapters.Select(c => c.Chapter));
        Save(d,"铃声响了。");
        Assert.Equal(1,Snapshot.StoryLines.Failed);
        Assert.Equal(1,Snapshot.Chapters.Failed);
        Save(rows[4],"快跑到门口！");
        Assert.Equal(new TranslationGroupCount(2,2,0,0),Snapshot.Chapters);
        Assert.Equal(2,Snapshot.RecentChapters[1].CompletedLines);
    }

    [Fact]
    public async Task PartialInterfaceResultsAndNameAliasesCountOnlyPublishedEntries()
    {
        _settings.SequentialTranslation=false;
        var name = Row("Nolan",1,kind:"name") with { Context="character" };
        var rows = new[]{name,name with { Text="NOLAN", Node="line:2" },
            Row("Read the notes",3,kind:"ui"),Row("Find the ledger",4,kind:"ui")};
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,
            submitGroup:(inputs,_,complete,_,_,_) =>
            {
                var task = Assert.Single(inputs);
                if (task.Contexts![0].Kind == "name")
                {
                    Assert.Equal(new TranslationGroupCount(2,1,0,1),Snapshot.Interface);
                    complete(0,["诺兰"],null);
                }
                else
                {
                    Assert.Equal(new TranslationGroupCount(2,0,0,0),Snapshot.Names);
                    complete(0,["阅读笔记",""],null);
                }
                return Task.CompletedTask;
            });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default);
        Assert.Equal(new TranslationGroupCount(2,2,0,0),Snapshot.Names);
        Assert.Equal(new TranslationGroupCount(2,1,0,1),Snapshot.Interface);
        Assert.Equal(0,Snapshot.Chapters.Total);
        Assert.Empty(Snapshot.RecentChapters);
    }

    [Fact]
    public async Task CancellationWithdrawsTheSingleChapterWithoutMarkingAnyFailure()
    {
        var rows = new[]{Row("Take a seat.",1),Row("Do you hear that?",2)};
        using var cancellation = new CancellationTokenSource();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submit:(_,_,_,progress,token) =>
        {
            progress(1);
            Assert.Equal(new TranslationChapterActivity(1,2,0,1,true),Assert.Single(Snapshot.ActiveChapters));
            var hud = ChapterProgress.Read(_root,Environment.TickCount64)?.Percent;
            progress(2);
            Assert.Equal(new TranslationChapterActivity(1,2,0,2,true),Assert.Single(Snapshot.ActiveChapters));
            Assert.Equal(hud,ChapterProgress.Read(_root,Environment.TickCount64)?.Percent);
            cancellation.Cancel();
            return Task.FromCanceled<IReadOnlyList<string>>(token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _coordinator.EnsureChapterAsync(0,cancellation.Token,live:true));
        Assert.Empty(Snapshot.ActiveChapters);
        Assert.Empty(Snapshot.RecentChapters);
        Assert.Equal(new TranslationGroupCount(1,0,0,0),Snapshot.Chapters);
        Assert.Equal(2,Snapshot.StoryLines.Pending);
    }

    [Fact]
    public async Task RollingReplacementUsesChapterNumberAndRetainsOnlyFiveTerminalRows()
    {
        const int count = OfflineWorkerClient.InitialSlots+1;
        var rows = Enumerable.Range(1,count).Select(i => Row($"The desk holds map {i}.",i,i)).ToArray();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,
            rolling:(initial,_,complete,_,_,_,refill) =>
            {
                Assert.Equal(count-1,initial.Count);
                complete(0,null,"INPUT_LIMIT");
                Assert.NotNull(refill(0));
                Assert.Contains(Snapshot.ActiveChapters,c => c.Chapter == count);
                Assert.DoesNotContain(Snapshot.ActiveChapters,c => c.Chapter == 1);
                for (int slot=1;slot<initial.Count;slot++) complete(slot,null,"OUTPUT_LIMIT");
                complete(0,null,"CHAPTER_LIMIT");
                Assert.Null(refill(0));
                return Task.CompletedTask;
            });
        await _coordinator.RunCatalogGroupsAsync(Enumerable.Range(0,count),[],true,(_,_)=>{},default);
        Assert.Equal(count,Snapshot.Chapters.Failed);
        Assert.Empty(Snapshot.ActiveChapters);
        Assert.Equal(5,Snapshot.RecentChapters.Count);
        Assert.Equal(count,Snapshot.RecentChapters[0].Chapter);
    }

    [Fact]
    public void RuntimeOnlyKeysUseTheirOwnNativeLayerAndRespectConfiguredQuality()
    {
        using var tracker = new TranslationProgressTracker(_cache,"en","zh-CN",
            requiredQuality:TranslationResultQuality.CodexFinal);
        var layer = RenPyNativeLanguageContext.Scope("english","");
        var other = RenPyNativeLanguageContext.Scope("alternate","");
        var row = Row("Open the side gate.",1);
        tracker.Observe(row.Kind,layer,row.Text);
        tracker.Observe(row.Kind,layer,row.Text);
        _cache.Publish("en","zh-CN",row.Kind,layer,row.Text,"打开侧门。",TranslationResultQuality.MachineDraft,true);
        Assert.Equal(1,tracker.Groups(layer).StoryLines.Pending);
        Assert.Equal(0,tracker.Groups(other).StoryLines.Total);
        _cache.Publish("en","zh-CN",row.Kind,layer,row.Text,"把侧门打开。",TranslationResultQuality.CodexFinal,true);
        Assert.Equal(new TranslationGroupCount(1,1,0,0),tracker.Groups(layer).StoryLines);
        Assert.False(tracker.Groups(layer).IsCatalogInitialized);
        tracker.Observe("name", RenPyNativeLanguageContext.Scope("",""),"Nolan");
        Assert.Equal(1,tracker.Groups(RenPyNativeLanguageContext.Scope("","")).Names.Total);
        Assert.Equal(0,tracker.Groups("").Names.Total);
    }

    [Fact]
    public async Task NativeSwitchUsesOnlyCurrentLayerAndAdmitsChaptersOnDemand()
    {
        var first = RenPyNativeLanguageContext.Scope("english","");
        var other = RenPyNativeLanguageContext.Scope("alternate","");
        var line = Row("Come back tomorrow.",1);
        _coordinator.SetNativeSourceLanguageHint("en","english");
        Save(line,"明天再来。",first);
        _coordinator.AttachChapters([line],_root,GameEngineKind.RenPy,
            submitGroup:(inputs,_,complete,_,_,progress) =>
            {
                Assert.Equal(line.Text,Assert.Single(Assert.Single(inputs).Texts));
                Assert.Equal(new TranslationGroupCount(1,0,0,0),Snapshot.Chapters);
                Assert.Single(Snapshot.ActiveChapters);
                progress!(0,1);
                complete(0,["明天回来。"],null);
                return Task.CompletedTask;
            });
        Assert.Equal(new TranslationGroupCount(1,1,1,0),Snapshot.Chapters);
        _coordinator.SetNativeSourceLanguageHint("en","alternate");
        Assert.True(Snapshot.IsCatalogInitialized);
        Assert.Equal(0,Snapshot.Chapters.Total);
        _coordinator.ObserveProgress("ui",other,"Browse blueprints");
        Assert.Equal(1,Snapshot.Interface.Pending);
        await _coordinator.RunCatalogGroupsAsync([0],[],true,(_,_)=>{},default);
        Assert.Equal(new TranslationGroupCount(1,1,0,0),Snapshot.Chapters);
        Assert.Single(Snapshot.RecentChapters);
        _coordinator.SetNativeSourceLanguageHint("en","english");
        Assert.Equal(new TranslationGroupCount(1,1,1,0),Snapshot.Chapters);
        Assert.Empty(Snapshot.RecentChapters);
        Assert.Equal(0,Snapshot.Interface.Total);
    }

    [Fact]
    public void EmptyStaticCatalogStillShowsRuntimeDiscovery()
    {
        _coordinator.AttachChapters([],_root,GameEngineKind.RenPy);
        Assert.True(Snapshot.IsCatalogInitialized);
        Assert.Equal(0,Snapshot.Chapters.Total);
        _coordinator.ObserveProgress("name","","Nolan");
        _coordinator.ObserveProgress("menu","","Return to the yard");
        Assert.Equal(1,Snapshot.Names.Pending);
        Assert.Equal(1,Snapshot.Interface.Pending);
        _cache.Set("en","zh-CN","menu","Return to the yard","返回院子");
        Assert.Equal(new TranslationGroupCount(1,1,0,0),Snapshot.Interface);
    }

    [Fact]
    public async Task SnapshotIsIndependentOfTheCacheLockEvenAfterRegisteringAChapter()
    {
        _coordinator.AttachChapters([Row("The yard is empty.",1)],_root,GameEngineKind.RenPy);
        var gate = typeof(TranslationCache).GetField("_gate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(_cache)!;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocker = Task.Run(() =>
        {
            lock (gate)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
        });
        try
        {
            Assert.True(held.Wait(TimeSpan.FromSeconds(2)));
            var result = await Task.Run(() => Snapshot).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1,result.Chapters.Total);
            Assert.Equal(1,result.StoryLines.Pending);
        }
        finally
        {
            release.Set();
            await blocker;
        }
    }
}
