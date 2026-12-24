using System.IO.Compression;
using System.Text;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RenPyLanguageVariantTests : IDisposable
{
    private readonly string _root=Directory.CreateTempSubdirectory("language-variant-").FullName;
    private string Tl(string name)=>Directory.CreateDirectory(Path.Combine(_root,"tl",name)).FullName;
    private string? Detect(string name="chinese")=>RenPyLanguageVariant.Detect(_root,name,default);
    public void Dispose()=>Directory.Delete(_root,recursive:true);

    [Theory]
    [InlineData("是",true)]
    [InlineData("否",true)]
    [InlineData("{color=#333333}是{/color}",true)]
    [InlineData("[中文姓名]",false)]
    [InlineData("Next",false)]
    [InlineData("中文原文",false)]
    [InlineData("",false)]
    public void PresenceRequiresVisibleTranslatedHan(string value,bool expected)
    {
        File.WriteAllText(Path.Combine(Tl("zh"),"file.rpy"),$$"""
            translate zh strings:
                # new "简体中文"
                old "中文原文"
                new "{{value}}"
            """);
        Assert.Null(RenPyLanguageVariant.Detect(_root,"zh",default,out var actual));
        Assert.Equal(expected,actual);
    }

    [Fact]
    public void SingleMenuItemOutsideTheVariantSampleCountsAsChinese()
    {
        var dir=Tl("chinese");
        var filler=string.Concat(Enumerable.Range(0,512).Select(i=>$"    old \"Old {i}\"\n    new \"New {i}\"\n"));
        File.WriteAllText(Path.Combine(dir,"menus.rpy"),
            "translate chinese strings:\n    old \"Yes\"\n    new \"是\"\n"+filler);
        Assert.Null(RenPyLanguageVariant.Detect(_root,"chinese",default,out var found));
        Assert.True(found);
    }

    [Fact]
    public void CompiledTemplateAndSingleVisibleMenuAnswerAreDistinct()
    {
        var path=Path.Combine(Tl("zh"),"example.rpyc");
        foreach(var value in new[]{"这是旧的游戏选项。","[中文姓名]","No","否"})
        {
            Compiled(path,"zh","TranslateString",value);
            Assert.Null(RenPyLanguageVariant.Detect(_root,"zh",default,out var actual));
            Assert.Equal(value=="否",actual);
        }
    }

    [Theory]
    [InlineData("chinese","这边已经准备好了。","zh-CN")]
    [InlineData("Chinese","這邊已經準備好了。","zh-TW")]
    [InlineData("zhCN","請選擇遊戲設定","zh-TW")]
    [InlineData("zh","明天一起去公园吗？",null)]
    [InlineData("zh","明天下午一起去。",null)]
    [InlineData("zh","[选择游戏语言]{font=设置载入.ttf}下一步{/font}",null)]
    [InlineData("zh","駅前の図書館に行こう。",null)]
    public void NameDoesNotOverrideStrongScriptEvidence(string name,string text,string? expected)
    {
        File.WriteAllText(Path.Combine(Tl(name),"file.rpy"),$"""
            translate {name} strings:
                # new "遊戲設定與選項"
                old "请选择游戏设置"
                new "{text}"

            translate another_language other:
                "請選擇遊戲語言"

            translate {name} python:
                caption = "请选择游戏语言"
            """);
        Assert.Equal(expected,Detect(name));
    }

    [Fact]
    public void MixedUntranslatedOrGeneratedFilesAreNotProof()
    {
        var dir=Tl("chinese");
        var source=Path.Combine(dir,"one.rpy");
        File.WriteAllText(source,"""
            translate chinese strings:
                old "请选择游戏设置"
                new "请选择游戏设置"
                old "Please continue"
                new ""
            """);
        File.WriteAllText(Path.Combine(dir,"generated.rpy"),
            "# TranslatorLAB\ntranslate chinese start_d:\n    \"請選擇遊戲選項。\"\n");
        Assert.Null(Detect());
        File.WriteAllText(source,"""
            translate chinese first_scene:
                a "请继续选择游戏设置。"
            translate chinese next_scene:
                a "請繼續選擇遊戲設定。"
            """);
        Assert.Null(Detect());
    }

    [Fact]
    public void DialogueUsesTargetTextWithoutComment()
    {
        File.WriteAllText(Path.Combine(Tl("chinese"),"script.rpy"),"""
            translate chinese start_001:
                # n "请问这里是图书馆吗？"
                n "請問這裡是圖書館嗎？"
            """);
        Assert.Equal("zh-TW",Detect());
        using var stop=new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(()=>RenPyLanguageVariant.Detect(_root,"chinese",stop.Token));
        Assert.Null(Detect("../chinese"));
        Assert.Null(Detect("live_translator_schinese"));
    }

    [Theory]
    [InlineData("TranslateString")]
    [InlineData("TranslateSay")]
    public void OnlyMatchingCompiledTargetIsSampledAndLooseSourceWins(string kind)
    {
        var dir=Tl("chinese");
        Compiled(Path.Combine(dir,"chapter.rpyc"),"chinese",kind,"這裡還有個選擇。");
        Compiled(Path.Combine(dir,"different.rpyc"),"other",kind,"这里还有个选择。");
        Assert.Equal("zh-TW",Detect());
        File.WriteAllText(Path.Combine(dir,"chapter.rpy"),"""
            translate chinese strings:
                old "Choose a route"
                new "请在这里选择路线。"
            """);
        Assert.Equal("zh-CN",Detect());
    }

    private static void Compiled(string path,string name,string kind,string value)
    {
        using var data=File.Create(path);
        using var compressed=new ZLibStream(data,CompressionLevel.Fastest);
        using var writer=new BinaryWriter(compressed,Encoding.UTF8);
        void Str(string s){writer.Write((byte)0x8c);writer.Write(s);}
        writer.Write(new byte[]{0x80,4});
        Str("renpy.ast");Str(kind);writer.Write(new byte[]{0x93,41,0x81,78,125,40});
        Str("language");Str(name);
        Str(kind=="TranslateSay" ? "identifier":"old");Str(kind=="TranslateSay"?"chapter_abc":"这是旧的游戏选项。");
        Str(kind=="TranslateSay" ? "what":"new");Str(value);
        writer.Write(new byte[]{117,0x86,98,46});
    }
}
