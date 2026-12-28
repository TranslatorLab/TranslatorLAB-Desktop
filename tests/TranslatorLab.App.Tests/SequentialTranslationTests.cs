using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class SequentialTranslationTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-order-").FullName;
    private readonly AppSettings _settings = new() { WorkerParallelism = 1 };
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _coordinator;

    public SequentialTranslationTests()
    {
        _cache = new TranslationCache(Path.Combine(_root, "translations.json"),
            new RenPyNativeTranslationStore(_root, "en", "zh-CN"));
        _coordinator = new TranslationCoordinator(_cache,
            new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(_root, "no-runtime"))), _settings);
    }

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root, recursive:true);
    }

    private static CatalogEntry[] Inventory() =>
    [
        new("dialogue", "The train leaves soon.", "label:station", "game/plot.rpy", "line:1"),
        new("menu", "Wait here", "label:station", "game/plot.rpy", "line:2"),
        new("ui", "Options", "screen:main", "game/screens.rpy", "line:1"),
        new("script", "Collect the parcel.", "tip", "game/hints.rpy", "line:1"),
        new("menu", "Resume", "screen:main", "game/screens.rpy", "line:2"),
        new("name", "Alice", "character", "game/cast.rpy", "line:7"),
        new("name", "Mira", "game/plot.rpy:33", "LiveTranslatorData/runtime-misses.tsv", "miss:1"),
    ];

    private sealed class ContextProbe : ITranslationProvider
    {
        public List<GameTranslationContext> Prompts { get; } = [];
        public string DisplayName => "Offline context probe";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            Prompts.Add(Assert.Single(items).GameContext!);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(items.ToDictionary(item => item.Id, _ => "登上渡轮"));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PendingInterfaceUsesTheCorrectPromptAfterCacheHits(bool restrictToSuffix, bool grouped)
    {
        CatalogEntry[] rows = [
            new("dialogue", "The ferry is here.", "label:dock", "game/dock.rpy", "line:1"),
            new("ui", "Return to port", "screen:route", "game/dock.rpy", "line:2"),
            new("ui", "Board the ferry", "screen:route", "game/dock.rpy", "line:3"),
            new("dialogue", "We are leaving now.", "label:dock", "game/dock.rpy", "line:4"),
            new("dialogue", "The sea is calm.", "label:dock", "game/dock.rpy", "line:5"),
            new("dialogue", "Another place.", "label:other", "game/other.rpy", "line:1")
        ];
        var translations = new[] { "渡轮到了。", "返回港口", "", "我们这就出发。", "海面很平静。", "另一个地方。" };
        for (int i = 0; i < rows.Length; i++)
            if (i != 2) _cache.Set("en", "zh-CN", rows[i].Kind, "", rows[i].Text, translations[i]);
        var index = new CatalogSourceBatchIndex(rows);
        Assert.True(index.TryResolveAnchor("ui", rows[2].Text, null, out var anchor));
        var probe = new ContextProbe();
        _settings.PrimaryTranslationEngine = "offline";
        _settings.OfflineTranslationModel = "hy-mt3";
        await using var individual = new TranslationCoordinator(_cache, probe, _settings);
        var owner = grouped ? _coordinator : individual;
        if (!grouped) owner.AttachChapters(rows, _root, GameEngineKind.RenPy, catalogIndex:index);
        else owner.AttachChapters(rows, _root, GameEngineKind.RenPy, catalogIndex:index,
            submitGroup:(inputs, _, finish, _, _, _) =>
            {
                var request = Assert.Single(inputs);
                Assert.Equal("Board the ferry", Assert.Single(request.Texts));
                probe.Prompts.Add(Assert.Single(request.Contexts!));
                finish(0, ["登上渡轮"], null);
                return Task.CompletedTask;
            });
        await TranslationRuntime.PretranslateProjectAsync(rows, owner, _cache, _settings, null, default,
            anchor, restrictToPreferredSourceSuffix:restrictToSuffix, catalogIndex:index);
        var context = Assert.Single(probe.Prompts);
        Assert.Equal("ui", context.Kind);
        if (grouped)
        {
            Assert.Equal("", context.Previous);
            Assert.Equal("", context.Related);
            return;
        }
        Assert.Equal("The ferry is here.", context.Previous);
        Assert.Equal("We are leaving now.\nThe sea is calm.", context.Following);
        Assert.Equal("Return to port\nBoard the ferry", context.Related);
        Assert.Equal("Board the ferry", context.Utterance);
    }

    [Fact]
    public void DefaultAndOldProfilesEnableOrderingAndAnExplicitChoicePersists()
    {
        var store = new AppSettingsStore(Path.Combine(_root,"settings.json"));
        Assert.True(new AppSettings().SequentialTranslation);
        Assert.True(store.Load().SequentialTranslation);
        File.WriteAllText(store.SettingsPath,"{\"workerParallelism\":1}");
        var settings = store.Load();
        Assert.True(settings.SequentialTranslation);
        settings.SequentialTranslation = false;
        store.Save(settings);
        Assert.False(store.Load().SequentialTranslation);
        settings.SequentialTranslation = true;
        store.Save(settings);
        Assert.True(store.Load().SequentialTranslation);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task NamesIncludingHistoryThenInterfaceChoicesOtherThenUnbrokenStory(bool live, bool anchored)
    {
        var rows = Inventory();
        var phases = new List<string>();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(inputs,_,finish,_,attached,_) =>
        {
            Assert.Equal(live,attached);
            var task = Assert.Single(inputs);
            var role = task.Contexts?[0].Kind ?? "story";
            phases.Add(role);
            if (role == "name")
                Assert.Equal(new[]{"Alice","Mira"},task.Texts.Order(StringComparer.Ordinal));
            if (role == "choice") Assert.Equal("Wait here",Assert.Single(task.Texts));
            if (role == "story")
            {
                Assert.Equal(new[]{"The train leaves soon.","Wait here"},task.Texts);
                Assert.Equal(new[]{1},task.Known);
            }
            finish(0,task.Texts.Select(x=>x switch
            {
                "Alice"=>"爱丽丝","Mira"=>"米拉","Options"=>"选项","Resume"=>"继续",
                "Wait here"=>role=="story" ? "不应覆盖" : "等在这里","The train leaves soon."=>"火车就要开了。",_=>"取包裹。"
            }).ToArray(),null);
            return Task.CompletedTask;
        });
        CatalogSourceAnchor? anchor = null;
        if (anchored)
            Assert.True(new CatalogSourceBatchIndex(rows).TryResolveAnchor(rows[0].Kind,rows[0].Text,null,out anchor));
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default,
            anchor,restrictToPreferredSourceSuffix:anchored,liveSession:live);
        Assert.Equal(new[]{"name","menu","ui","choice","other","story"},phases);
        Assert.True(_cache.TryGet("en","zh-CN","menu","","Wait here",out var choice));
        Assert.Equal("等在这里",choice);
        Assert.Equal(rows.Length,_cache.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneRepairOfOnlyRejectedNamesBeforeMovingOn(bool repaired)
    {
        var rows = Inventory().Where(x=>x.Kind is "name" or "ui").ToArray();
        int calls=0;
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(inputs,_,finish,_,_,_) =>
        {
            var job=Assert.Single(inputs);
            switch (++calls)
            {
                case 1:
                    Assert.Equal(2,job.Texts.Count);
                    finish(0,job.Texts.Select(s=>s=="Mira" ? "" : "爱丽丝").ToArray(),null);
                    break;
                case 2:
                    Assert.Equal("Mira",Assert.Single(job.Texts));
                    finish(0,[repaired ? "米拉" : ""],null);
                    break;
                default:
                    Assert.Equal("Options",Assert.Single(job.Texts));
                    finish(0,["选项"],null);
                    break;
            }
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default);
        Assert.Equal(3,calls);
        Assert.Equal(repaired ? 3 : 2,_cache.Count);
        Assert.Equal(new TranslationGroupCount(2,repaired ? 2 : 1,0,repaired ? 0 : 1),_coordinator.TranslationGroups.Names);
    }

    [Fact]
    public async Task SwitchingAnActiveRollingGroupDrainsSlotsAndReordersOnlyUntouchedRows()
    {
        _settings.SequentialTranslation=false;
        var rows=Enumerable.Range(0,24*33).Select(i=>new CatalogEntry("ui",$"Button {i}","screen:main",
            "game/screens.rpy",$"line:{i+1}")).Append(Inventory()[5]).ToArray();
        var phases=new List<string>();
        var unique=new HashSet<string>(StringComparer.Ordinal);
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,rolling:(inputs,_,finish,_,_,_,refill) =>
        {
            phases.Add(inputs[0].Contexts![0].Kind);
            if (phases.Count==1)
            {
                Assert.Equal(32,inputs.Count);
                _settings.SequentialTranslation=true;
            }
            for (int i=inputs.Count-1;i>=0;i--)
            {
                Assert.All(inputs[i].Texts,s=>Assert.True(unique.Add(s)));
                finish(i,inputs[i].Texts.Select(s=>s=="Alice" ? "爱丽丝" : s.Replace("Button","按钮")).ToArray(),null);
                Assert.Null(refill(i));
            }
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default);
        Assert.Equal(new[]{"ui","name","ui"},phases);
        Assert.Equal(rows.Length,unique.Count);
        Assert.Equal(rows.Length,_cache.Count);
    }

    [Fact]
    public async Task ActorWinsSharedRpgNameKeyAndItemOnlyLabelsKeepTheirNameCacheIdentity()
    {
        CatalogEntry[] rows = [
            new("name","Amber","Items:name","www/data/Items.json","$[1].name"),
            new("name","Sapphire","Items:name","www/data/Items.json","$[2].name"),
            new("name","Amber","event:change-name","www/data/Map001.json","$.events[1].pages[0].list[1]"),
            new("ui","Inventory","screen","www/data/System.json","$.terms.inventory"),
        ];
        var phases = new List<string>();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RpgMakerMv,submitGroup:(inputs,_,finish,_,_,_) =>
        {
            var task=Assert.Single(inputs);
            phases.Add(Assert.Single(task.Contexts!).Kind + "/" + Assert.Single(task.Texts));
            finish(0,[task.Texts[0] switch {"Amber"=>"安柏", "Inventory"=>"背包", _=>"蓝宝石"}],null);
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default);
        Assert.Equal(new[]{"name/Amber","ui/Inventory","other/Sapphire"},phases);
        Assert.Equal(3,_cache.Count);
        Assert.True(_cache.TryGet("en","zh-CN","name","","Sapphire",out _));
        Assert.Equal(new TranslationGroupCount(1,1,0,0),_coordinator.TranslationGroups.Names);
    }

    [Fact]
    public async Task CancellationDoesNotStartAnotherPhaseOrRetry()
    {
        var rows=Inventory();
        using var stop=new CancellationTokenSource();
        int calls=0;
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(inputs,_,finish,token,_,_) =>
        {
            calls++;
            Assert.Equal("name",Assert.Single(inputs).Contexts![0].Kind);
            finish(0,null,"CHAPTER_ALIGNMENT");
            stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>
            TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,stop.Token));
        Assert.Equal(1,calls);
    }

    private static CatalogEntry Choice(int line, int chapter, int menu, string text) =>
        new("menu",text,"label:scene"+chapter,"game/paths.rpy","line:"+line)
        { StoryChapter=chapter, ChoiceMenu=menu, StorySequence=line };

    [Fact]
    public async Task DistinctPromptsStayIntactAndRepeatedKeysKeepEveryPosition()
    {
        var a=Enumerable.Range(1,23).Select(i=>Choice(i+1,1,1,"Take route "+i)).ToArray();
        CatalogEntry[] rows=[
            Choice(1,1,0,"How will we reach the station?") with { Kind="dialogue" },
            ..a,
            Choice(25,2,0,"The return journey.") with { Kind="dialogue" },
            Choice(26,2,25,"Take route 24"),
            Choice(27,2,25,"Take route 1"),
            Choice(28,2,25,"Take route 25")
        ];
        int calls=0;
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(inputs,settings,done,_,_,_) =>
        {
            Assert.Equal(2,inputs.Count);
            if (++calls==1)
            {
                var payload=OfflineWorkerClient.EncodeChapters("test",inputs,settings,false,true);
                Assert.Contains("\"kind\":\"choice\"",payload);
                Assert.All(inputs,x=>Assert.All(x.Contexts!,ctx=>Assert.Equal("choice",ctx.Kind)));
                Assert.Equal(a.Select(x=>x.Text),inputs[0].Texts);
                Assert.Equal(new[]{"Take route 24","Take route 25"},inputs[1].Texts);
                for (int i=1;i>=0;i--) done(i,inputs[i].Texts.Select(x=>x.Replace("Take route ","走路线")).ToArray(),null);
            }
            else
            {
                Assert.All(inputs,x=>Assert.Null(x.Contexts));
                Assert.Equal(rows.Take(24).Select(x=>x.Text),inputs[0].Texts);
                Assert.Equal(rows.Skip(24).Select(x=>x.Text),inputs[1].Texts);
                Assert.Equal(Enumerable.Range(1,23),inputs[0].Known);
                Assert.Equal(new[]{1,2,3},inputs[1].Known);
                done(1,["返程。","忽略","忽略","忽略"],null);
                done(0,["怎么去车站？",..a.Select(_=>"忽略")],null);
            }
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default);
        Assert.Equal(2,calls);
        Assert.Equal(27,_cache.Count);
        Assert.True(_cache.TryGet("en","zh-CN","menu","","Take route 1",out var label));
        Assert.Equal("走路线1",label);
        Assert.Equal(2,_coordinator.TranslationGroups.Chapters.Completed);
    }

    [Fact]
    public async Task ScreenChoicesStaySeparateFromButtonsAndAChoiceOnlyChapterStillSettles()
    {
        CatalogEntry[] rows=[
            new("menu","Choose a seat","screen-choice:seating","game/screens.rpy","line:3"){ StoryChapter=-1 },
            new("menu","Options","screen:main","game/screens.rpy","line:1"),
            new("ui","Controls","screen:main","game/screens.rpy","line:2"),
            Choice(8,1,7,"Keep walking"),
            Choice(9,1,7,"Keep walking")
        ];
        var phases=new List<string>();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(inputs,_,done,_,_,_)=>
        {
            var task=Assert.Single(inputs);
            var role=task.Contexts![0].Kind;
            phases.Add(role);
            if(role=="choice") Assert.Equal(new[]{"Choose a seat","Keep walking"},task.Texts);
            done(0,task.Texts.Select(s=>s switch
            {
                "Options"=>"选项","Controls"=>"控制","Choose a seat"=>"选择座位",_=>"继续走"
            }).ToArray(),null);
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default);
        Assert.Equal(new[]{"menu","ui","choice"},phases);
        Assert.Equal(4,_cache.Count);
        Assert.Equal(1,_coordinator.TranslationGroups.Chapters.Completed);
    }

    [Fact]
    public async Task RetryOnlyMissingOptionsThenKeepUnresolvedInTheirOriginalChapter()
    {
        CatalogEntry[] rows=[
            Choice(1,1,0,"Will you stay?") with { Kind="dialogue" },
            Choice(2,1,1,"Stay with [friend]"),Choice(3,1,1,"Leave at dawn"),Choice(4,1,1,"Wait outside")
        ];
        var calls=0;
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(inputs,_,done,_,_,_) =>
        {
            var task=Assert.Single(inputs);
            switch(++calls)
            {
                case 1:
                    Assert.Equal(new[]{"Stay with [V001]","Leave at dawn","Wait outside"},task.Texts);
                    done(0,["丢了标记","","在外面等"],null);
                    break;
                case 2:
                    Assert.Equal(new[]{"Stay with [V001]","Leave at dawn"},task.Texts);
                    done(0,["陪着[V001]",""],null);
                    break;
                default:
                    Assert.Null(task.Contexts);
                    Assert.Equal(new[]{"Will you stay?","Stay with [V001]","Leave at dawn","Wait outside"},task.Texts);
                    Assert.Equal(new[]{1,3},task.Known);
                    done(0,["你会留下吗？","不复写","黎明时离开","不复写"],null);
                    break;
            }
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default,
            reportFailure:_=>Assert.Fail("Only final unresolved keys are failures."));
        Assert.Equal(3,calls);
        Assert.Equal(4,_cache.Count);
        Assert.True(_cache.TryGet("en","zh-CN","menu","",rows[1].Text,out var corrected));
        Assert.Equal("陪着[friend]",corrected);
    }

    [Fact]
    public async Task DisablingDuringChoiceSubmissionDrainsTheWindowAndLeavesUnsubmittedKeysInTheChapter()
    {
        var slots=OfflineWorkerClient.InitialSlots;
        var rows=Enumerable.Range(0,(slots+1)*24).Select(i=>Choice(i+2,1,1+i/24,"Route "+i)).ToArray();
        var calls=0;
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,rolling:(inputs,_,done,_,_,_,refill)=>
        {
            if (++calls==1)
            {
                Assert.Equal(slots,inputs.Count);
                _settings.SequentialTranslation=false;
                for(int i=slots-1;i>=0;i--)
                {
                    Assert.All(inputs[i].Contexts!,c=>Assert.Equal("choice",c.Kind));
                    done(i,inputs[i].Texts.Select(t=>t.Replace("Route ","路线")).ToArray(),null);
                    Assert.Null(refill(slots));
                }
            }
            else
            {
                var input=Assert.Single(inputs);
                Assert.Null(input.Contexts);
                Assert.Equal(rows.Select(x=>x.Text),input.Texts);
                Assert.Equal(Enumerable.Range(0,slots*24),input.Known);
                done(0,input.Texts.Select(t=>t.Replace("Route ","路径")).ToArray(),null);
            }
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default);
        Assert.Equal(2,calls);
        Assert.Equal(rows.Length,_cache.Count);
    }
}
