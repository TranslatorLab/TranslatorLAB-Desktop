using System.Text.Json;
using System.Text.Json.Nodes;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class TranslationGroupCorrectionTests : IDisposable
{
    private readonly string _root=Directory.CreateTempSubdirectory("tlab-correction-").FullName;
    private string FileName => Path.Combine(_root,"translations.json");
    private const TranslationLineGroup Ui = TranslationLineGroup.Interface;
    private const TranslationLineGroup Name = TranslationLineGroup.Names;
    private const TranslationLineGroup Story = TranslationLineGroup.StoryLines;
    public void Dispose() => Directory.Delete(_root,true);

    private static async Task Reject(TranslationCorrectionError reason,Func<Task> save)
    {
        var ex=await Assert.ThrowsAsync<TranslationCorrectionException>(save);
        Assert.Equal(reason,ex.Error);
    }

    [Fact]
    public async Task ActiveCorrectionUsesTheOwnedWriterAndWinsAgainstLateDraftAndRefinement()
    {
        using var lease=TranslationRuntime.AcquireWriterLease(_root);
        var cache=new TranslationCache(FileName);
        using var progress=new TranslationProgressTracker(cache,"en","zh-CN");
        progress.Observe("name","speaker","Helen");
        var view=progress.Details("");
        view.AttachCorrectionWriter(lease);
        var line=Assert.Single(view.ReadLines(Name).Items);
        Assert.True(line.CanCorrect);
        Assert.False(line.IsCorrected);
        await view.SaveCorrectionAsync(Name,0,line,"海伦",default);
        Assert.Equal(1,progress.Snapshot.TranslatedLines);
        Assert.True(Assert.Single(view.ReadLines(Name).Items).IsCorrected);
        foreach (var quality in new[]{TranslationResultQuality.MachineDraft,TranslationResultQuality.CodexFinal})
        {
            var rejected=cache.Publish("en","zh-CN","name","other","Helen","其他译名",quality,true);
            Assert.False(rejected.CandidateAccepted);
            Assert.Equal("海伦",rejected.Translation);
        }
        Assert.True(lease.CanWrite);
        var disk=new TranslationCache(FileName);
        Assert.True(disk.TryGetEntry("en","zh-CN","name","Helen",out var saved));
        Assert.Equal(TranslationResultQuality.Curated,saved.Quality);
        Assert.Equal("海伦",saved.Text);
        await Reject(TranslationCorrectionError.Stale,()=>view.SaveCorrectionAsync(Name,0,line,"旧行",default));
    }

    [Fact]
    public async Task SharedUiCannotBeReplacedThroughAnExactCorrection()
    {
        var cache=new TranslationCache(FileName);
        cache.InstallSharedUi("en","zh-CN");
        using var tracker=new TranslationProgressTracker(cache,"en","zh-CN");
        tracker.Observe("ui","menu:main","Load");
        var details=tracker.Details("");
        var row=Assert.Single(details.ReadLines(Ui).Items);
        Assert.False(row.CanCorrect);
        Assert.False(row.IsCorrected);
        await Reject(TranslationCorrectionError.ReadOnly,()=>details.SaveCorrectionAsync(Ui,0,row,"新标签",default));
        Assert.Null(cache.PublishedText(TranslationCache.Key("en","zh-CN","ui","menu:main","Load")));
    }

    [Fact]
    public async Task SameTextQualityPromotionMakesALaterHistoricalSubmissionStale()
    {
        var cache=new TranslationCache(FileName);
        cache.Publish("en","zh-CN","ui","","Back","返回",TranslationResultQuality.MachineDraft,true);
        await cache.SaveAsync(default);
        var tracker=new TranslationProgressTracker(cache,"en","zh-CN");
        tracker.Observe("ui","","Back");
        var history=tracker.Details("");
        var old=Assert.Single(history.ReadLines(Ui).Items);
        tracker.Dispose();
        var next=new TranslationCache(FileName);
        next.Publish("en","zh-CN","ui","","Back","返回",TranslationResultQuality.Curated,true);
        await next.SaveAsync(default);
        await Reject(TranslationCorrectionError.Stale,()=>history.SaveCorrectionAsync(Ui,0,old,"旧修改",default));
    }

    [Fact]
    public async Task ScopedUiCorrectionSurvivesRestartAndDoesNotBecomeShared()
    {
        var cache=new TranslationCache(FileName);
        const string title="Score: [points]";
        string layer=RenPyNativeLanguageContext.Scope("english","");
        string context=RenPyNativeLanguageContext.Scope("english","screen:score");
        string other=RenPyNativeLanguageContext.Scope("german","screen:score");
        cache.Set("en","zh-CN","ui",context,title,"成绩：[points]");
        cache.Set("en","zh-CN","ui",other,title,"别处：[points]");
        cache.Set("en","fr","ui",context,title,"Points : [points]");
        using var tracker=new TranslationProgressTracker(cache,"en","zh-CN");
        tracker.Observe("ui",context,title);
        var view=tracker.Details(layer);
        var row=Assert.Single(view.ReadLines(Ui).Items);
        Assert.Equal(TranslationDetailStatus.Cached,row.Status);
        await view.SaveCorrectionAsync(Ui,0,row,"分数：[points]",default);
        var disk=new TranslationCache(FileName);
        Assert.Equal("别处：[points]",disk.PublishedText(TranslationCache.Key("en","zh-CN","ui",other,title)));
        Assert.Equal("Points : [points]",disk.PublishedText(TranslationCache.Key("en","fr","ui",context,title)));
        using var next=new TranslationProgressTracker(disk,"en","zh-CN");
        next.Observe("ui",context,title);
        var current=next.Details(layer);
        var corrected=Assert.Single(current.ReadLines(Ui).Items);
        Assert.True(corrected.CanCorrect && corrected.IsCorrected);
        Assert.Equal("分数：[points]",corrected.Translation);
        await current.SaveCorrectionAsync(Ui,0,corrected,"得分：[points]",default);
        Assert.Equal("得分：[points]",Assert.Single(current.ReadLines(Ui).Items).Translation);
    }

    [Fact]
    public async Task HistoricalWriterRereadsLatestDiskPreservingUnrelatedKeysAndExtensionData()
    {
        var cache=new TranslationCache(FileName);
        cache.Set("en","zh-CN","ui","panel","Open","打开");
        await cache.SaveAsync(default);
        var progress=new TranslationProgressTracker(cache,"en","zh-CN");
        progress.Observe("ui","panel","Open");
        var view=progress.Details("");
        var line=Assert.Single(view.ReadLines(Ui).Items);
        progress.Dispose();
        var next=new TranslationCache(FileName);
        next.Set("en","zh-CN","ui","different","Open","开门");
        await next.SaveAsync(default);
        var document=JsonNode.Parse(await File.ReadAllTextAsync(FileName))!.AsObject();
        document["extension"]=123;
        await File.WriteAllTextAsync(FileName,document.ToJsonString());
        using (TranslationRuntime.AcquireWriterLease(_root))
            await Reject(TranslationCorrectionError.Busy,()=>view.SaveCorrectionAsync(Ui,0,line,"开启",default));
        await view.SaveCorrectionAsync(Ui,0,line,"开启",default);
        Assert.Equal(123,JsonNode.Parse(await File.ReadAllTextAsync(FileName))!["extension"]!.GetValue<int>());
        var disk=new TranslationCache(FileName);
        Assert.Equal("开门",disk.PublishedText(TranslationCache.Key("en","zh-CN","ui","different","Open")));
        Assert.Equal("开启",Assert.Single(view.ReadLines(Ui).Items).Translation);
        var latest=Assert.Single(view.ReadLines(Ui).Items);
        disk.Publish("en","zh-CN","ui","panel","Open","另一处校对",TranslationResultQuality.Curated,true);
        await disk.SaveAsync(default);
        var before=await File.ReadAllBytesAsync(FileName);
        await Reject(TranslationCorrectionError.Stale,()=>view.SaveCorrectionAsync(Ui,0,latest,"落后校对",default));
        Assert.Equal(before,await File.ReadAllBytesAsync(FileName));
    }

    [Fact]
    public async Task HistoricalChapterCorrectsAllOccurrencesAndRetiresTheFailure()
    {
        var cache=new TranslationCache(FileName);
        await cache.SaveAsync(default);
        var tracker=new TranslationProgressTracker(cache,"en","zh-CN");
        var source=new CatalogEntry("dialogue","The train is here.","station","script.rpy","line:1");
        tracker.RegisterGroupRow(source.Kind,"",source.Text,false);
        tracker.RegisterChapterRows("",[[source,source with {Node="line:2"}]],default);
        tracker.BeginChapter("",0);
        tracker.EndChapter("",0);
        var view=tracker.Details("");
        tracker.Dispose();
        Assert.Equal(1,view.ReadChapters(failedOnly:true).Total);
        var rows=view.ReadLines(Story,chapter:1).Items;
        await Reject(TranslationCorrectionError.Stale,()=>view.SaveCorrectionAsync(Story,0,rows[1],"错页",default));
        await view.SaveCorrectionAsync(Story,1,rows[1],"列车进站了。",default);
        Assert.All(view.ReadLines(Story,chapter:1).Items,line=>
        {
            Assert.True(line.IsCorrected);
            Assert.Equal("列车进站了。",line.Translation);
        });
        Assert.Equal(2,Assert.Single(view.ReadChapters().Items).CompletedLines);
        Assert.Equal(0,view.ReadChapters(failedOnly:true).Total);
    }

    [Theory]
    [InlineData("Day {0}","今天")]
    [InlineData("[first], [last]","[last]、[first]")]
    [InlineData("{i}Note{/i}","{b}提示{/b}")]
    [InlineData("Cost %d","费用 %s")]
    [InlineData("Cost","费用 [code]")]
    [InlineData(@"\C[3]Hello\C[0]",@"\C[2]你好\C[0]")]
    public async Task MarkupChangesNeverReachMemoryOrDisk(string original,string bad)
    {
        var cache=new TranslationCache(FileName);
        using var tracker=new TranslationProgressTracker(cache,"en","zh-CN");
        tracker.Observe("ui","",original);
        var view=tracker.Details("");
        var row=Assert.Single(view.ReadLines(Ui).Items);
        await Reject(TranslationCorrectionError.Controls,()=>view.SaveCorrectionAsync(Ui,0,row,bad,default));
        Assert.False(File.Exists(FileName));
        Assert.Empty(Assert.Single(view.ReadLines(Ui).Items).Translation);
    }

    [Fact]
    public async Task PreviewNativeForeignRowAndFailedWriteAreSafe()
    {
        var cache=new TranslationCache(FileName);
        using var tracker=new TranslationProgressTracker(cache,"en","zh-CN");
        tracker.RegisterGroupRow("ui","","已有中文",true);
        var view=tracker.Details("");
        var native=Assert.Single(view.ReadLines(Ui).Items);
        Assert.False(native.CanCorrect);
        await Reject(TranslationCorrectionError.ReadOnly,()=>view.SaveCorrectionAsync(Ui,0,native,"新译文",default));
        tracker.Observe("script","","An old sign.");
        var row=Assert.Single(view.ReadLines(TranslationLineGroup.Other).Items);
        var group=TranslationLineGroup.Other;
        Assert.DoesNotContain(row.Source,JsonSerializer.Serialize(row));
        using var other=new TranslationProgressTracker(cache,"en","zh-CN");
        other.Observe("script","",row.Source);
        await Reject(TranslationCorrectionError.Stale,()=>other.Details("").SaveCorrectionAsync(group,0,row,"路牌",default));
        await Reject(TranslationCorrectionError.Stale,()=>view.SaveCorrectionAsync(group,0,row with {Source="Injected"},"路牌",default));
        await Reject(TranslationCorrectionError.InvalidText,()=>view.SaveCorrectionAsync(group,0,row," ",default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>view.SaveCorrectionAsync(group,0,row,"路牌",new(true)));
        Directory.CreateDirectory(FileName);
        await Reject(TranslationCorrectionError.Storage,()=>view.SaveCorrectionAsync(group,0,row,"路牌",default));
        Assert.Empty(Assert.Single(view.ReadLines(group).Items).Translation);
        Assert.Equal(0,cache.Count);
        Assert.Empty(Directory.GetFiles(_root,"*.tmp"));
    }
}
