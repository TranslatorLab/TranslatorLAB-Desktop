using System.IO.Compression;
using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledSourceTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("compiled-source-").FullName;
    private string Game=>Path.Combine(root,"game");
    public void Dispose()=>Directory.Delete(root,true);

    // Inert RPYC nodes. RPC2 stores plain Say statements in slot 1 and
    // engine-assigned TranslateSay identifiers in slot 2.
    private static byte[] Node(string type,string? language,string text,string key="")
    {
        using var bytes=new MemoryStream();
        using (var stream=new ZLibStream(bytes,CompressionLevel.Fastest,true))
        using (var w=new BinaryWriter(stream,Encoding.UTF8))
        {
            void Str(string s){w.Write((byte)0x8c);w.Write(s);}
            w.Write(new byte[]{0x80,4});
            Str("renpy.ast");Str(type);w.Write(new byte[]{0x93,41,0x81,78,125,40});
            Str("linenumber");w.Write(new byte[]{75,17});
            if (language!=null){Str("language");Str(language);}
            if (type=="TranslateString") {Str("old");Str(key);Str("new");}
            else {if (key!=""){Str("identifier");Str(key);} Str("what");}
            Str(text);
            w.Write(new byte[]{117,0x86,98,46});
        }
        return bytes.ToArray();
    }

    private void Write(string file,byte[] first,byte[]? second=null)
    {
        string path=Path.Combine(Game,file+".rpyc");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (second==null){File.WriteAllBytes(path,first);return;}
        using var writer=new BinaryWriter(File.Create(path));
        writer.Write("RENPY RPC2"u8);
        writer.Write(1);writer.Write(46);writer.Write(first.Length);
        writer.Write(2);writer.Write(46+first.Length);writer.Write(second.Length);
        writer.Write(new byte[12]);writer.Write(first);writer.Write(second);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("auto")]
    public void CompiledSourceJoinsOnlyMatchingBlocksAndRetainsOriginalPositions(string source)
    {
        Write("tl/english/main",Node("TranslateSay","english","We should go home now.","main_1"));
        Write("scene",Node("Say",null,"Chegou a hora."),Node("TranslateSay",null,"Chegou a hora.","main_1"));
        Write("extra/base",Node("TranslateSay",null,"Ainda não.","bonus_1"));
        Write("extra/more",Node("TranslateSay","english","Not yet.","bonus_1"));
        Write("extra/more2",Node("TranslateSay","french","Pas encore.","bonus_1"));
        Write("extra/labels",Node("TranslateString","english","What she sees","O que ela vê"));
        Write("extra/foreign",Node("TranslateString","italian","Cosa vede","O que ela vê"));
        Write("unrelated",Node("Say",null,"Leave me here."),Node("TranslateSay",null,"Other text.","bonus_1"));
        File.WriteAllText(Path.Combine(Game,"screen.rpy"),"screen info():\n    text \"O que ela vê\"\n");
        var plan=RenPyLaunchLanguagePlan.Inspect(Game,source);
        Assert.False(plan.RuntimeOnly);
        Assert.Equal("english",plan.RuntimeSourceLanguage);
        Assert.Empty(plan.Layer!.DialogueBlocks);
        Assert.Throws<InvalidDataException>(()=>RenPySourceLanguageLayer.Load(Game,"en"));
        var rows=new List<CatalogEntry>();
        new GameTextCatalogScanner(sourceLanguage:source,sourceLayer:plan.Layer).ScanRenPy(root,Game,rows,default);
        var story=rows.Where(r=>r.Kind=="dialogue").ToArray();
        Assert.Equal(3,story.Length);
        Assert.Contains(story,r=>r.Source.EndsWith("scene.rpyc") && r.Node=="line:17" && r.Text=="We should go home now.");
        Assert.Contains(story,r=>r.Source.EndsWith("base.rpyc") && r.Text=="Not yet.");
        Assert.Contains(story,r=>r.Text=="Leave me here.");
        Assert.Contains(rows,r=>r.Kind=="ui" && r.Text=="What she sees");
        Assert.DoesNotContain(rows,r=>r.Text is "O que ela vê" or "Chegou a hora." or "Pas encore." or "Cosa vede" or "Ainda não.");
    }

    [Fact]
    public void AWhitespaceVariantCannotDisplaceTheExactChoiceKey()
    {
        Write("tl/english/main",Node("TranslateSay","english","We should go home now.","main_1"));
        Write("tl/english/label",Node("TranslateString","english","Stop here","Parar"));
        Write("tl/english/other",Node("TranslateString","english","Take a break","Parar "));
        File.WriteAllText(Path.Combine(Game,"screen.rpy"),"label test:\n    menu:\n        \"Parar\":\n            pass\n");
        var rows=new List<CatalogEntry>();
        new GameTextCatalogScanner(sourceLanguage:"auto").ScanRenPy(root,Game,rows,default);
        Assert.Contains(rows,r=>r.Kind=="menu" && r.Text=="Stop here");
        Assert.DoesNotContain(rows,r=>r.Kind=="menu" && r.Text=="Take a break");
    }

    [Fact]
    public void BrokenOrUnrelatedCompiledInputCannotAuthorizeOfflineTranslation()
    {
        Write("tl/english/a",[0,1,2,3]);
        Write("tl/english/b",Node("TranslateSay","french","What do we have here?","line_1"));
        Assert.True(RenPyLaunchLanguagePlan.Inspect(Game,"en").RuntimeOnly);
    }

    [Theory]
    [InlineData("{font=demo.ttf}{size=38}{color=#EFEFEF}2{/color}{/size}{/font} comments","{font=demo.ttf}{size=38}{color=#EFEFEF}2{/color}{/size}{/font} 条评论")]
    [InlineData("{{color=#ABC}}${0}{{/color}} tips","{{color=#ABC}}${0}{{/color}} 打赏")]
    [InlineData("10 likes","10 个赞")]
    [InlineData("5 tips",null)]
    [InlineData("She likes",null)]
    [InlineData("How many comments",null)]
    [InlineData("10 tips for travel",null)]
    public void MetricLabelsPreserveStyleAndAmount(string source,string? expected)
    {
        Assert.Equal(expected,RuntimeUiCounter.TranslateMetric(source,"zh-CN"));
        Assert.Null(RuntimeUiCounter.TranslateMetric(source,"ja"));
    }

    [Fact]
    public void LocalizedFieldsRequireOneScopeAndNonemptySiblings()
    {
        Write("tl/english/main",Node("TranslateSay","english","We should go home now.","main_1"));
        Write("panel",Node("Python",null,"card(title_en=\"Winter\", title_pt=\"Inverno\", desc_en=\"One evening in town.\", desc_pt=\"Uma noite na cidade.\")"));
        Write("other",Node("Python",null,"card(desc_pt=\"Outra noite na cidade.\", desc_en=\"\")"));
        var rows=new List<CatalogEntry>();
        new GameTextCatalogScanner(sourceLanguage:"en").ScanRenPy(root,Game,rows,default);
        Assert.Contains(rows,r=>r.Text=="Winter");
        Assert.Contains(rows,r=>r.Text=="One evening in town.");
        Assert.Contains(rows,r=>r.Text=="Outra noite na cidade.");
        Assert.DoesNotContain(rows,r=>r.Text is "Inverno" or "Uma noite na cidade.");
    }

    [Theory]
    [InlineData("WHAT SAM SEES","SAM SEES WHAT",true)]
    [InlineData("O QUE ELA VÊ","ELA VÊ O QUÊ",true)]
    [InlineData("Mira · o que ela ouve","Mira · ela ouve o que",true)]
    [InlineData("What she hears","她听见的声音",false)]
    [InlineData("New York City","New York City",false)]
    [InlineData("F1","F1",false)]
    public void ChineseMenuChecksExcludeMachineEchoes(string source,string translated,bool reject)
    {
        Assert.Equal(reject,TranslationCache.HasDefiniteDraftError("auto","zh-CN","ui",source,translated));
        Assert.Equal(reject,TranslationCache.HasDefiniteDraftError("en","zh-TW","menu",source,translated));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","fr","ui",source,translated));
    }
}
