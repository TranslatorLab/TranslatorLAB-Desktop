namespace TranslatorLab.App.Tests;

public sealed class CatalogSpeakerTests
{
    [Fact]
    public async Task OnlyVerifiedNameBoxHistoryCanSeedDialogueAndGenericRolesStayInProse()
    {
        var root = Directory.CreateTempSubdirectory("tlab-name-scope-");
        try
        {
            var cache = new TranslationCache(Path.Combine(root.FullName,"translations.json"),
                new RenPyNativeTranslationStore(root.FullName,"en","zh-CN"));
            var settings = new AppSettings { SourceLanguage="en",TargetLanguage="zh-CN",
                PrimaryTranslationEngine="offline",OfflineTranslationModel="hy-mt3",WorkerParallelism=1 };
            await using var coordinator = new TranslationCoordinator(cache,new ResilientTranslationProvider(
                new OfflineTranslationProvider(Path.Combine(root.FullName,"no-runtime"))),settings);
            var rows = new List<CatalogEntry>();
            foreach (var (name,kind,location,translation) in new[]
            {
                ("Nolan","name","renpy-speaker","诺兰"), ("Elise","name","game/say.rpy:12","艾莉丝"),
                ("Fiona","ui","game/say.rpy:12","菲奥娜"), ("Lucas","name","unconfirmed","卢卡斯"),
                ("Men","name","renpy-speaker","男人们"), ("Women","name","renpy-speaker","女人们"),
                ("Angel's Thoughts","name","renpy-speaker","安吉尔的心声")
            })
            {
                rows.Add(new(kind,name,location,"LiveTranslatorData/runtime-misses.tsv","line:"+(rows.Count+1)));
                cache.Set("en","zh-CN","name","",name,translation);
            }
            rows.Add(new("dialogue","Nolan, Elise, Fiona and Lucas. Men, Women and Angel's Thoughts.",
                "label:intro","game/test.rpy","line:12") { StoryChapter=1 });
            var calls = 0;
            coordinator.AttachChapters(rows,root.FullName,GameEngineKind.RenPy,
                submitGroup:(inputs,_,complete,_,_,_) =>
                {
                    calls++;
                    Assert.Equal("[V001], [V002], Fiona and Lucas. Men, Women and Angel's Thoughts.",
                        Assert.Single(Assert.Single(inputs).Texts));
                    complete(0,["[V001]、[V002]、菲奥娜和卢卡斯。男人、女人和安吉尔的想法。"],null);
                    return Task.CompletedTask;
                });
            await coordinator.RunCatalogGroupsAsync([0],[],false,(_,_)=>{},default);
            Assert.Equal(1,calls);
            Assert.Equal(1,coordinator.TranslationGroups.Chapters.Completed);
            Assert.True(cache.TryGet("en","zh-CN","dialogue","",rows[^1].Text,out var text));
            Assert.StartsWith("诺兰、艾莉丝",text);
        }
        finally { root.Delete(recursive:true); }
    }

    [Theory]
    [InlineData("game/cast.rpy","character","line:9",true)]
    [InlineData("game/cast.rpyc","","line:9",true)]
    [InlineData("LiveTranslatorData/runtime-misses.tsv","","line:9",true)]
    [InlineData("www/data/Actors.json","Actors:nickname","$[2].nickname",true)]
    [InlineData("www/data/Map003.json","event:show-text","$.list[5]",true)]
    [InlineData("www/data/CommonEvents.json","event:change-name","$.list[7]",true)]
    [InlineData("www/data/Quests.json","","$[3].name",false)]
    [InlineData(@"data\SKILLS.JSON","","$[2].name",false)]
    [InlineData("data/Enemies.json","Enemies:name","$[4].name",false)]
    [InlineData("","Armors:name","",false)]
    [InlineData("Managed/Assembly-CSharp.dll","Character.Play","Character.Play@IL_01",false)]
    [InlineData("resources.assets","TextAsset:name","PathID:24/m_Name",false)]
    [InlineData("level0","","PathID:3/offset:0x12",false)]
    [InlineData("game/file.rpy","item","line:9",false)]
    public void OnlyTheCatalogRoleChanges(string source, string context, string node, bool speaker)
    {
        var row = new CatalogEntry("name","Rose",context,source,node);
        Assert.Equal(speaker,CatalogSpeaker.IsSpeaker(row));
        Assert.False(CatalogSpeaker.IsSpeaker(row with { Kind="ui" }));
        Assert.Equal("name",row.Kind);
    }
}
