using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RpgMakerChapterDraftTests
{
    [Theory]
    [InlineData("We should look for a different passage.", "848", true)]
    [InlineData("Please walk with me.", "００４-", true)]
    [InlineData("They followed the path.", "开始。122走123走124走125结束。", true)]
    [InlineData("One hundred and two", "102", false)]
    [InlineData("Please dial nine one one.", "911", false)]
    [InlineData("Where is room 123?", "123", false)]
    [InlineData("A BC", "123", false)]
    [InlineData("Our destination is ready.", "路线123，可走124。", false)]
    public void NumberOnlyOrRunRequiresVisibleEnglishProse(string source,string translation,bool expected) =>
        Assert.Equal(expected,ChapterRowLeak.IsLeak(source,translation));

    [Fact]
    public void RequireIdenticalNumberAndStrongEvidenceBeforeTreatingNextLineAsCopied()
    {
        const string a="The lighthouse was built more than 350 years ago.";
        const string v="这座位于海岸北端的灯塔修建于350年前，曾经为无数船只指路。";
        const string b="People gather flowers beside rivers during summer.";
        const string w="这座位于海岸北端的灯塔建于350年前，曾为无数船只指路。";
        Assert.True(ChapterRowLeak.CopiedQuantity(b,w,a,v,true));
        Assert.False(ChapterRowLeak.CopiedQuantity(b,w,a,v,false));
        Assert.False(ChapterRowLeak.CopiedQuantity(b,w.Replace("350","351"),a,v,true));
        Assert.False(ChapterRowLeak.CopiedQuantity(b,w,a,v.Replace("350","351"),true));
        Assert.False(ChapterRowLeak.CopiedQuantity(b,"这里有350棵苹果树。",a,v,true));
        Assert.False(ChapterRowLeak.CopiedQuantity("The lighthouse guided many ships during winter.",w,a,v,true));
    }
    [Theory]
    [InlineData(false, false, false, 1)]
    [InlineData(true, false, false, 1)]
    [InlineData(false, true, false, 0)]
    [InlineData(true, false, true, 0)]
    public async Task SameEventPageUsesMenuEvidenceButRetainsTheMenuAndTheManualLine(
        bool isMz,bool otherPage,bool manual,int expected)
    {
        var engine=isMz ? GameEngineKind.RpgMakerMz : GameEngineKind.RpgMakerMv;
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var path=Path.Combine(root.FullName,"translations.json");
            const string a="Wait 180 minutes.",b="Would you like to enter the forest?";
            string Page(int i)=>"$.events[2].pages["+i+"].list";
            CatalogEntry[] rows=[
                new("menu",a,"event:show-choices","data/Map002.json",Page(0)+"[4].parameters[0][0]"),
                new("dialogue",b,"event:show-text","data/Map002.json",Page(otherPage?1:0)+"[12].parameters[0]")];
            string Key(int n)=>TranslationCache.Key("auto","zh-CN",rows[n].Kind,rows[n].Text);
            Dictionary<string,string> entries=new() { [Key(0)]="等待180分钟。", [Key(1)]="等待180分钟。" };
            Dictionary<string,int> qualities=new() { [Key(0)]=0,[Key(1)]=manual?200:0 };
            var data=JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=1,entries,qualities});
            File.WriteAllBytes(path,data);
            var cache=new TranslationCache(path,repairRpgMakerText:true);
            Assert.Equal(expected,cache.QuarantineShiftedDialogue(rows,"auto","zh-CN","",default,engine));
            Assert.Equal(data,File.ReadAllBytes(path));
            await cache.SavePendingAsync(default);
            var restored=new TranslationCache(path,repairRpgMakerText:true);
            Assert.True(restored.TryGet("auto","zh-CN","menu",a,out _));
            Assert.Equal(expected==0,restored.TryGet("auto","zh-CN","dialogue",b,out _));
        }
        finally { root.Delete(true); }
    }
}

