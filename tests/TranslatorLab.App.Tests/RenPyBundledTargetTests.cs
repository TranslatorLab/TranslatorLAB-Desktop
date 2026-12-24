using System.IO.Compression;
using System.Text;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RenPyBundledTargetTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bundled-target-").FullName;
    private string Game => Path.Combine(_root,"game");
    private readonly TranslationCache _cache;
    private static string Layer(string language = "") => RenPyNativeLanguageContext.Scope(language,"");

    public RenPyBundledTargetTests()
    {
        Directory.CreateDirectory(Game);
        _cache = new TranslationCache(Path.Combine(_root,"translations.json"));
    }
    public void Dispose() => Directory.Delete(_root,true);

    private void Write(string path,string script)
    {
        var file=Path.Combine(Game,path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file,script);
    }
    private int Import(IReadOnlyList<CatalogEntry> rows,RenPySourceLanguageLayer? src = null) =>
        RenPyBundledTarget.Import(Game,"en","zh-CN","schinese",src,rows,_cache,Layer(src?.LanguageName ?? ""),default);

    private string? Read(string kind,string text,string language="") =>
        _cache.TryGet("en","zh-CN",kind,Layer(language),text,out var value) ? value : null;

    private static CatalogEntry Row(string text,int n,string kind="dialogue") =>
        new(kind,text,"label:start","game/story.rpy","line:"+n);

    [Fact]
    public void MatchesVisibleStringCommentAndLocationWithoutPromotingOrOverwriting()
    {
        Write("tl/schinese/base.rpy","""
            # game/story.rpy:1
            translate schinese start_a:
                # n "Hello [player]!"
                n "你好 [player]！"
            translate schinese start_b:
                # "Other scene."
                "其他场景。"
            # game/story.rpy:3
            translate schinese start_c:
                "第三个场景。"
            translate schinese strings:
                old "Travel now"
                new "立即出发"
                old "Leave"
                new "离开"
                old "Notes"
                new "笔记"
                old "Old machine"
                new "机器"
                old "Unseen"
                new "未显示"
            """);
        CatalogEntry[] rows =
        [
            Row("Hello [player]!",1),Row("Other scene.",2),Row("Third scene.",3),
            Row("Travel now",4,"menu"),Row("Leave",5,"ui"),Row("Notes",6,"ui"),Row("Old machine",7,"ui")
        ];
        _cache.Set("en","zh-CN","ui",Layer(),"Notes","用户笔记");
        _cache.Publish("en","zh-CN","ui",Layer(),"Old machine","旧机器",TranslationResultQuality.MachineDraft,false);
        Assert.Equal(5,Import(rows));
        Assert.Equal(0,Import(rows));
        Assert.Equal("你好 [player]！",Read("dialogue","Hello [player]!"));
        Assert.Equal("其他场景。",Read("dialogue","Other scene."));
        Assert.Equal("第三个场景。",Read("dialogue","Third scene."));
        Assert.Equal("立即出发",Read("menu","Travel now"));
        Assert.Null(Read("ui","Travel now"));
        Assert.Null(Read("ui","Unseen"));
        Assert.Equal("用户笔记",Read("ui","Notes"));
        Assert.Equal("旧机器",Read("ui","Old machine"));
        Assert.True(_cache.TryGetEntry("en","zh-CN","ui",Layer(),"Leave",out var stored));
        Assert.Equal(TranslationResultQuality.MachineDraft,stored.Quality);
        Assert.Null(Read("ui","Leave","english"));
    }

    [Fact]
    public void RejectsUntrustedAndAmbiguousRowsButLeavesGoodSiblingsAvailable()
    {
        Write("tl/schinese/mixed.rpy","""
            translate schinese match:
                # n "Not spoken."
                u "不匹配。"
            translate schinese unsafe:
                # n "Don't run."
                $ game_logic()
                n "未执行。"
            translate schinese duplicate:
                # "Identical."
                "重复。"
            # game/story.rpy:1
            translate schinese mismatch:
                # "Wrong location."
                "错位。"
            translate schinese strings:
                old "Blank"
                new ""
                old "Echo"
                new "Echo"
                old "Wrong"
                new "Another sentence"
                old "Pick"
                new "选择"
                old "Unsafe"
                new a_function()
                old "Hello [name]"
                new "你好 [other]"
                old "[a] / [b]"
                new "[b] 和 [a]"
                old "Score %d"
                new "分数"
                old "Level 3"
                new "等级 4"
                old "Active"
                new "生效"
            translate english strings:
                old "Wrong layer"
                new "其他语言"
            """);
        Write("tl/schinese/other.rpy","translate schinese strings:\n    old \"Pick\"\n    new \"挑选\"\n");
        Write("tl/schinese/live_translator/out.rpy","translate schinese strings:\n    old \"Managed\"\n    new \"托管\"\n");
        var rows = new[] { "Blank","Echo","Wrong","Pick","Unsafe","Hello [name]","[a] / [b]","Score %d",
            "Level 3","Active","Wrong layer","Managed" }.Select((s,i)=>Row(s,10+i,"ui"))
            .Concat([Row("Not spoken.",1),Row("Don't run.",2),Row("Identical.",3),Row("Identical.",4),Row("Wrong location.",5)]).ToArray();
        Assert.Equal(1,Import(rows));
        Assert.Equal("生效",Read("ui","Active"));
        Assert.Equal(1,_cache.Count);
    }

    [Fact]
    public void PairsByIdentifierAndOriginalStringAcrossTwoLanguageLayersOnly()
    {
        Write("tl/english/main.rpy","""
            translate english start_a:
                n "The road is clear."
            translate english start_b:
                n "Further ahead."
            translate english strings:
                old "進む"
                new "Continue"
            """);
        Write("tl/schinese/other.rpy","""
            translate schinese start_a:
                n "道路畅通。"
            translate schinese start_b:
                u "更远处。"
            translate schinese strings:
                old "進む"
                new "前进"
            """);
        var src=RenPySourceLanguageLayer.Load(Game,"en")!;
        Assert.Equal(2,Import(src.CatalogEntries,src));
        Assert.Equal("道路畅通。",Read("dialogue","The road is clear.","english"));
        Assert.Null(Read("dialogue","Further ahead.","english"));
        Assert.Equal("前进",Read("ui","Continue","english"));
        Assert.Null(Read("ui","進む","english"));
        Assert.Null(Read("ui","Continue"));
    }

    // Data-only protocol 4 fixtures with the two native translation node types.
    private void Compiled(string file,string language,string kind,string text,string key)
    {
        var path=Path.Combine(Game,"tl",language,file+".rpyc");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var data = File.Create(path);
        using var compressed = new ZLibStream(data,CompressionLevel.Fastest);
        using var writer = new BinaryWriter(compressed,Encoding.UTF8);
        void Str(string value) { writer.Write((byte)0x8c); writer.Write(value); }
        writer.Write(new byte[]{0x80,4});
        Str("renpy.ast");Str(kind);writer.Write(new byte[]{0x93,41,0x81,78,125,40});
        Str("language");Str(language);
        Str(kind=="TranslateSay" ? "identifier" : "old");Str(key);
        Str(kind=="TranslateSay" ? "what" : "new");Str(text);
        writer.Write(new byte[]{117,0x86,98,46});
    }

    [Fact]
    public void CompiledPairsNeedExactLanguageAndOnlyServeWhenThereIsNoSourceFile()
    {
        Write("tl/english/main.rpy","translate english start_a:\n    n \"The road is clear.\"\n");
        var src=RenPySourceLanguageLayer.Load(Game,"en")!;
        Compiled("line","schinese","TranslateSay","道路畅通。","start_a");
        Compiled("labels","schinese","TranslateString","选择","Select a route");
        Compiled("shadow","schinese","TranslateString","过期","Leave now");
        Write("tl/schinese/shadow.rpy","translate schinese strings:\n    old \"Leave now\"\n    new \"立即离开\"\n");
        Compiled("foreign","english","TranslateString","其他语言","Wrong layer");
        File.Move(Path.Combine(Game,"tl/english/foreign.rpyc"),Path.Combine(Game,"tl/schinese/foreign.rpyc"));
        var rows = src.CatalogEntries.Concat([Row("Select a route",8,"menu"),Row("Leave now",9,"ui"),Row("Wrong layer",10,"ui")]).ToArray();
        Assert.Equal(3,Import(rows,src));
        Assert.Equal("选择",Read("menu","Select a route","english"));
        Assert.Equal("立即离开",Read("ui","Leave now","english"));
        Assert.Equal("道路畅通。",Read("dialogue","The road is clear.","english"));
        Assert.Null(Read("ui","Wrong layer","english"));
    }

    [Fact]
    public void ReadsOnlyMatchingIdsInTwoCompiledLayers()
    {
        Compiled("story","english","TranslateSay","We should leave while the roads are clear.","leave_a1");
        Compiled("travel","english","TranslateString","Go to town","町へ行く");
        Compiled("scene","schinese","TranslateSay","路况良好，我们应该出发了。","leave_a1");
        Compiled("extra","schinese","TranslateSay","其他场景。","other");
        Compiled("labels","schinese","TranslateString","前往镇上","町へ行く");
        var source = RenPySourceLanguageLayer.ReadForAuto(Game,"en","english",default);
        Assert.NotNull(source);
        Assert.Equal(2,RenPyBundledTarget.Import(Game,"auto","zh-CN","schinese",source,source.CatalogEntries,
            _cache,Layer("english"),default));
        Assert.True(_cache.TryGet("auto","zh-CN","dialogue",Layer("english"),
            "We should leave while the roads are clear.",out var translated));
        Assert.Equal("路况良好，我们应该出发了。",translated);
        Assert.True(_cache.TryGet("auto","zh-CN","ui",Layer("english"),"Go to town",out var label));
        Assert.Equal("前往镇上",label);
    }

    [Theory]
    [InlineData("繼續遊戲並開啟選單",1)]
    [InlineData("继续游戏并开启菜单",0)]
    [InlineData("好",0)]
    public void GenericChineseCanOnlySupplyTraditionalWithPositiveEvidence(string text,int count)
    {
        Write("tl/chinese/a.rpy",$"translate chinese strings:\n    old \"Continue and open menu\"\n    new \"{text}\"\n");
        var rows=new[]{Row("Continue and open menu",1,"ui")};
        Assert.Equal(count,RenPyBundledTarget.Import(Game,"auto","zh-TW","chinese",null,rows,_cache,Layer(),default));
    }

    [Fact]
    public void CompiledBaseLineAndArchivePathMatchTheSourceCommentButForeignLocationsDoNot()
    {
        Write("tl/schinese/a.rpy","""
            # game/chapter.rpy:5
            translate schinese start_a:
                # "Welcome home."
                "欢迎回来。"
            # game/elsewhere.rpy:9
            translate schinese start_b:
                # "Walk on."
                "继续走。"
            """);
        var rows = new[] {Row("Welcome home.",5) with {Source="game/archive.rpa!chapter.rpyc"},
            Row("Walk on.",9) with {Source="game/archive.rpa!chapter.rpyc"}};
        Assert.Equal(1,Import(rows));
        Assert.Equal("欢迎回来。",Read("dialogue","Welcome home."));
        Assert.Null(Read("dialogue","Walk on."));
    }

    [Fact]
    public void WrongLayerAndCancellationPreventWrites()
    {
        Write("tl/schinese/a.rpy","translate schinese strings:\n    old \"Leave\"\n    new \"离开\"\n");
        var rows=new[]{Row("Leave",1,"ui")};
        Assert.Equal(0,RenPyBundledTarget.Import(Game,"en","zh-CN","schinese",null,rows,_cache,Layer("russian"),default));
        Assert.Equal(0,RenPyBundledTarget.Import(Game,"en","zh-CN",null,null,rows,_cache,Layer(),default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(()=>RenPyBundledTarget.Import(Game,"en","zh-CN","schinese",null,
            rows,_cache,Layer(),cancelled.Token));
        Assert.Equal(0,_cache.Count);
    }
}
