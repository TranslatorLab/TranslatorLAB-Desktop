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
    public async Task NamesIncludingHistoryThenInterfaceThenOtherThenUnbrokenStory(bool live, bool anchored)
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
            if (role == "story")
                Assert.Equal(new[]{"The train leaves soon.","Wait here"},task.Texts);
            finish(0,task.Texts.Select(x=>x switch
            {
                "Alice"=>"爱丽丝","Mira"=>"米拉","Options"=>"选项","Resume"=>"继续",
                "Wait here"=>"等在这里","The train leaves soon."=>"火车就要开了。",_=>"取包裹。"
            }).ToArray(),null);
            return Task.CompletedTask;
        });
        CatalogSourceAnchor? anchor = null;
        if (anchored)
            Assert.True(new CatalogSourceBatchIndex(rows).TryResolveAnchor(rows[0].Kind,rows[0].Text,null,out anchor));
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default,
            anchor,restrictToPreferredSourceSuffix:anchored,liveSession:live);
        Assert.Equal(new[]{"name","menu","ui","other","story"},phases);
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
}
