using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RenPyBaseLanguageProbeTests
{
    [Theory]
    [InlineData("We will be there when you arrive.", "en")]
    [InlineData("どこへ行くのですか？", "ja")]
    [InlineData("明天你打算和我一起去吗？", "zh")]
    [InlineData("你準備好了嗎？", "zh")]
    [InlineData("Куда ты собираешься идти?", "ru")]
    [InlineData("어디로 가고 있나요?", "ko")]
    [InlineData("Mañana iremos a la estación.", "auto")]
    [InlineData("Nous partirons demain matin.", "auto")]
    [InlineData("東京駅東口", "auto")]
    [InlineData("OK", "auto")]
    [InlineData("[we] [will] [you] {font=how_what.ttf}...{/font}", "auto")]
    [InlineData("{color=#fff}[your_name]{/color} また明日会いましょう。", "ja")]
    public void VisibleStoryEvidenceOnly(string line,string expected)
    {
        Assert.Equal(expected,RenPyBaseLanguageProbe.Detect([line],default));
    }

    [Fact]
    public void FrequentNamesAndAShortEnglishIntroductionCannotOverrideTheMainLanguage()
    {
        string[] scenes=["駅前広場", "次は何をしましょうか。", "東京駅", "もうすぐ電車が来ます。", "ここで待ってください。"];
        var lines=Enumerable.Repeat("I think we need this.",20).Concat(scenes).ToArray();
        Assert.Equal("ja",RenPyBaseLanguageProbe.Detect(lines,default));
        Assert.Equal("auto",RenPyBaseLanguageProbe.Detect(["Welcome home.", "Do you want to go?", "Sí, quiero ir.",
            "Estoy muy cansada.", "Necesito dormir.", "Hasta mañana."],default));
    }

    [Fact]
    public void IgnoresNativeTranslationTreesMenuLabelsCommonAndPython()
    {
        var root=Directory.CreateTempSubdirectory("language-story-").FullName;
        try
        {
            var game=Directory.CreateDirectory(Path.Combine(root,"game")).FullName;
            var tl=Directory.CreateDirectory(Path.Combine(game,"tl","english")).FullName;
            var fake=string.Join("\n",Enumerable.Range(1,30).Select(i=>$"    \"This is the English sample {i}.\""));
            File.WriteAllText(Path.Combine(tl,"script.rpy"),"label foreign:\n"+fake);
            File.WriteAllText(Path.Combine(game,"common.rpy"),"label common:\n"+fake);
            var sentinel=Path.Combine(root,"never-created.txt");
            File.WriteAllText(Path.Combine(game,"script.rpy"),
                "init python:\n    open(r'"+sentinel+"','w')\n"+
                "screen settings():\n    text \"What do you want to do?\"\n"+
                "label start:\n    \"こんにちは、今日は良い天気ですね。\"\n"+
                "    \"あとでまた会いましょう。\"\n    menu:\n        \"Are you ready to go?\":\n            pass\n");
            Assert.Equal("ja",RenPyBaseLanguageProbe.Read(game,default));
            Assert.False(File.Exists(sentinel));
            using var cancellation=new CancellationTokenSource();
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(()=>RenPyBaseLanguageProbe.Read(game,cancellation.Token));
        }
        finally {Directory.Delete(root,true);}
    }

    [Fact]
    public void NoBodyDialogueLeavesTheBaseUncertain()
    {
        var root=Directory.CreateTempSubdirectory("language-unknown-").FullName;
        try
        {
            Assert.Equal("auto",RenPyBaseLanguageProbe.Read(root,default));
            File.WriteAllText(Path.Combine(root,"menu.rpy"),"screen options():\n    text \"What would you like to see?\"\n");
            Assert.Equal("auto",RenPyBaseLanguageProbe.Read(root,default));
        }
        finally {Directory.Delete(root,true);}
    }
}
