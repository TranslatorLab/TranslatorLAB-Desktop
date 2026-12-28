using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ChapterLineStatusTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("chapter-status-");
    public void Dispose() => _dir.Delete(true);

    private static CatalogEntry Row(string source, int line, string kind = "dialogue") =>
        new(kind, source, "event:show-text", "data/Map001.json", $"node:{line}");

    [Fact]
    public void RejectedChapterPreservesPublishedLinesAndOnlyMarksItsUnsavedRows()
    {
        var cache = new TranslationCache(Path.Combine(_dir.FullName, "translations.json"));
        var saved = Row("The sun is up.", 1);
        var duplicate = Row("Open the gate.", 2);
        var native = Row("天亮了。", 3);
        var choice = Row("Stay here", 4, "menu");
        var separate = Row("Settings", 5, "ui");
        cache.Set("en", "zh-CN", saved.Kind, saved.Text, "太阳升起了。");
        using var tracker = new TranslationProgressTracker(cache, "en", "zh-CN");
        foreach (var row in new[] { saved, duplicate, native, choice, separate })
            tracker.RegisterGroupRow(row.Kind, "", row.Text, row == native);
        tracker.RegisterChapterRows("", [[duplicate], [saved, duplicate with { Node="node:6" }, native, choice]], default);
        var details = tracker.Details("");
        tracker.BeginChapter("", 1);
        tracker.EndChapter("", 1);
        // Final verification also reports unresolved keys without a row reason.
        foreach (var row in new[] { duplicate, choice, separate })
            tracker.MarkUnresolved(TranslationCache.Key("en", "zh-CN", row.Kind, "", row.Text));

        var failed = Assert.Single(details.ReadChapters(failedOnly:true).Items);
        Assert.Equal(2, failed.Chapter);
        Assert.Equal(TranslationDetailStatus.Failed, failed.Status);
        Assert.Equal(2, failed.CompletedLines);
        var chapter = details.ReadLines(TranslationLineGroup.StoryLines, chapter:2).Items;
        Assert.Equal(new[] { "已载入", "本章未写入", "原文可用", "本章未写入" },
            chapter.Select(UiStrings.DetailLineStatus));
        Assert.Equal("太阳升起了。", chapter[0].Translation);
        Assert.Equal(TranslationDetailStatus.Pending,
            Assert.Single(details.ReadLines(TranslationLineGroup.StoryLines, chapter:1).Items).Status);
        Assert.Equal(TranslationDetailStatus.ChapterNotSaved,
            Assert.Single(details.ReadLines(TranslationLineGroup.StoryLines).Items, row => row.Source == duplicate.Text).Status);
        Assert.Equal(TranslationDetailStatus.ChapterNotSaved,
            Assert.Single(details.ReadLines(TranslationLineGroup.Choices).Items).Status);
        Assert.Equal("翻译失败", UiStrings.DetailLineStatus(Assert.Single(details.ReadLines(TranslationLineGroup.Interface).Items)));

        tracker.BeginChapter("", 1);
        Assert.Equal(TranslationDetailStatus.Active, details.ReadLines(TranslationLineGroup.StoryLines, chapter:2).Items[1].Status);
        tracker.EndChapter("", 1, cancelled:true);
        Assert.Equal(TranslationDetailStatus.ChapterNotSaved,
            details.ReadLines(TranslationLineGroup.StoryLines, chapter:2).Items[1].Status);
        tracker.BeginChapter("", 1);
        cache.Set("en", "zh-CN", duplicate.Kind, duplicate.Text, "打开大门。");
        cache.Set("en", "zh-CN", choice.Kind, choice.Text, "留在这里");
        tracker.EndChapter("", 1);
        Assert.Empty(details.ReadChapters(failedOnly:true).Items);
        Assert.Equal(TranslationDetailStatus.Completed, details.ReadLines(TranslationLineGroup.StoryLines, chapter:2).Items[1].Status);
    }

    [Theory]
    [InlineData("zh-Hans", "本章未写入")]
    [InlineData("zh-Hant", "本章未寫入")]
    [InlineData("en", "Chapter not saved")]
    public void ChapterFailureIsLocalisedWithoutOverridingCorrections(string language, string expected)
    {
        var line = new TranslationLineDetail(1, "dialogue", "Come back.", "", TranslationDetailStatus.ChapterNotSaved);
        Assert.Equal(expected, UiStrings.Translate(UiStrings.DetailLineStatus(line), language));
        Assert.Equal("已校对", UiStrings.DetailLineStatus(line with { IsCorrected=true }));
    }
}
