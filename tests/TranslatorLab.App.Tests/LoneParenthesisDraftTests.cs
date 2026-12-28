using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class LoneParenthesisDraftTests
{
    [Theory]
    [InlineData("*steps back* I left my book outside...", " ( ")]
    [InlineData("What is it...?", "（")]
    [InlineData("Pfft... ha-ha.", "(")]
    [InlineData("Hmmm… he-he!", "）")]
    [InlineData("I need to get home before the storm.", ")")]
    [InlineData("Come closer and help me with this.", "）")]
    [InlineData("...Wait is it-.", "(")]
    public void SingleBracketCannotReplaceProse(string source,string value)
    {
        Assert.True(TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",source,value));
        Assert.True(TranslationCache.HasDefiniteDraftError("en","zh-TW","dialogue",source,value));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-TW","menu",source,value));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","es","dialogue",source,value));
        Assert.False(TranslationCache.HasDefiniteDraftError("ja","zh-CN","dialogue",source,value));
    }

    [Theory]
    [InlineData("...", "(")]
    [InlineData("Hit the left parenthesis.", "(")]
    [InlineData("Please press the key now.", "(")]
    [InlineData("Look at the symbol (", "(")]
    [InlineData("No!", "(")]
    [InlineData("ha-ha...", "(")]
    [InlineData("Tick... tock-tock.", "(")]
    [InlineData("Ah ah ah...", "(")]
    [InlineData("We should go home now.", "(...)")]
    [InlineData("We should go home now.", "（我们该回家了。）")]
    [InlineData("We should go home now.", "...")]
    [InlineData("([name])", "(")]
    public void KeepSymbolsAndOrdinaryAsides(string source,string value)
    {
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","dialogue",source,value));
    }

    [Fact]
    public void OnlyTheMachineDraftIsQuarantined()
    {
        var dir=Directory.CreateTempSubdirectory("parens-");
        try
        {
            var layer=RenPyNativeLanguageContext.Scope("","");
            const string a="Are you still waiting outside?", b="Please close the window now.";
            string Key(string text)=>TranslationCache.Key("auto","zh-CN","dialogue",layer,text);
            var entries=new Dictionary<string,string>{ [Key(a)]="(", [Key(b)]="(" };
            var qualities=new Dictionary<string,int>{ [Key(a)]=0,[Key(b)]=200 };
            var raw=JsonSerializer.SerializeToUtf8Bytes(new { version=5, revision=1,entries,qualities });
            var file=Path.Combine(dir.FullName,"translations.json");
            File.WriteAllBytes(file,raw);
            var cache=new TranslationCache(file);
            Assert.Equal(1,cache.RejectedDraftErrorCount);
            Assert.False(cache.CanPublishChapterLine("auto","zh-CN","dialogue",layer,a,"("));
            Assert.False(cache.TryGet("auto","zh-CN","dialogue",layer,a,out _));
            Assert.True(cache.TryGet("auto","zh-CN","dialogue",layer,b,out var edited));
            Assert.Equal("(",edited);
            Assert.Contains(Directory.EnumerateFiles(Path.Combine(dir.FullName,"language-repairs")),
                p => raw.SequenceEqual(File.ReadAllBytes(p)));
        }
        finally { dir.Delete(true); }
    }
}
