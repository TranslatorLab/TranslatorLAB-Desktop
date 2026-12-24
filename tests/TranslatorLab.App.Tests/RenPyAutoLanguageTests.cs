namespace TranslatorLab.App.Tests;

public sealed class RenPyAutoLanguageTests : IDisposable
{
    private readonly string _root=Directory.CreateTempSubdirectory("tlab-auto-").FullName;
    private string Game => Path.Combine(_root,"game");
    public void Dispose() => Directory.Delete(_root,true);

    private void Write(string relative,string body)
    {
        var file=Path.Combine(Game,relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file,body);
    }

    [Fact]
    public void EnglishLayerOverridesJapaneseAndRetainsTheChoices()
    {
        Write("script.rpy","""
            label start:
                "ここにはまだ誰もいない。"
                menu:
                    "出発する":
                        pass
                    "ここで待つ":
                        pass
            """);
        Write("tl/english/script.rpy","""
            translate english start_a:
                "We are the first to arrive here."
            translate english strings:
                old "出発する"
                new "Leave now"
                old "ここで待つ"
                new "Wait here"
            """);
        var plan=RenPyLaunchLanguagePlan.Inspect(Game,"auto");
        Assert.Equal("english",plan.RuntimeSourceLanguage);
        Assert.Equal("en",plan.Selection?.Source);
        var entries=new List<CatalogEntry>();
        new GameTextCatalogScanner(sourceLanguage:"auto").ScanRenPy(_root,Game,entries,default);
        var choices=entries.Where(CatalogChoice.IsChoice).ToArray();
        Assert.Equal(new[]{"Leave now","Wait here"},choices.Select(x=>x.Text));
        Assert.Single(choices.Select(x=>x.ChoiceMenu).Distinct());
        Assert.DoesNotContain(entries,e=>e.Text=="出発する" || e.Text=="Leave now" && e.Kind=="ui");
        Assert.Null(RenPyLaunchLanguagePlan.Inspect(Game,"ja").Layer);
    }

    [Fact]
    public void EnglishBaseWinsOverLocalizedJapanese()
    {
        Write("script.rpy","label start:\n    \"What do you want to do now?\"\n");
        Write("tl/jp/script.rpy","translate jp start_a:\n    \"今日はどこに行くの？\"\n");
        var plan=RenPyAutoLanguage.Inspect(Game,"auto","zh-CN",default);
        Assert.Equal("en",plan.Source);
        Assert.Null(plan.SourceName);
        Assert.Equal("jp",RenPyLaunchLanguagePlan.Inspect(Game,"ja").RuntimeSourceLanguage);
    }

    [Fact]
    public void EmptyEnglishAndManagedOutputsCannotDisplaceJapanese()
    {
        Write("script.rpy","label start:\n    \"日本語で話しましょう。\"\n");
        Write("tl/english/empty.rpy","translate english strings:\n    old \"Empty\"\n    new \"\"\n");
        Write("tl/en/live_translator/generated.rpy","translate en start_a:\n    \"We are all here now.\"\n");
        var plan=RenPyAutoLanguage.Inspect(Game,"auto","zh-CN",default);
        Assert.Equal("ja",plan.Source);
        Assert.Null(plan.SourceName);
    }

    [Fact]
    public void ExistingChineseOriginalIsNotRoundTrippedThroughEnglish()
    {
        Write("script.rpy","label start:\n    \"这是我的新家，你们都来了吗？\"\n    \"我不知道你说的是什么。\"\n");
        Write("tl/en/game.rpy","translate en start_a:\n    \"We are all here now.\"\n");
        var plan=RenPyAutoLanguage.Inspect(Game,"auto","zh-CN",default);
        Assert.Equal("zh",plan.BaseLanguage);
        Assert.Null(plan.Layer);
    }

    [Fact]
    public void RepeatedAndUnicodeIdsDoNotEraseADialogueFileOrBecomeExportableCode()
    {
        Write("script.rpy","label start:\n    \"ここにはまだ誰もいない。\"\n");
        Write("tl/english/story.rpy","""
            translate english scene_a:
                "We have to go now."
            translate english scene_a:
                "You can wait here."
            translate english scène_b:
                "Where are we going?"
            translate english python:
                "This is a program string."
            """);
        var plan=RenPyAutoLanguage.Inspect(Game,"auto","zh-CN",default);
        Assert.Equal("en",plan.Source);
        Assert.Equal(3,plan.Layer!.CatalogEntries.Count);
        Assert.Equal("scène_b",Assert.Single(plan.Layer.DialogueBlocks).Identifier);
        Assert.Empty(plan.Layer.TextOnlyForExport().DialogueBlocks);
        Assert.Throws<InvalidDataException>(()=>RenPySourceLanguageLayer.Load(Game,"en"));
    }

    [Fact]
    public void GenericChineseRequiresMatchingScriptAndRealTargets()
    {
        Write("tl/chinese/menu.rpy","translate chinese strings:\n    old \"Game settings\"\n    new \"這是遊戲設定與說明頁面\"\n");
        Assert.Null(RenPyAutoLanguage.Inspect(Game,"auto","zh-CN",default).TargetName);
        Assert.Equal("chinese",RenPyAutoLanguage.Inspect(Game,"auto","zh-TW",default).TargetName);
        Write("tl/chinese/menu.rpy","# 空白语言文件\ntranslate chinese strings:\n    old \"Game settings\"\n    new \"\"\n");
        Assert.Null(RenPyAutoLanguage.Inspect(Game,"auto","zh-CN",default).TargetName);
    }
}
