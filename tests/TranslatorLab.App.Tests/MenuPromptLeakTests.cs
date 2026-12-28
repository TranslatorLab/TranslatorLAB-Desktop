using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class MenuPromptLeakTests
{
    private const string Choice = "Wait for the next train.";
    private const string Label = "（保留编号、竖线和代号：001）";
    private const string Echo = "等下一班车。" + Label + " （译文：等下一班车。）";

    [Theory]
    [InlineData(Echo)]
    [InlineData("等下一班车。（呼应提问：肯定） （保留编号、竖线和代号：(002)")]
    [InlineData("等下一班車。(保留編號，豎線和括號內代號：０１２)（簡潔自然：是）")]
    public void NumberInstructionAndAnotherPromptHeadingDoNotBelongInAChoice(string translation)
    {
        Assert.True(TranslationCache.HasInstructionEcho(Choice,translation));
        Assert.True(TranslationCache.HasDefiniteDraftError("auto","zh-CN","menu",Choice,translation));
        Assert.True(TranslationCache.HasDefiniteDraftError("en","zh-TW","menu",Choice,translation));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","fr","menu",Choice,translation));
    }

    [Theory]
    [InlineData(Choice,"等候（译文：001）")]
    [InlineData(Choice,Label)]
    [InlineData(Choice,"（保留编号、竖线和代号：1999）（译文：下一班车）")]
    [InlineData("Translate the heading.",Echo)]
    [InlineData("Wait " + Label,Echo)]
    [InlineData("列车什么时候到",Echo)]
    public void KeepOrdinaryNumbersLabelsAndAuthoredInstructions(string source,string target) =>
        Assert.False(TranslationCache.HasInstructionEcho(source,target));

    [Fact]
    public void QuarantineOnlyMachineMenuAndRetainBackup()
    {
        var dir=Directory.CreateTempSubdirectory("tlab-menu-prompt-");
        try
        {
            var file=Path.Combine(dir.FullName,"translations.json");
            var layer=RenPyNativeLanguageContext.Scope("","");
            string Key(string text)=>TranslationCache.Key("auto","zh-CN","menu",layer,text);
            const string other="Take another train.";
            var entries=new Dictionary<string,string>{{Key(Choice),Echo},{Key(other),Echo}};
            var qualities=new Dictionary<string,int>{{Key(Choice),0},{Key(other),200}};
            var data=JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=13,entries,qualities});
            File.WriteAllBytes(file,data);
            var cache=new TranslationCache(file);
            Assert.False(cache.TryGet("auto","zh-CN","menu",layer,Choice,out _));
            Assert.True(cache.TryGet("auto","zh-CN","menu",layer,other,out var text));
            Assert.Equal(Echo,text);
            Assert.Contains(Directory.EnumerateFiles(dir.FullName,"*.backup",SearchOption.AllDirectories),
                name=>File.ReadAllBytes(name).SequenceEqual(data));
        }
        finally {dir.Delete(true);}
    }
}
