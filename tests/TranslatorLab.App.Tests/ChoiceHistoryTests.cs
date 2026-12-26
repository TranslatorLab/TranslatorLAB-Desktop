using TranslatorLab.App;

namespace TranslatorLab.App;

public sealed class ChoiceHistoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("choice-history-").FullName;
    private string FileName => Path.Combine(_root,"translations.json");
    private static AppSettings Settings() => new() { SourceLanguage="en", TargetLanguage="zh-CN", SequentialTranslation=true };
    private TranslationCoordinator Coordinator(TranslationCache cache,AppSettings settings) =>
        new(cache,new OfflineTranslationProvider(Path.Combine(_root,"no-model")),settings);

    private static CatalogEntry Line(int line,string text,int menu=0,int flow=4,int chapter=1) =>
        new(menu==0 ? "dialogue" : "menu", text,"compiled-ast","game/story.rpyc","line:"+line)
        { StoryChapter=chapter,ChoiceFlow=flow,ChoiceMenu=menu };

    [Fact]
    public async Task UsesNumericPositionsAndOnlyFourVisibleLinesFromSameBranch()
    {
        var first=Line(100,"I do.",100);
        var second=Line(105,"Wait",105);
        var third=Line(111,"Go",111,flow:6);
        var fourth=Line(113,"Still here?",113,flow:6,chapter:2);
        var rows=new[]{first,second,third,fourth,Line(99,"Do you believe me?"),Line(97,"{b}Wait{/b} [hero]"),
            Line(9,"Too early"),Line(96,"I remember."),Line(95,"Yesterday"),Line(98,"..."),
            Line(106,"Hidden answer"),Line(110,"Another branch",flow:5),Line(112,"A new scene",flow:6)};
        await using var coordinator=Coordinator(new TranslationCache(FileName),Settings());
        coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy);
        Assert.Equal("Yesterday\nI remember.\nWait\nDo you believe me?",coordinator.ChoiceHistory(first));
        Assert.Empty(coordinator.ChoiceHistory(second));
        Assert.Empty(coordinator.ChoiceHistory(third));
        Assert.Empty(coordinator.ChoiceHistory(fourth));
    }

    [Fact]
    public async Task AnExistingDraftIsCheckedOnceEvenWhenItsResultDoesNotChange()
    {
        var settings=Settings();
        const string question="Do you believe me?";
        var rows=new[]{Line(99,question),Line(100,"I do.",100),Line(100,"I don't.",100)};
        var cache=new TranslationCache(FileName);
        const TranslationResultQuality draft=TranslationResultQuality.MachineDraft;
        cache.Publish("en","zh-CN","dialogue","",question,"你信我吗？",draft,true);
        cache.Publish("en","zh-CN","menu","","I do.","我信。",draft,true);
        cache.Publish("en","zh-CN","menu","","I don't.","我不信。",TranslationResultQuality.Curated,true);
        int requests=0;
        async Task Pass(TranslationCache current)
        {
            await using var coordinator=Coordinator(current,settings);
            coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(jobs,_,complete,_,_,_)=>
            {
                requests++;
                var job=Assert.Single(jobs);
                Assert.Equal("I do.",Assert.Single(job.Texts));
                Assert.Equal(question,Assert.Single(job.Contexts!).Previous);
                complete(0,["我信。"],null);
                return Task.CompletedTask;
            });
            await TranslationRuntime.PretranslateProjectAsync(rows,coordinator,current,settings,null,default);
            await current.SaveAsync(default);
        }
        await Pass(cache);
        Assert.Equal(1,requests);
        var next=new TranslationCache(FileName);
        await Pass(next);
        Assert.Equal(1,requests);
        Assert.True(next.NeedsChoiceReview("en","zh-CN","","I do.","A different question?"));
        Assert.False(next.NeedsChoiceReview("en","zh-CN","","I don't.","A different question?"));
        Assert.Equal(3,next.Count);
    }

    [Fact]
    public async Task ARejectedReviewPreservesThePriorDraftForPlayAndRemainsRetryable()
    {
        var settings=Settings();
        var rows=new[]{Line(11,"Trust me?"),Line(12,"Yes",12)};
        var cache=new TranslationCache(FileName);
        cache.Publish("en","zh-CN","dialogue","","Trust me?","信我吗？",TranslationResultQuality.MachineDraft,true);
        cache.Publish("en","zh-CN","menu","","Yes","是的",TranslationResultQuality.MachineDraft,true);
        await using var coordinator=Coordinator(cache,settings);
        int attempts=0;
        coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(inputs,_,complete,_,_,_)=>
        {
            attempts++;
            Assert.Single(inputs);
            complete(0,null,"INVALID_OUTPUT");
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,coordinator,cache,settings,null,default);
        Assert.Equal(1,attempts);
        Assert.True(cache.TryGet("en","zh-CN","menu","","Yes",out var old));
        Assert.Equal("是的",old);
        Assert.True(coordinator.NeedsChoiceReview(rows[1],""));
    }

    public void Dispose() => Directory.Delete(_root,true);
}