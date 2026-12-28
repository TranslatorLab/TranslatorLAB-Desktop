namespace TranslatorLab.App.Tests;

public sealed class ChapterWholeStyleTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-whole-style-").FullName;
    private readonly AppSettings _settings = new() { SourceLanguage="en", TargetLanguage="zh-CN",
        PrimaryTranslationEngine="offline", OfflineTranslationModel="hy-mt3", WorkerParallelism=1 };
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _coordinator;

    public ChapterWholeStyleTests()
    {
        _cache = new TranslationCache(Path.Combine(_root,"translations.json"),
            new RenPyNativeTranslationStore(_root,"en","zh-CN"));
        _coordinator = Create(_cache);
    }

    private TranslationCoordinator Create(TranslationCache cache) =>
        new(cache,new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(_root,"no-runtime"))),_settings);

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root,recursive:true);
    }

    private static CatalogEntry Row(int n,string text,string kind="dialogue") =>
        new(kind,text,"label:start","game/story.rpy","line:"+n);

    private string? Read(string source) =>
        _cache.TryGet("en","zh-CN","dialogue","",source,out var value) ? value : null;

    private Task Run(CatalogEntry[] rows,Func<OfflineChapterInput,string[]> answer,bool live=false)
    {
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,rolling:
            (inputs,_,complete,_,visible,_,_) =>
            {
                Assert.Equal(live,visible);
                complete(0,answer(Assert.Single(inputs)),null);
                return Task.CompletedTask;
            });
        return _coordinator.RunCatalogGroupsAsync([0],[],live,(_,_)=>{},default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullStylesKeepSeparateCacheIdentitiesNamesAndAdjacentTemplateLinks(bool live)
    {
        _cache.Set("en","zh-CN","name","Alice","爱丽丝");
        const string italic = "{i}Alice is here.{/i}", bold = "{b}Alice is here.{/b}";
        const string underlined = "{u}Everyone is ready.{/u}", plain = "Everyone is ready.";
        CatalogEntry[] rows =
        [
            new("name","Alice","character","game/cast.rpy","line:1"),
            Row(1,italic), Row(2,bold), Row(3,underlined), Row(4,italic),
            Row(5,"Hello [guest]."), Row(6,"Hello [host]."), Row(7,plain)
        ];
        await Run(rows,input =>
        {
            Assert.Equal(new[] { "[V001] is here.","[V002] is here.",plain,"[V003] is here.",
                "Hello [V004].","Hello [V005].",plain },input.Texts);
            Assert.Equal(new[] { 3,5 },input.Known);
            return ["[V001]来了。","[V002]在这里。","大家准备好了。",input.Texts[3],
                "你好 [V004]。",input.Texts[5],"所有人都准备好了。"];
        },live);
        Assert.Equal("{i}爱丽丝来了。{/i}",Read(italic));
        Assert.Equal("{b}爱丽丝在这里。{/b}",Read(bold));
        Assert.Equal("{u}大家准备好了。{/u}",Read(underlined));
        Assert.Equal("所有人都准备好了。",Read(plain));
        Assert.Equal("你好 [guest]。",Read("Hello [guest]."));
        Assert.Equal("你好 [host]。",Read("Hello [host]."));
        Assert.Null(Read("Alice is here."));
    }

    [Theory]
    [InlineData("混入{b}新样式{/b}。")]
    [InlineData("多了一个[guest]。")]
    [InlineData("多了一个[V001]。")]
    [InlineData("伪造__RPT_0000__。")]
    [InlineData("插入%s。")]
    [InlineData("换行\n错误。")]
    [InlineData("换行\u2028错误。")]
    [InlineData("多出的右括号}。")]
    public async Task InventedControlsRejectTheEntireChapter(string damaged)
    {
        var rows = new[] { Row(1,"Wait a moment."),Row(2,"{i}Please come in.{/i}") };
        bool called = false;
        await Run(rows,input =>
        {
            called = true;
            Assert.Equal("Please come in.",input.Texts[1]);
            return ["等一下。",damaged];
        });
        Assert.True(called);
        Assert.Null(Read(rows[0].Text));
        Assert.Null(Read(rows[1].Text));
    }

    [Theory]
    [InlineData("i","I")]
    [InlineData("b","B")]
    [InlineData("u","U")]
    public async Task UppercaseStyleCloserStaysLocalAndRetainsItsSpelling(string start, string end)
    {
        string source = "{" + start + "}I can hear you.{/" + end + "}";
        string ordinary = "{" + start + "}I can hear you.{/" + start + "}";
        await Run([Row(1, source), Row(2, ordinary), Row(3,"We should leave [place].")], input =>
        {
            Assert.Equal(new[] { "I can hear you.", "I can hear you.", "We should leave [V001]." }, input.Texts);
            return ["我听见你了。", "我能听到你。", "我们该离开[V001]了。"];
        });
        Assert.Equal("{" + start + "}我听见你了。{/" + end + "}", Read(source));
        Assert.Equal("{" + start + "}我能听到你。{/" + start + "}", Read(ordinary));
        Assert.Equal("我们该离开[place]了。",Read("We should leave [place]."));
    }

    [Theory]
    [InlineData("{i}Look here.{/B}", "[V001]Look here.[V002]")]
    [InlineData("{I}Look here.{/I}", "[V001]Look here.[V002]")]
    [InlineData("{i}Hello [guest].{/I}", "[V001]Hello [V002].[V003]")]
    [InlineData("{i}Look{/I} here.", "[V001]Look[V002] here.")]
    public async Task OnlyCompleteRecognizedPairsMayOmitUppercaseClosers(string source, string expected)
    {
        bool called = false;
        await Run([Row(1, source)], input =>
        {
            called = true;
            Assert.Equal(expected, Assert.Single(input.Texts));
            return [];
        });
        Assert.True(called);
        Assert.Null(Read(source));
    }

    [Fact]
    public async Task OtherSyntaxAndNonDialogueKeepTheOriginalMarkerOrder()
    {
        CatalogEntry[] rows =
        [
            Row(1,"{i}Look{/i} here."), Row(2,"{b}Hi [guest].{/b}"),
            Row(3,"{i}{b}Listen.{/b}{/i}"), Row(4,"{u}Go\nnow.{/u}"),
            Row(5,"{i}Mismatched.{/b}"),Row(6,"{s}Crossed out.{/s}"),
            Row(7,"{b}Take this road.{/b}","menu"),Row(8,"{i}123...{/i}"),
            Row(9,"{i}Hello こんにちは{/i}"),Row(10,"{b}Hi %s.{/b}")
        ];
        bool called = false;
        await Run(rows,input =>
        {
            called = true;
            Assert.Equal(new[] { "[V001]Look[V002] here.","[V003]Hi [V004].[V005]",
                "[V006][V007]Listen.[V008][V009]","[V010]Go[V011]now.[V012]",
                "[V013]Mismatched.[V014]","[V015]Crossed out.[V016]",
                "[V017]Take this road.[V018]","[V019]123...[V020]",
                "[V021]Hello こんにちは[V022]","[V023]Hi [V024].[V025]" },input.Texts);
            return [];
        });
        Assert.True(called);
    }

    [Fact]
    public async Task ExistingTranslationsRemainUnchangedWhenOtherStyledRowsAreGenerated()
    {
        const string old = "{b}Keep this.{/b}", fresh = "{b}Translate this.{/b}";
        _cache.Set("en","zh-CN","dialogue",old,"{b}用户校订。{/b}");
        await Run([Row(1,old),Row(2,fresh)],input =>
        {
            Assert.Equal(new[]{0},input.Known);
            Assert.Equal(new[]{"Keep this.","Translate this."},input.Texts);
            return ["不应写入的内容。","请翻译此句。"];
        });
        Assert.Equal("{b}用户校订。{/b}",Read(old));
        Assert.Equal("{b}请翻译此句。{/b}",Read(fresh));
    }

    [Theory]
    [InlineData("fr","zh-CN","")]
    [InlineData("en","ja","")]
    [InlineData("auto","zh-CN","ja")]
    public async Task UnrelatedLanguagePairsRetainStyleMarkers(string source,string target,string hint)
    {
        _settings.SourceLanguage = source;
        _settings.TargetLanguage = target;
        _coordinator.SetNativeSourceLanguageHint(hint);
        bool called = false;
        await Run([Row(1,"{i}Walk this way.{/i}")],input =>
        {
            called = true;
            Assert.Equal("[V001]Walk this way.[V002]",Assert.Single(input.Texts));
            return [];
        });
        Assert.True(called);
    }

    [Fact]
    public async Task NonLocalSingleChapterKeepsTheOrderedStyleSlots()
    {
        const string source = "{u}You may enter.{/u}";
        _coordinator.AttachChapters([Row(1,source)],_root,GameEngineKind.RenPy,(lines,_,_,_,_) =>
        {
            Assert.Equal("[V001]You may enter.[V002]",Assert.Single(lines));
            return Task.FromResult<IReadOnlyList<string>>(["[V001]可以进来了。[V002]"]);
        });
        Assert.True(await _coordinator.EnsureChapterAsync(0,default));
        Assert.Equal("{u}可以进来了。{/u}",Read(source));
    }

    [Fact]
    public async Task RpgMakerDialogueDoesNotUseRenPyStyleExtraction()
    {
        var cache = new TranslationCache(Path.Combine(_root,"rpg.json"),repairRpgMakerText:true);
        await using var coordinator = Create(cache);
        var row = new CatalogEntry("dialogue","{i}Walk this way.{/i}","event:show-text",
            "Map001.json","$.events[1].pages[0].list[0].parameters[0]");
        bool called = false;
        coordinator.AttachChapters([row],_root,GameEngineKind.RpgMakerMz,
            submitGroup:(inputs,_,complete,_,_,_) =>
            {
                called = true;
                Assert.Equal("[V001]Walk this way.[V002]",Assert.Single(Assert.Single(inputs).Texts));
                complete(0,null,"CHAPTER_ALIGNMENT");
                return Task.CompletedTask;
            });
        await coordinator.RunCatalogGroupsAsync([0],[],false,(_,_)=>{},default);
        Assert.True(called);
    }
}
