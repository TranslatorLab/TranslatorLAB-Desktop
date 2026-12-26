namespace TranslatorLab.App.Tests;

public sealed class UiNameReuseTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-ui-names-").FullName;
    private readonly AppSettings _settings = new() { SourceLanguage="auto", TargetLanguage="zh-CN",
        PrimaryTranslationEngine="offline", OfflineTranslationModel="hy-mt3", WorkerParallelism=1 };
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _coordinator;
    private readonly string _layer;

    public UiNameReuseTests()
    {
        _cache=new TranslationCache(Path.Combine(_root,"translations.json"),
            new RenPyNativeTranslationStore(_root,"auto","zh-CN"));
        _coordinator=new TranslationCoordinator(_cache,new OfflineTranslationProvider(Path.Combine(_root,"no-runtime")),_settings);
        _coordinator.SetNativeSourceLanguageHint("en","english");
        _layer=_coordinator.NativeIdentityContext("ui");
    }

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root,recursive:true);
    }

    private static CatalogEntry Name(string text) => new("name",text,"character","game/cast.rpy","line:2");
    private static CatalogEntry Label(string text) => new("ui",text,"screen:contacts","game/screens.rpy","line:3");
    private void Seed(CatalogEntry row,string value,TranslationResultQuality quality=TranslationResultQuality.MachineDraft,string? layer=null)
        => Assert.True(_cache.Publish("auto","zh-CN",row.Kind,layer??_layer,row.Text,value,quality,true).CandidateAccepted);

    private string? Read(string text) => _cache.TryGet("auto","zh-CN","ui",_layer,text,out var value) ? value:null;

    [Fact]
    public async Task OfflineCachedNamesRepairOldDraftsAndPreserveIndependentEditsWithoutInference()
    {
        var rows=new[]{Name("Nina"),Name("Daniel"),Name("Lucy"),Label("Nina"),Label("DANIEL"),Label("Lucy"),
            Label("{b}{color=#fff}Nina{/color}{/b}")};
        Seed(rows[0],"妮娜",TranslationResultQuality.Curated);
        Seed(rows[1],"丹尼尔");
        Seed(rows[2],"露西");
        Seed(rows[3],"Nina");
        Seed(rows[4],"丹尼");
        Seed(rows[5],"露露",TranslationResultQuality.Curated);
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(_,_,_,_,_,_)=>throw new InvalidOperationException());
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default);
        Assert.Equal("妮娜",Read("Nina"));
        Assert.Equal("丹尼尔",Read("DANIEL"));
        Assert.Equal("露露",Read("Lucy"));
        Assert.Equal("{b}{color=#fff}妮娜{/color}{/b}",Read(rows[6].Text));
        Assert.True(_cache.TryGetEntry("auto","zh-CN","ui",_layer,"Nina",out var value));
        Assert.Equal(TranslationResultQuality.MachineDraft,value.Quality);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NamesPublishedDuringThisOfflinePassResolveUiEvenWhenNamesFinishLast(bool sequential)
    {
        _settings.SequentialTranslation=sequential;
        var rows=new[]{Label("Nina"),Name("Nina"),Label("Hello")};
        var sent=new List<string>();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(jobs,_,complete,_,_,_)=>
        {
            for(int i=0;i<jobs.Count;i++)
            {
                var input=jobs[i];
                var role=input.Contexts![0].Kind;
                sent.AddRange(input.Texts.Select(s=>role+"/"+s));
                complete(i,input.Texts.Select(s=>role=="name" ? "妮娜":s=="Nina" ? "妮那":"你好").ToArray(),null);
            }
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default);
        Assert.Contains("name/Nina",sent);
        Assert.Contains("ui/Hello",sent);
        if (sequential) Assert.DoesNotContain("ui/Nina",sent);
        Assert.Equal("妮娜",Read("Nina"));
        Assert.Equal("你好",Read("Hello"));
    }

    [Fact]
    public async Task PerspectiveLabelsUseKnownSpellingAndLeaveUnrelatedProseForTheModel()
    {
        Seed(Name("Nina"),"妮娜");
        Seed(Name("Daniel"),"丹尼尔");
        var rows=new[]{Name("Daniel"),Name("Nina"),Label("WHAT DANIEL SEES"),
            Label("Nina · what Daniel hears"),Label("Nina, asleep"),Label("Visit Nina")};
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(jobs,_,complete,_,_,_)=>
        {
            var input=Assert.Single(jobs);
            Assert.Equal("Visit Nina",Assert.Single(input.Texts));
            complete(0,["拜访妮娜"],null);
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,_settings,null,default);
        Assert.Equal("丹尼尔所见",Read("WHAT DANIEL SEES"));
        Assert.Equal("妮娜 · 丹尼尔所听到的",Read("Nina · what Daniel hears"));
        Assert.Equal("妮娜，熟睡",Read("Nina, asleep"));
    }

    [Fact]
    public void OnlyExactVerifiedDisplayLabelsCanSupplyStatefulUiNames()
    {
        var spoken=Name("Nina, whispering") with {Context="game/screens.rpy:9",Source="LiveTranslatorData/runtime-misses.tsv"};
        var thought=Name("Nina's thoughts") with {Context="character-display"};
        Seed(spoken,"妮娜，低语");
        Seed(thought,"妮娜的内心独白");
        Seed(Label(spoken.Text),"Nina, 低语");
        Seed(Name("Nina, shouting"),"妮娜，大喊");
        Seed(Name("Tara, whispering"),"塔拉，低语");
        _coordinator.AttachChapters([Name("Nina"),spoken,thought,Name("Tara, whispering"),
            Label(spoken.Text),Label(thought.Text),Label("Nina, shouting"),Label("Tara, whispering")],
            _root,GameEngineKind.RenPy);
        Assert.Equal("妮娜，低语",Read(spoken.Text));
        Assert.Equal("妮娜的内心独白",Read(thought.Text));
        Assert.Null(Read("Nina, shouting"));
        Assert.Null(Read("Tara, whispering"));
    }

    [Fact]
    public async Task VisibleUiReadsUpdatedNameAndWritesActualBridgeKey()
    {
        Seed(Name("Nina"),"妮娜");
        _coordinator.AttachChapters([Name("Nina")],_root,GameEngineKind.RenPy);
        foreach (var expected in new[]{"妮娜","妮娜小姐"})
        {
            var handle=_coordinator.RequestWithState("ui","Nina",priority:TranslationCoordinator.RequestPriority.Live);
            Assert.Equal(TranslationCoordinator.RequestDisposition.CacheHit,handle.Disposition);
            Assert.Equal(expected,await handle.Completion);
            Assert.Equal(expected,Read("Nina"));
            Seed(Name("Nina"),"妮娜小姐",TranslationResultQuality.Curated);
        }
    }

    [Fact]
    public void AmbiguousMissingConflictingAndUnrelatedRowsCannotSeedUi()
    {
        var labels=new[]{"Will","Save","Tara","Chloe","Dora","Nina","Call Tara","[Nina]","{b}Nina{/i}"};
        var entries=labels.Select(Label).Concat(new[]{Name("Will"),Name("Save"),Name("Tara"),
            Name("Chloe") with{Context="character-display"},Name("Nina")}).ToArray();
        foreach (var name in labels.Take(5)) Seed(Name(name),"艾莉");
        Seed(Name("TARA"),"泰拉");
        Seed(Name("Nina"),"妮娜",layer:RenPyNativeLanguageContext.Scope("french",""));
        _coordinator.AttachChapters(entries,_root,GameEngineKind.RenPy);
        Assert.All(labels,s=>Assert.Null(Read(s)));
    }
}