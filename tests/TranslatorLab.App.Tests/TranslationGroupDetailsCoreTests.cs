using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class TranslationGroupDetailsCoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-details-").FullName;
    private readonly TranslationCache _cache;
    private static CatalogEntry Say(string text, int n) =>
        new("dialogue",text,"label:station","game/story.rpy","line:"+n);

    public TranslationGroupDetailsCoreTests() => _cache = new TranslationCache(Path.Combine(_root,"translations.json"));
    public void Dispose() => Directory.Delete(_root,true);

    private TranslationProgressTracker Open(IReadOnlyList<IReadOnlyList<CatalogEntry>> chapters,
        string layer = "", TranslationCache? cache = null, string target = "zh-CN")
    {
        var tracker = new TranslationProgressTracker(cache ?? _cache,"en",target);
        foreach (var row in chapters.SelectMany(c => c))
            tracker.RegisterGroupRow(row.Kind,layer,row.Text,row.Text=="原文已是中文。");
        tracker.RegisterChapterRows(layer,chapters,default);
        return tracker;
    }

    [Fact]
    public void UniqueGroupsKeepAllChapterOccurrencesAndHistoricalValues()
    {
        var first = Say("The train has arrived.",1);
        var menu = Say("Open the gate.",2) with { Kind="menu" };
        var repeat = Say(first.Text,3);
        var native = Say("原文已是中文。",4);
        _cache.Set("en","zh-CN","dialogue",first.Text,"列车到站了。");
        TranslationGroupDetails history;
        using (var tracker = Open([[first,menu,repeat,native]]))
        {
            history = tracker.Details("");
            Assert.Same(history,tracker.Details(""));
            Assert.Equal(2,history.ReadLines(TranslationLineGroup.StoryLines).Total);
            Assert.Equal(menu.Text,Assert.Single(history.ReadLines(TranslationLineGroup.Choices).Items).Source);
            Assert.Equal(0,history.ReadLines(TranslationLineGroup.Interface).Total);
            var before = history.ReadLines(TranslationLineGroup.StoryLines,chapter:1);
            Assert.Equal(4,before.Total);
            Assert.Equal(new[]{1,2,3,4},before.Items.Select(l => l.Position));
            Assert.Equal(before.Items[0].Source,before.Items[2].Source);
            Assert.Equal(TranslationDetailStatus.Cached,before.Items[0].Status);
            Assert.Equal("列车到站了。",before.Items[2].Translation);
            Assert.Equal(TranslationDetailStatus.Native,before.Items[3].Status);
            Assert.Equal(native.Text,before.Items[3].Translation);
            Assert.Equal("",before.Items[1].Translation);
            tracker.BeginChapter("",0,true);
            Assert.Equal(TranslationDetailStatus.Active,history.ReadChapters().Items[0].Status);
            Assert.Equal(TranslationDetailStatus.Active,history.ReadLines(TranslationLineGroup.StoryLines,chapter:1).Items[1].Status);
            _cache.Set("en","zh-CN","menu",menu.Text,"开门。");
            tracker.EndChapter("",0);
            Assert.Equal(TranslationDetailStatus.Completed,history.ReadChapters().Items[0].Status);
            Assert.Equal(TranslationDetailStatus.Pending,before.Items[1].Status);
            Assert.True(history.EstimatedBytes > 0);
            Assert.DoesNotContain("The train",JsonSerializer.Serialize(before));
            Assert.DoesNotContain(first.Text,before.Items[0].ToString());
        }
        _cache.Remove("en","zh-CN","menu","",menu.Text);
        var stopped = history.ReadLines(TranslationLineGroup.StoryLines,offset:1,limit:1,chapter:1);
        Assert.Equal("开门。",Assert.Single(stopped.Items).Translation);
        Assert.Equal(4,history.ReadChapters().Items[0].CompletedLines);
    }

    [Fact]
    public async Task PagesStayBoundedAndReflectPublicationWithoutCreatingNameAliases()
    {
        _cache.Set("en","zh-CN","name","Nolan","诺兰");
        using var tracker = Open([]);
        tracker.RegisterGroupRow("name","","NOLAN",false);
        var details = tracker.Details("");
        int initial = _cache.Count;
        Assert.Equal("",details.ReadLines(TranslationLineGroup.Names).Items[0].Translation);
        Assert.Equal(initial,_cache.Count);
        for (int i=0;i<260;i++) tracker.Observe("ui","",$"Station {i}");
        Assert.Equal(200,details.ReadLines(TranslationLineGroup.Interface,-1,int.MaxValue).Items.Count);
        Assert.Empty(details.ReadLines(TranslationLineGroup.Interface,int.MaxValue).Items);
        Assert.Empty(details.ReadLines(TranslationLineGroup.Interface,chapter:-1).Items);
        tracker.Observe("ui","","Last station");
        tracker.Observe("script","","A weathered note.");
        _cache.Set("en","zh-CN","script","A weathered note.","一张斑驳的纸条。");
        Assert.Equal("一张斑驳的纸条。",Assert.Single(details.ReadLines(TranslationLineGroup.Other).Items).Translation);
        var reads = Task.Run(() =>
        {
            for (int i=0;i<20;i++)
                Assert.Equal(11,details.ReadLines(TranslationLineGroup.Interface,250,50).Items.Count);
        });
        _cache.Set("en","zh-CN","ui","Last station","终点站");
        tracker.Dispose();
        await reads;
        Assert.Equal("终点站",Assert.Single(details.ReadLines(TranslationLineGroup.Interface,260).Items).Translation);
    }

    [Fact]
    public void FailedHistoryTransfersOnlyMatchingUnresolvedChaptersAndSurvivesCancelledRetry()
    {
        var rows = Enumerable.Range(1,9).Select(i => new[]{Say($"Route {i} is open.",i)}).ToArray();
        TranslationGroupDetails history;
        using (var prior = Open(rows))
        {
            for (int i=0;i<8;i++) prior.EndChapter("",i);
            history = prior.Details("");
            Assert.Equal(5,prior.Groups("").RecentChapters.Count);
        }
        var failed = history.ReadChapters(3,2,true);
        Assert.Equal(8,failed.Total);
        Assert.Equal(new[]{4,5},failed.Items.Select(c => c.Chapter));
        Assert.True(history.TryGetChapterIdentity(1,out var id));
        Assert.True(history.IsFailedChapter(id));
        Assert.False(history.TryGetChapterIdentity(0,out _));
        Assert.False(history.IsFailedChapter(id with { Chapter=2 }));
        _cache.Set("en","zh-CN","dialogue",rows[1][0].Text,"二号线已开放。");
        rows[2][0] = rows[2][0] with { Node="line:999" };
        using var next = Open(rows);
        var view = next.Details("");
        Assert.True(view.SameScope(history));
        Assert.True(next.RestoreFailures("",history.FailedIdentities(),id));
        Assert.Equal(6,view.ReadChapters(failedOnly:true).Total);
        Assert.Equal(TranslationDetailStatus.Cached,view.ReadChapters().Items[1].Status);
        Assert.Equal(TranslationDetailStatus.Pending,view.ReadChapters().Items[2].Status);
        next.BeginChapter("",0);
        Assert.False(view.IsFailedChapter(id));
        next.EndChapter("",0,cancelled:true);
        Assert.True(view.IsFailedChapter(id));
        Assert.Equal(6,next.Groups("").StoryLines.Failed);
        next.BeginChapter("",0);
        _cache.Set("en","zh-CN","dialogue",rows[0][0].Text,"一号线已开放。");
        next.EndChapter("",0);
        Assert.False(view.IsFailedChapter(id));
        Assert.Equal(5,view.ReadChapters(failedOnly:true).Total);
        Assert.Equal(8,history.ReadChapters(failedOnly:true).Total);
    }

    [Fact]
    public void CrossProjectLanguageAndOccurrenceChangesCannotReuseAnIdentity()
    {
        var a = Say("Enter the yard.",1);
        var b = Say("Close the gate.",2);
        CatalogEntry[][] rows = [[a,b]];
        using var before = Open(rows);
        before.EndChapter("",0);
        var prior = before.Details("");
        var layer = RenPyNativeLanguageContext.Scope("english","");
        using var changed = Open([[a,b with { Text="Leave the gate open." }]]);
        using var scoped = Open(rows,layer);
        using var project = Open(rows,cache:new TranslationCache(Path.Combine(_root,"another.json")));
        using var language = Open(rows,target:"zh-TW");
        Assert.True(prior.TryGetChapterIdentity(1,out var id));
        foreach (var view in new[]{changed.Details(""),scoped.Details(layer),project.Details(""),language.Details("")})
        {
            Assert.True(view.TryGetChapterIdentity(1,out var current));
            Assert.NotEqual(id,current);
            if (view != changed.Details("")) Assert.False(view.SameScope(prior));
        }
        Assert.False(changed.RestoreFailures("",prior.FailedIdentities(),id));
        Assert.Equal(0,changed.Groups("").Chapters.Failed);
    }
}
