namespace TranslatorLab.App.Tests;

public sealed class RpgDisplayRetryTests
{
    [Fact]
    public async Task RetryOnlyCopiedDraftsAndLeaveStorageUntouchedUntilSuccess()
    {
        var dir=Directory.CreateTempSubdirectory("display-labels-");
        try
        {
            string path=Path.Combine(dir.FullName,"translations.json");
            var cache=new TranslationCache(path,repairRpgMakerText:true);
            var rows=new[] { ("River Forest","Map001:displayName"), ("Power Slash","Skills:name"),
                ("Ice Crystal","plugin:EventInformation"), ("MP","States:name"),
                ("Keep This","Items:name"), ("Other Screen","Other"), ("Hero","Actors:name") };
            var entries=rows.Select(p=>new CatalogEntry("ui",p.Item1,p.Item2,"test","")).ToArray();
            foreach(var row in entries)
                cache.Publish("auto","zh-CN","ui","",row.Text,row.Text,row.Text=="Keep This"
                    ? TranslationResultQuality.Curated : TranslationResultQuality.MachineDraft,false);
            cache.Publish("auto","zh-CN","name","","Ice Crystal","冰晶",TranslationResultQuality.MachineDraft,false);
            await cache.SavePendingAsync(default);
            var original=File.ReadAllBytes(path);
            cache.IndexRpgDisplays(entries,GameEngineKind.RpgMakerMv,"auto","zh-CN",default);
            for(int i=0;i<rows.Length;++i)
            {
                Assert.Equal(i>=3,cache.TryGetEntry("auto","zh-CN","ui","",rows[i].Item1,out _));
                Assert.Equal(i>=3,cache.TryGet("auto","zh-CN","ui","",rows[i].Item1,out _));
            }
            Assert.True(cache.TryGet("auto","zh-CN","name","","Ice Crystal",out _), "name identity");
            Assert.False(cache.Publish("auto","zh-CN","ui","","Power Slash","Power Slash",
                TranslationResultQuality.MachineDraft,false).CandidateAccepted);
            await cache.SavePendingAsync(default);
            Assert.Equal(original,File.ReadAllBytes(path));
            Assert.True(cache.Publish("auto","zh-CN","ui","","Power Slash","强力斩",
                TranslationResultQuality.MachineDraft,false).CandidateAccepted, "replacement");
            Assert.True(cache.TryGet("auto","zh-CN","ui","","Power Slash",out var result), "newly visible");
            Assert.Equal("强力斩",result);
            cache.IndexRpgDisplays(entries,GameEngineKind.RpgMakerMz,"auto","ja",default);
            Assert.True(cache.TryGet("auto","zh-CN","ui","","River Forest",out _), "language boundary");
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("MATDown (Medium)","zh-CN","魔法攻击降低（中）")]
    [InlineData("M.Defense","zh-TW","魔法防禦")]
    [InlineData("ATK Down (S)","zh-CN","攻击降低（小）")]
    [InlineData("DEFUP (Large)","zh-CN","防御提升（大）")]
    [InlineData("Attack the castle","zh-CN",null)]
    [InlineData("M.Attack","fr",null)]
    public void ScopeEngineParameters(string source,string language,string? expected) =>
        Assert.Equal(expected,TranslationCoordinator.RpgStatLabel(source,language));
}
