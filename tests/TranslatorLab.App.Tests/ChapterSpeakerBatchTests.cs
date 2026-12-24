namespace TranslatorLab.App.Tests;

public sealed class ChapterSpeakerBatchTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-speakers-").FullName;
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _coordinator;
    private readonly List<OfflineChapterInput[]> _groups = [];
    private readonly List<CatalogEntry> _finished = [];
    private readonly AppSettings _settings = new() { SourceLanguage="en", TargetLanguage="zh-CN", PrimaryTranslationEngine="offline",
        OfflineTranslationModel="hy-mt3", WorkerParallelism=1 };

    public ChapterSpeakerBatchTests()
    {
        _cache = new TranslationCache(Path.Combine(_root,"translations.json"),
            new RenPyNativeTranslationStore(_root,"en","zh-CN"));
        _coordinator = new TranslationCoordinator(_cache,
            new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(_root,"no-runtime"))),
            _settings);
    }

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root,recursive:true);
    }

    private static CatalogEntry Name(string text,int line=1,string context="character") =>
        new("name",text,context,"game/cast.rpy","line:"+line);
    private static CatalogEntry Say(string text,int line=1,string kind="dialogue") =>
        new(kind,text,"label:station","game/station.rpy","line:"+line);

    private string? Read(CatalogEntry entry,string layer="") =>
        _cache.TryGet("en","zh-CN",entry.Kind,layer,entry.Text,out var text) ? text : null;

    private void Seed(CatalogEntry entry,string value,string layer="",
        TranslationResultQuality quality=TranslationResultQuality.MachineDraft) =>
        Assert.True(_cache.Publish("en","zh-CN",entry.Kind,layer,entry.Text,value,quality,true).CandidateAccepted);

    // About-to-be-generated names are passed separately from declarations which
    // already have a cache entry, just as in the offline catalog producer.
    private Task Run(CatalogEntry[] rows,Func<OfflineChapterInput,string[]> answer,bool warm=false,bool live=false)
    {
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,
            submitGroup:(inputs,_,complete,_,visible,_)=>
            {
                Assert.Equal(live,visible);
                _groups.Add(inputs.ToArray());
                for(int i=0;i<inputs.Count;i++) complete(i,answer(inputs[i]),null);
                return Task.CompletedTask;
            });
        var other=rows.Where(e=>e.Kind=="ui" || warm && e.Kind=="name")
            .Select(e=>(e,new GameTranslationContext(Kind:e.Kind)));
        return _coordinator.RunCatalogGroupsAsync([0],other,live,(_,entries)=>
        {
            if(entries!=null) _finished.AddRange(entries);
        },default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneUiThenSpeakersAreWarmedBeforeStory(bool live)
    {
        _settings.SequentialTranslation=false;
        var names=new[]{Name("Alice"),Name("ALICE",2),Name("Lucas",3)};
        var line=Say("Alice told [guest] to call Lucas.");
        var menu=Say("Ask ALICE.",2,"menu");
        var ui=new CatalogEntry("ui","Call Alice","screen:phone","game/phone.rpy","line:8");
        var initial=_cache.Count;
        await Run([..names,line,menu,ui],input=>
        {
            if(input.Contexts==null)
            {
                Assert.Equal(initial+4,_cache.Count);
                Assert.Equal(new[]{"[V001] told [V002] to call [V003].","Ask [V004]."},input.Texts);
                return ["[V001]让[V002]给[V003]打电话。","问问[V004]。"];
            }
            if(input.Contexts[0].Kind=="name")
            {
                Assert.All(input.Contexts,c=>Assert.Equal("name",c.Kind));
                Assert.Equal(new[]{"Alice","Lucas"},input.Texts);
                return ["爱丽丝","卢卡斯"];
            }
            Assert.Equal("Call Alice",Assert.Single(input.Texts));
            return ["打电话给爱丽丝"];
        },warm:true,live:live);
        Assert.Equal(3,_groups.Count);
        Assert.Equal("ui",Assert.Single(_groups[0]).Contexts![0].Kind);
        Assert.Equal("name",Assert.Single(_groups[1]).Contexts![0].Kind);
        Assert.Null(Assert.Single(_groups[2]).Contexts);
        Assert.Equal(new[]{ui,names[0],names[1],names[2]},_finished);
        Assert.Equal("爱丽丝",Read(names[0]));
        Assert.Equal("爱丽丝",Read(names[1]));
        Assert.Equal("卢卡斯",Read(names[2]));
        Assert.Equal("爱丽丝让[guest]给卢卡斯打电话。",Read(line));
        Assert.Equal("问问爱丽丝。",Read(menu));
        Assert.Equal("打电话给爱丽丝",Read(ui));
    }

    [Fact]
    public async Task ScannedDynamicActorsUseOneDeduplicatedNameBatchBeforeStory()
    {
        var rows=new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines("""
            default persistent.main = "Dorian"
            define p = Character("[persistent.main]")
            define sms = Character("[persistent.main] {image=message}")
            define q = Character("[other]")
            label start:
                $ other = renpy.input("Enter name", default="DORIAN")
                p "Welcome to the station."
            """.Split('\n'),"game/actors.rpy","fixture",rows,default);
        await Run(rows.ToArray(),input=>
        {
            if (input.Contexts!=null)
            {
                if (input.Contexts[0].Kind=="ui")
                {
                    Assert.Equal("Enter name",Assert.Single(input.Texts));
                    return ["输入姓名"];
                }
                Assert.Equal("name",Assert.Single(input.Contexts).Kind);
                Assert.Equal("Dorian",Assert.Single(input.Texts));
                return ["多里安"];
            }
            Assert.Equal("Welcome to the station.",Assert.Single(input.Texts));
            Assert.Equal("多里安",Read(Name("Dorian")));
            Assert.Equal("多里安",Read(Name("DORIAN")));
            return ["欢迎来到车站。"];
        },warm:true);
        Assert.Equal(3,_groups.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThoughtsFollowTheSameTranslatedOwnerEvenAcrossBatches(bool live)
    {
        var owner=Name("Mira",24);
        var thought=Name("Mira's thoughts",25,"character-display");
        var initial=Name("V",26);
        var inner=Name("V’s Thoughts",27,"character-display");
        var fillers=Enumerable.Range(1,23).Select(i=>Name("Actor "+i,i)).ToArray();
        await Run([..fillers,owner,thought,initial,inner,Say("We are here.")],input=>
        {
            if(input.Contexts==null) return ["我们到了。"];
            Assert.DoesNotContain(input.Texts,t=>t.EndsWith("thoughts",StringComparison.OrdinalIgnoreCase));
            return input.Texts.Select(s=>s switch { "Mira"=>"米拉", "V"=>"V", _=>"演员"+s[6..] }).ToArray();
        },warm:true,live:live);
        Assert.Equal("米拉的内心独白",Read(thought));
        Assert.Equal("V的内心独白",Read(inner));
        Assert.Single(_finished.Where(x=>x==thought));
        Assert.Single(_finished.Where(x=>x==inner));
    }

    [Fact]
    public async Task PriorManualNameCanSupplyUntranslatedThoughts()
    {
        Seed(Name("Mira"),"美拉",quality:TranslationResultQuality.Curated);
        var thought=Name("Mira's thoughts",context:"character-display");
        await Run([thought,Say("We are here.")],input=>
        {
            Assert.Null(input.Contexts);
            return ["我们到了。"];
        },warm:true);
        Assert.Equal("美拉的内心独白",Read(thought));
    }

    [Fact]
    public async Task CopiedNameIsRejectedWithoutDiscardingValidSibling()
    {
        _settings.SequentialTranslation=true;
        var dad=Name("Dad");
        var good=Name("Mira",2);
        var requests=0;
        await Run([dad,good,Say("At the shop.")],input=>
        {
            if(input.Contexts==null)return ["在商店里。"];
            if(++requests==1)return ["Dad","米拉"];
            Assert.Null(Read(dad));
            Assert.Equal("米拉",Read(good));
            Assert.Equal("Dad",Assert.Single(input.Texts));
            return ["爸爸"];
        },warm:true);
        Assert.Equal(2,requests);
        Assert.Equal("爸爸",Read(dad));
    }

    [Fact]
    public async Task DisplayOnlyAliasesShareANameBatchWithoutBecomingStoryTerms()
    {
        var first=Name("Nolan",context:"character-display");
        var alias=Name("NOLAN",2,"character-display");
        var line=Say("Nolan arrived.");
        await Run([first,alias,line],input=>
        {
            if(input.Contexts!=null)
            {
                Assert.Equal("name",Assert.Single(input.Contexts).Kind);
                Assert.Equal("Nolan",Assert.Single(input.Texts));
                return ["诺兰"];
            }
            Assert.Equal(line.Text,Assert.Single(input.Texts));
            Assert.Empty(input.Terms);
            return ["诺兰到了。"];
        },warm:true);
        Assert.Equal(2,_groups.Count);
        Assert.Equal(new[]{first,alias},_finished);
        Assert.Equal("诺兰",Read(first));
        Assert.Equal("诺兰",Read(alias));
        Assert.Equal("诺兰到了。",Read(line));
    }

    [Fact]
    public async Task CapturingADisplayLabelAtRuntimeDoesNotPromoteItToAProseTerm()
    {
        var first=Name("Nolan",context:"character-display");
        var captured=Name("NOLAN",2,"renpy-speaker") with { Source="LiveTranslatorData/runtime-misses.tsv" };
        var line=Say("Nolan arrived.");
        await Run([captured,first,line],input=>
        {
            if(input.Contexts!=null)
            {
                Assert.Equal("NOLAN",Assert.Single(input.Texts));
                return ["诺兰"];
            }
            Assert.Equal(line.Text,Assert.Single(input.Texts));
            return ["诺兰到了。"];
        },warm:true,live:true);
        Assert.Equal(2,_groups.Count);
        Assert.Equal(new[]{captured,first},_finished);
        Assert.Equal("诺兰",Read(first));
        Assert.Equal("诺兰",Read(captured));
    }

    [Fact]
    public async Task NonReusableNameResultOnlySubmitsTheMissingSpellingAgain()
    {
        var first=Name("Nolan",context:"character-display");
        var alias=Name("NOLAN",2,"character-display");
        var line=Say("The train left.");
        await Run([first,alias,line],input=>
        {
            if(input.Contexts==null) return ["列车开走了。"];
            Assert.Equal("name",Assert.Single(input.Contexts).Kind);
            return Assert.Single(input.Texts)=="Nolan" ? ["诺兰（队长）"] : ["诺兰"];
        },warm:true);
        Assert.Equal(3,_groups.Count);
        Assert.Equal(new[]{first,alias},_finished);
        Assert.Equal("诺兰（队长）",Read(first));
        Assert.Equal("诺兰",Read(alias));
    }

    [Fact]
    public async Task AllSpeakerBatchesFinishBeforeTheFirstChapter()
    {
        var cast=Enumerable.Range(0,25).Select(i=>Name("Actor"+(char)('A'+i),i+1)).ToArray();
        var line=Say("ActorY arrived.");
        await Run([..cast,line],input=>
        {
            if(input.Contexts!=null)
            {
                Assert.All(input.Contexts,c=>Assert.Equal("name",c.Kind));
                return input.Texts.Select(s=>s=="ActorY"?"叶琳":"陈青").ToArray();
            }
            Assert.Equal(cast.Length,_finished.Count);
            Assert.Equal("[V001] arrived.",Assert.Single(input.Texts));
            return ["[V001]到了。"];
        },warm:true);
        Assert.Equal(2,_groups.Count);
        Assert.Equal(new[]{24,1},_groups[0].Select(input=>input.Texts.Count));
        Assert.Equal("叶琳到了。",Read(line));
    }

    [Fact]
    public async Task StandaloneNamesDoNotRewriteLongerWordsOrVariableIdentifiers()
    {
        var name=Name("Alice");
        Seed(name,"爱丽丝");
        var line=Say("Alice saw Alicea, Malice and Alice-Jane with [Alice].");
        await Run([name,line],input=>
        {
            Assert.Equal("[V001] saw Alicea, Malice and Alice-Jane with [V002].",Assert.Single(input.Texts));
            return ["[V001]看见艾丽西亚、马利斯和爱丽丝·简跟[V002]在一起。"];
        });
        Assert.Single(_groups);
        Assert.Equal("爱丽丝看见艾丽西亚、马利斯和爱丽丝·简跟[Alice]在一起。",Read(line));
    }

    [Fact]
    public async Task AdjacentFormattingAndInterpolationKeepTheirOwnOrderedSlots()
    {
        var name=Name("Alice");
        Seed(name,"爱丽丝");
        var line=Say("{i}Alice{/i} waved. [guest]Alice smiled.");
        await Run([name,line],input=>
        {
            Assert.Equal("[V001][V002][V003] waved. [V004][V005] smiled.",Assert.Single(input.Texts));
            return ["[V001][V002][V003]挥了挥手。[V004][V005]笑了。"];
        });
        Assert.Equal("{i}爱丽丝{/i}挥了挥手。[guest]爱丽丝笑了。",Read(line));
    }

    [Fact]
    public async Task OnlyDeclaredUnambiguousUniformChineseNamesAreApplied()
    {
        var rows=new[]{Name("Alice",1,"item"),Name("Will",2),Name("Penny",3),Name("Vera",4),Name("Nolan",5)};
        Seed(rows[0],"爱丽丝");
        Seed(rows[1],"威尔");
        Seed(rows[2],"佩妮");
        Seed(Name("PENNY"),"潘妮",quality:TranslationResultQuality.Curated);
        Seed(rows[3],"Vera",quality:TranslationResultQuality.Curated);
        Seed(rows[4],"诺兰");
        Seed(Name("Derek"),"德里克");
        var line=Say("Alice, Will, Penny, Vera, Derek and Nolan arrived.");
        await Run([..rows,line],input=>
        {
            Assert.Equal("Alice, Will, Penny, Vera, Derek and [V001] arrived.",Assert.Single(input.Texts));
            return ["爱丽丝、威尔、佩妮、薇拉、德里克和[V001]到了。"];
        });
        Assert.Equal("爱丽丝、威尔、佩妮、薇拉、德里克和诺兰到了。",Read(line));
        Assert.Equal("佩妮",Read(rows[2]));
        Assert.Equal("潘妮",Read(Name("PENNY")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherNativeLayersCannotSupplyOrInvalidateTheCurrentSpeaker(bool haveActiveName)
    {
        var active=RenPyNativeLanguageContext.Scope("english","");
        var other=RenPyNativeLanguageContext.Scope("alternate","");
        _coordinator.SetNativeSourceLanguageHint("en","english");
        var name=Name("Alice");
        Seed(name,"艾莉丝",other);
        Seed(name,"阿莉丝");
        if(haveActiveName) Seed(name,"爱丽丝",active);
        var line=Say("Alice arrived.");
        await Run([name,line],input=>
        {
            Assert.Equal(haveActiveName?"[V001] arrived.":line.Text,Assert.Single(input.Texts));
            return [haveActiveName?"[V001]到了。":"艾丽斯到了。"];
        });
        Assert.Equal(haveActiveName?"爱丽丝到了。":"艾丽斯到了。",Read(line,active));
        Assert.Null(Read(line,other));
        Assert.Null(Read(line));
        Assert.Equal("艾莉丝",Read(name,other));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReorderedSlotsOrMidflightCorrectionRejectTheWholeStory(bool correction)
    {
        var name=Name("Alice");
        Seed(name,"爱丽丝");
        var first=Say("The train arrived.");
        var last=Say("[guest] greeted Alice.",2);
        await Run([name,first,last],input=>
        {
            Assert.Equal("[V001] greeted [V002].",input.Texts[1]);
            if(correction) Seed(name,"艾莉丝",quality:TranslationResultQuality.Curated);
            return ["火车到站了。",correction?"[V001]向[V002]问好。":"[V002]向[V001]问好。"];
        });
        Assert.Single(_groups);
        Assert.Null(Read(first));
        Assert.Null(Read(last));
        Assert.Equal(correction?"艾莉丝":"爱丽丝",Read(name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderVariableTemplateCannotOverrideCorrectedOrConflictingNames(bool conflicting)
    {
        var name=Name("Alice");
        Seed(name,"爱丽丝",quality:TranslationResultQuality.Curated);
        if(conflicting) Seed(Name("ALICE"),"艾莉丝");
        var previous=Say("Alice greeted [guest].");
        var current=Say("Alice greeted [friend].",2);
        Seed(previous,"阿莉丝向[guest]问好。");
        await Run([name,previous,current],input=>
        {
            Assert.Equal(new[]{0},input.Known);
            Assert.Equal(conflicting?"Alice greeted [V002].":"[V003] greeted [V004].",input.Texts[1]);
            return [input.Texts[0],conflicting?"艾丽斯向[V002]问好。":"[V003]向[V004]问好。"];
        });
        Assert.Single(_groups);
        Assert.Equal("阿莉丝向[guest]问好。",Read(previous));
        Assert.Equal(conflicting?"艾丽斯向[friend]问好。":"爱丽丝向[friend]问好。",Read(current));
    }

    [Fact]
    public async Task DirectPlayWithoutInventoryWarmsOnlyMissingMentionedDeclarations()
    {
        var name=Name("Alice");
        var cached=Say("Vera waited.",2);
        var line=Say("ALICE and Alice met Lucas and Will at [Nora].");
        Seed(cached,"薇拉等了一会儿。");
        Seed(Name("Lucas"),"卢卡斯");
        await Run([name,Name("ALICE",2),Name("Will",3),Name("Lucas",4),Name("Nora",5),
            Name("Vera",6),Name("Eric",7),line,cached],input=>
        {
            if(input.Contexts!=null)
            {
                Assert.Equal("Alice",Assert.Single(input.Texts));
                Assert.Equal("name",Assert.Single(input.Contexts).Kind);
                return ["爱丽丝"];
            }
            Assert.Equal(new[]{1},input.Known);
            Assert.Equal("[V001] and [V002] met [V003] and Will at [V004].",input.Texts[0]);
            return ["[V001]和[V002]见到了[V003]和威尔，地点是[V004]。",input.Texts[1]];
        },live:true);
        Assert.Equal(2,_groups.Count);
        Assert.Empty(_finished);
        Assert.Equal("爱丽丝和爱丽丝见到了卢卡斯和威尔，地点是[Nora]。",Read(line));
        Assert.Equal("薇拉等了一会儿。",Read(cached));
    }

    [Fact]
    public async Task AnchoredProjectWarmsOutsideDeclarationWithoutTranslatingEarlierChapters()
    {
        _settings.SequentialTranslation=false;
        var old=Say("Vera is leaving.") with { StoryChapter=1 };
        var line=Say("Alice is here.",2) with { StoryChapter=2 };
        var rows=new[]{Name("Vera"),Name("Alice",2),old,line};
        var index=new CatalogSourceBatchIndex(rows);
        Assert.True(index.TryResolveAnchor(line.Kind,line.Text,null,out var anchor));
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(inputs,_,complete,_,live,_)=>
        {
            Assert.True(live);
            _groups.Add(inputs.ToArray());
            var input=Assert.Single(inputs);
            var speaker=input.Contexts!=null;
            Assert.Equal(speaker?"Alice":"[V001] is here.",Assert.Single(input.Texts));
            complete(0,[speaker?"爱丽丝":"[V001]来了。"],null);
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,_coordinator,_cache,
            _settings,null,default,anchor,
            restrictToPreferredSourceSuffix:true,liveSession:true);
        Assert.Equal(2,_groups.Count);
        Assert.Null(Read(old));
        Assert.Null(Read(Name("Vera")));
        Assert.Equal("爱丽丝来了。",Read(line));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedNameIsNotResubmittedWithStoryOrEveryNewRoute(bool explicitInventory)
    {
        _settings.SequentialTranslation=false;
        var first=Say("Alice arrived.") with {StoryChapter=1};
        var second=Say("Alice waved.",2) with {StoryChapter=2};
        await Run([Name("Alice"),first,second],input=>
        {
            if(input.Contexts!=null) return [""];
            var source=Assert.Single(input.Texts);
            Assert.StartsWith("Alice ",source);
            return [source==first.Text?"爱丽丝到了。":"爱丽丝挥了挥手。"];
        },warm:explicitInventory,live:true);
        await _coordinator.RunCatalogGroupsAsync([1],[],true,(_,_)=>{},default);
        Assert.Equal(3,_groups.Count);
        Assert.Single(_groups.SelectMany(group=>group).Where(i=>i.Contexts!=null));
        Assert.Null(Read(Name("Alice")));
        Assert.Equal("爱丽丝挥了挥手。",Read(second));
    }

    [Fact]
    public async Task RejectedOptionalBatchFallsThroughToOriginalProseOnce()
    {
        var line=Say("Alice arrived.");
        var attempts=0;
        await Run([Name("Alice"),line],input=>
        {
            if(input.Contexts!=null)
            {
                Assert.Equal(1,++attempts);
                throw new TranslationProviderException("Mock rejection",false,"BAD_BATCH");
            }
            Assert.Equal(line.Text,Assert.Single(input.Texts));
            return ["爱丽丝到了。"];
        },live:true);
        Assert.Equal(2,_groups.Count);
        Assert.Null(Read(Name("Alice")));
        Assert.Equal("爱丽丝到了。",Read(line));
    }

    [Fact]
    public async Task SingleChapterCancellationReleasesWriterWithoutStartingTheRealProvider()
    {
        var line=Say("Alice arrived.");
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _coordinator.AttachChapters([Name("Alice"),line],_root,GameEngineKind.RenPy,
            submitGroup:(inputs,_,complete,_,_,_)=>
            {
                var input=Assert.Single(inputs);
                if(input.Contexts!=null)
                {
                    Assert.Equal("Alice",Assert.Single(input.Texts));
                    complete(0,["爱丽丝"],null);
                    cancel.Cancel();
                }
                else
                {
                    Assert.Equal("[V001] arrived.",Assert.Single(input.Texts));
                    complete(0,["[V001]到了。"],null);
                }
                return Task.CompletedTask;
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>
            _coordinator.EnsureChapterAsync(0,cancel.Token,live:true));
        Assert.Equal("爱丽丝",Read(Name("Alice")));
        Assert.Null(Read(line));
        using var retry=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _coordinator.RunCatalogGroupsAsync([0],[],true,(_,_)=>{},retry.Token);
        Assert.Equal("爱丽丝到了。",Read(line));
    }

    [Fact]
    public async Task LateRollingSpeakerDrainsOnceThenResumesAtTheDeferredChapter()
    {
        const int count=OfflineWorkerClient.InitialSlots;
        var earlier=Enumerable.Range(1,count).Select(i=>Say($"Train {i} arrived.",i) with {StoryChapter=i}).ToArray();
        var final=Say("Alice arrived.",count+1) with {StoryChapter=count+1};
        var finished=new List<int>();
        _coordinator.AttachChapters([Name("Alice"),..earlier,final],_root,GameEngineKind.RenPy,
            rolling:(inputs,_,complete,_,_,_,refill)=>
            {
                _groups.Add(inputs.ToArray());
                for(int i=0;i<inputs.Count;i++)
                {
                    string source=Assert.Single(inputs[i].Texts);
                    var reply=source switch
                    {
                        "Alice"=>"爱丽丝",
                        "[V001] arrived."=>"[V001]到了。",
                        _=>source.Replace("Train ","列车").Replace(" arrived.","到站了。")
                    };
                    complete(i,[reply],null);
                }
                Assert.Null(refill(0));
                return Task.CompletedTask;
            });
        await _coordinator.RunCatalogGroupsAsync(Enumerable.Range(0,count+1),[],true,(n,_)=>finished.Add(n),default);
        Assert.Equal(new[]{count,1,1},_groups.Select(g=>g.Length));
        Assert.Equal("Alice",Assert.Single(_groups[1][0].Texts));
        Assert.Equal(Enumerable.Range(0,count+1),finished.OrderBy(n=>n));
        Assert.Equal("爱丽丝到了。",Read(final));
    }
}
