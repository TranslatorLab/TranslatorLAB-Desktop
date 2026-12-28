using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class MissingProseTests
{
    private const string Heading = "{i}{color=#33Aa55}Morning report:{/i}{/color}";
    private const string Lost = "{i}{color=#33Aa55}早间报告：{/i}{/color}";
    private const string Body = " The missing train finally arrived.";
    private const string Prose = "We searched the empty station for hours before the manager unlocked a hidden cupboard. " +
                                 "Then we finally found the missing suitcase behind the wooden shelves.";

    [Theory]
    [InlineData(Heading + Body, Lost)]
    [InlineData(Heading + Body, "{i}{color=#33Aa55}东站，值班室：{/i}{/color}  ")]
    [InlineData("{b}{color=#aa0000}Radio check:{/b}{/color} Have the passengers arrived?",
        "{b}{color=#aa0000}无线电:{/b}{/color}")]
    [InlineData(Prose, "找到了。")]
    [InlineData(Prose, "等下，到了！")]
    [InlineData(Prose, " 等 一　等 ")]
    public void RejectsDraftsOnlyInSupportedDialogue(string source,string value)
    {
        Assert.True(TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",source,value));
        Assert.True(TranslationCache.HasDefiniteDraftError("en","zh-TW","dialogue",source,value));
        foreach (string kind in new[]{"menu","ui","text","script","description","name"})
            Assert.False(TranslationCache.HasDefiniteDraftError("auto","zh-CN",kind,source,value));
        Assert.False(TranslationCache.HasDefiniteDraftError("fr","zh-CN","dialogue",source,value));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","ja","dialogue",source,value));
    }

    [Theory]
    [InlineData(Heading + Body, Lost + "到了。")]
    [InlineData(Heading + Body, Lost + "……")]
    [InlineData(Heading + Body, "{i}{color=#33Aa55}{/i}{/color}列车终于进站了。")]
    [InlineData(Heading + Body, "{i}{color=#33Aa55}早间报告：列车进站了。{/i}{/color}")]
    [InlineData(Heading + Body, "{i}{color=#33Aa55}列车终于进站了。{/i}{/color}")]
    [InlineData(Heading + Body, "{i}{color=#336655}早间报告：{/i}{/color}")]
    [InlineData(Heading + Body, "{i}{color=#33Aa55}早间报告：{/color}{/i}")]
    [InlineData(Heading + " Yes!", Lost)]
    [InlineData(Heading + " ...", Lost)]
    [InlineData(Heading + " Boom boom boom boom boom!", Lost)]
    [InlineData(Heading + " The next train leaves [station] soon.", Lost)]
    [InlineData(Heading + " The next train {i}finally{/i} arrived.", Lost)]
    [InlineData("{i}{color=#33Aa55}News:{/i}{/color}" + Body, Lost)]
    [InlineData("Note " + Heading + Body, Lost)]
    [InlineData(Prose, "到了")]
    [InlineData(Prose, "等到下午才找到。")]
    [InlineData(Prose, "局长：到了")]
    [InlineData(Prose, "找到了[case]。")]
    [InlineData(Prose, "报告——收到")]
    [InlineData(Prose, "找到了……")]
    [InlineData(Prose + " This is a song with lyrics.", "找到了。")]
    [InlineData(Prose + " Use the keyboard.", "找到了。")]
    [InlineData(Prose + " We saw Oliver again.", "找到了。")]
    [InlineData(Prose + " We used [code].", "找到了。")]
    [InlineData(Prose + " We were in the U.S. again.", "找到了。")]
    [InlineData("We searched until sunset. Then we left.", "回家吧。")]
    public void LeavesPartialTextAndUncertainFormattingAlone(string source,string target) =>
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",source,target));

    [Fact]
    public void OneSentenceOrRepeatedWordsDoNotEstablishMissingProse()
    {
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",
            Prose.Replace(". Then",", then"),"找到了。"));
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",
            string.Concat(Enumerable.Repeat("We looked everywhere for that suitcase. ",5)).Trim(),"找到了。"));
    }

    [Theory]
    [InlineData(Heading + Body,Lost)]
    [InlineData(Prose,"找到了。")]
    public async Task PreservesOriginalCopyAndCuratedValuesAndRefusesBadWrites(string source,string result)
    {
        var temp = Directory.CreateTempSubdirectory("missing-prose-");
        try
        {
            string Key(string ctx) => TranslationCache.Key("auto","zh-CN","dialogue",ctx,source);
            string path=Path.Combine(temp.FullName,"translations.json");
            var entries=new[]{"draft","reviewed","curated","unknown"}.ToDictionary(Key,_=>result);
            var qualities=new Dictionary<string,int> { [Key("draft")]=0,[Key("reviewed")]=100,[Key("curated")]=200 };
            var original=JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=1,entries,qualities});
            File.WriteAllBytes(path,original);
            var cache=new TranslationCache(path);
            Assert.Equal(1,cache.RejectedDraftErrorCount);
            Assert.Equal(original,File.ReadAllBytes(path));
            var backup=Assert.Single(Directory.GetFiles(Path.Combine(temp.FullName,"language-repairs")));
            Assert.Equal(original,File.ReadAllBytes(backup));
            Assert.False(cache.CanPublishChapterLine("auto","zh-CN","dialogue","draft",source,result));
            Assert.False(cache.Publish("auto","zh-CN","dialogue","draft",source,result,
                TranslationResultQuality.MachineDraft,true).CandidateAccepted);
            Assert.True(cache.Publish("auto","zh-CN","dialogue","hand",source,result,
                TranslationResultQuality.Curated,true).CandidateAccepted);
            await cache.SavePendingAsync(default);
            var loaded=new TranslationCache(path);
            Assert.Equal(0,loaded.RejectedDraftErrorCount);
            Assert.False(loaded.TryGet("auto","zh-CN","dialogue","draft",source,out _));
            foreach (string ctx in new[]{"reviewed","curated","unknown","hand"})
            {
                Assert.True(loaded.TryGet("auto","zh-CN","dialogue",ctx,source,out var actual));
                Assert.Equal(result,actual);
            }
        }
        finally { temp.Delete(true); }
    }
}
