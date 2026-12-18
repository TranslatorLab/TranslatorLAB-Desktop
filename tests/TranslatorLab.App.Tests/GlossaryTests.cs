namespace TranslatorLab.App.Tests;

public sealed class GlossaryTests
{
    [Fact]
    public void HintsAreBoundedAndLanguageSpecific()
    {
        var hint=GameGlossary.Hint("auto","zh-CN","Rim job or anal sex?","Alice = 爱丽丝;");
        Assert.Contains("Rim job = 舔肛;",hint);
        Assert.Contains("anal sex = 肛交;",hint);
        Assert.StartsWith("Alice",hint);
        Assert.Empty(GameGlossary.Hint("auto","zh-CN","trimming",""));
        Assert.Empty(GameGlossary.Hint("de","zh-CN","rimjob",""));
        Assert.Empty(GameGlossary.Hint("auto","zh-CN","[rimjob]",""));
        Assert.Equal(380,GameGlossary.Hint("en","zh-CN","rimjob",new string('x',380)).Length);
    }

    [Theory]
    [InlineData("dialogue","{size=+15}Enable rimming content?","{size=+15}启用肛交内容吗？","{size=+15}启用舔肛内容吗？")]
    [InlineData("menu","rimjob","口交","舔肛")]
    [InlineData("name","rimjob","口交","口交")]
    [InlineData("dialogue","rimjob and oral sex","舔肛和口交","舔肛和口交")]
    [InlineData("dialogue","rimjob","肛吻","肛吻")]
    [InlineData("dialogue","rimjob","[口交]","[口交]")]
    [InlineData("menu","anal sex","肛交","肛交")]
    public void OnlyKnownErrors(string kind,string source,string value,string expected)=>
        Assert.Equal(expected,GameGlossary.Correct("en","zh-CN",kind,source,value));

    [Fact]
    public async Task HistoryPreservesHumanEditsAndBacksUpOnlyOnce()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var path=Path.Combine(dir.FullName,"translations.json");
            var cache=new TranslationCache(path);
            foreach(var quality in new[]{TranslationResultQuality.Curated,TranslationResultQuality.CodexFinal})
                Assert.Equal("口交",cache.Publish("en","zh-CN","menu",quality.ToString(),"rimjob","口交",quality,false).Translation);
            cache.Publish("en","zh-CN","dialogue","","rimjob","舔肛",TranslationResultQuality.MachineDraft,false);
            await cache.SaveAsync(default);
            var old=File.ReadAllText(path).Replace("舔肛","口交").Replace(@"\u8214\u809B",@"\u53E3\u4EA4");
            File.WriteAllText(path,old);
            var loaded=new TranslationCache(path);
            Assert.Equal(1,loaded.RepairGlossary("en","zh-CN",default));
            await loaded.SavePendingAsync(default);
            Assert.Equal(0,new TranslationCache(path).RepairGlossary("en","zh-CN",default));
            Assert.Equal(old,File.ReadAllText(Directory.GetFiles(dir.FullName,"*.backup",SearchOption.AllDirectories).Single()));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task RejectUnsignedAndUnsafeDownloads()
    {
        var repo=GitHubFeed.Parse("https://github.com/TranslatorLab/Glossary/");
        Assert.Throws<InvalidDataException>(()=>GitHubFeed.Asset(repo,"../en.json","1.0.0"));
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(()=>GlossaryFeed.Sync("zh-CN",default,dir.FullName,
                (_,_,_)=>Task.FromResult("""{"Payload":"e30=","Signature":"AAAA"}"""u8.ToArray())));
            Assert.Empty(dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }
}
