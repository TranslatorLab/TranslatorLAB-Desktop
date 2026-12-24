namespace TranslatorLab.App.Tests;

public class TranslationGroupPresentationTests
{
    private static TranslationGroupsSnapshot Sample => new(
        new(15,15,12,0), new(6,5,1,1), new(0,0,0,0), new(31033,31032,20000,1), new(23,20,19,1),
        [new(22,90,10,58,false), new(21,20,8,11,true)], [new(23,8,5,5,false), new(20,21,21,21,false)], true) { Choices = new(6,3,1,0) };

    [Fact]
    public void SummaryShowsVerifiedIdentityProgressSeparatelyFromChapterCounts()
    {
        var rows = TranslationGroupPresentation.Summary(Sample, "zh-Hans");
        Assert.Equal(new[] { "角色名","菜单与界面","对话选项","剧情章节","章内段落" }, rows.Select(r => r.Label));
        Assert.Equal("15 / 15 个", rows[0].Count);
        Assert.Contains("已载入 12 · 本次新增 3", rows[0].Description);
        Assert.Equal("100%", rows[0].Percent);
        Assert.True(rows[1].Failed);
        Assert.Contains("1 项未完成", rows[1].Detail);
        Assert.Equal("3 / 6 个",rows[2].Count);
        Assert.Equal("20 / 23 章", rows[3].Count);
        Assert.Equal("99.9%", rows[4].Percent);
        Assert.Equal("31,032 / 31,033 行", rows[4].Count);
    }

    [Fact]
    public void UnscannedAndEmptyGroupsHaveNoPercentage()
    {
        var unknown = TranslationGroupPresentation.Summary(TranslationGroupsSnapshot.Empty, "zh-Hans");
        Assert.All(unknown, r => { Assert.Equal("—", r.Percent); Assert.Equal("—", r.Count); });
        var catalog = TranslationGroupsSnapshot.Empty with { IsCatalogInitialized = true, Other = new(8,0,0,0) };
        var fresh = TranslationGroupPresentation.Summary(catalog, "zh-Hans");
        Assert.Equal(6, fresh.Count);
        Assert.Equal("—", fresh[0].Percent);
        Assert.Equal("其他文本", fresh[3].Label);
        Assert.Equal("0%", fresh[3].Percent);
    }

    [Fact]
    public void OnlyActiveChaptersHaveProvisionalProgressAndStoppedViewsDropIt()
    {
        var rows = TranslationGroupPresentation.Chapters(Sample,"zh-Hans",false,false).ToArray();
        Assert.Equal("第 21 章", rows[0].Label);
        Assert.Equal("55%", rows[0].Percent);
        Assert.Contains("当前游戏优先", rows[0].Detail);
        Assert.Contains("已校验 8 行", rows[0].Detail);
        Assert.True(rows[2].Failed);
        Assert.Equal("未完成", rows[2].Detail);
        Assert.Equal("100%", rows[3].Percent);
        var history = TranslationGroupPresentation.Chapters(Sample,"zh-Hans",true,false);
        Assert.Equal(rows.Skip(2), history);
        Assert.All(TranslationGroupPresentation.Chapters(Sample,"zh-Hans",false,true).Take(2),
            r => Assert.Contains("离线已暂停", r.Detail));
    }

    [Theory]
    [InlineData("zh-Hans","角色名","待校验")]
    [InlineData("zh-Hant","角色名稱","待驗證")]
    [InlineData("en","Character names","Awaiting validation")]
    public void FinalGenerationDoesNotClaimCompletionBeforeValidation(string lang, string label, string pending)
    {
        var input = Sample with { ActiveChapters = [new(24,20,3,20,false)], RecentChapters = [] };
        Assert.Equal(label, TranslationGroupPresentation.Summary(input,lang)[0].Label);
        var chapter = Assert.Single(TranslationGroupPresentation.Chapters(input,lang,false,false));
        Assert.Contains(pending, chapter.Detail);
        Assert.NotEqual("100%",chapter.Percent);
        Assert.False(chapter.Failed);
    }
}
