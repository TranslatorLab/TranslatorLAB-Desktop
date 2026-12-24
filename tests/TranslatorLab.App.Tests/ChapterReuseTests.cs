namespace TranslatorLab.App.Tests;

public sealed class ChapterReuseTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-reuse-").FullName;
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _coordinator;
    private readonly List<OfflineChapterInput> _requests = [];
    private const string A = "Hello [alice].", B = "Hello [bob].", C = "Hello [carol].";
    private const string Plain = "The carriage has arrived.";

    [Fact]
    public async Task LocalSimplifiedChineseConvertsOnlyNewMaskedRows()
    {
        if (!OperatingSystem.IsWindows()) return;
        Seed(Plain,"劇情原稿");
        await Run(["Answer [hero].",Plain]);
        Assert.Equal("这是游戏对话 [hero].",Read("Answer [hero]."));
        Assert.Equal("劇情原稿",Read(Plain));
    }

    public ChapterReuseTests()
    {
        _cache = new TranslationCache(Path.Combine(_root,"translations.json"),
            new RenPyNativeTranslationStore(_root,"en","zh-CN"));
        _coordinator = new TranslationCoordinator(_cache,
            new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(_root,"no-runtime"))),
            new AppSettings { SourceLanguage="en", TargetLanguage="zh-CN", PrimaryTranslationEngine="offline",
                OfflineTranslationModel="hy-mt3", WorkerParallelism=1 });
    }

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root,recursive:true);
    }

    private string? Read(string source) =>
        _cache.TryGet("en","zh-CN","dialogue","",source,out var value) ? value : null;

    private void Seed(string source,string value,TranslationResultQuality quality=TranslationResultQuality.MachineDraft) =>
        Assert.True(_cache.Publish("en","zh-CN","dialogue","",source,value,quality,true).CandidateAccepted);

    private Task Run(string[] texts, bool live = false, Action? beforeReturn = null, bool damage = false)
    {
        var rows=texts.Select((s,i)=>new CatalogEntry("dialogue",s,"label:a","game/story.rpy","line:"+(i+1))).ToArray();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,rolling:
            (inputs,settings,completed,cancel,visible,progress,refill) =>
            {
                Assert.Equal(live,visible);
                var input=Assert.Single(inputs);
                _requests.Add(input);
                var output=input.Texts.Select((s,i)=>input.Known?.Contains(i)==true ? s :
                    s.Replace("Hello","测试").Replace(Plain,"样本").Replace("Answer","這是遊戲對話")).ToArray();
                if (damage) output[0]="测试[V777]。";
                beforeReturn?.Invoke();
                completed(0,output,null);
                return Task.CompletedTask;
            });
        return _coordinator.RunCatalogGroupsAsync([0],[],live,(_,_)=>{},default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContextPreservesEveryPositionAndLinksOnlyMissingKeys(bool live)
    {
        await Run([A,B,A,B,Plain,Plain,C],live);
        var input=Assert.Single(_requests);
        Assert.Equal(new[]{"Hello [V001].","Hello [V002].","Hello [V003].","Hello [V004].",Plain,Plain,
            "Hello [V005]."},input.Texts);
        Assert.Equal(new[]{1,2,3,5,6},input.Known);
        Assert.Equal("测试 [alice].", Read(A));
        Assert.Equal("测试 [bob].", Read(B));
        Assert.Equal("测试 [carol].", Read(C));
        Assert.Equal("样本",Read(Plain));
    }

    [Fact]
    public async Task AllPendingKeysBoundFromExistingDraftSkipInference()
    {
        Seed(A,"测试 [alice].");
        await Run([B,A,C,B]);
        Assert.Empty(_requests);
        Assert.Equal("测试 [bob].",Read(B));
        Assert.Equal("测试 [carol].",Read(C));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConflictOrHandEditCannotSeedNewTranslations(bool curated)
    {
        Seed(A,"测试 [alice].",curated?TranslationResultQuality.Curated:TranslationResultQuality.MachineDraft);
        Seed(B,"样本 [bob].");
        await Run([A,B,C]);
        Assert.Equal(new[]{0,1},Assert.Single(_requests).Known);
        Assert.Equal("测试 [alice].",Read(A));
        Assert.Equal("样本 [bob].",Read(B));
        Assert.Equal("测试 [carol].",Read(C));
    }

    [Fact]
    public async Task SourceRevisionDuringInferenceDoesNotPublishStaleTemplateOrOtherRows()
    {
        Seed(A,"测试 [alice].");
        await Run([A,B,Plain],beforeReturn:()=>Seed(A,"样本 [alice].",TranslationResultQuality.Curated));
        Assert.Equal(new[]{0,1},Assert.Single(_requests).Known);
        Assert.Equal("样本 [alice].",Read(A));
        Assert.Null(Read(B));
        Assert.Null(Read(Plain));
    }

    [Fact]
    public async Task BadLeaderBlocksAllLinksAndTheRestOfTheChapter()
    {
        await Run([A,A,B,Plain],damage:true);
        Assert.Equal(new[]{1,2},Assert.Single(_requests).Known);
        Assert.Null(Read(A));
        Assert.Null(Read(B));
        Assert.Null(Read(Plain));
    }

    [Fact]
    public async Task UnrelatedPunctuationOrUnsafeExpressionCannotBeLinked()
    {
        await Run([A,"Hello [bob]!","Hello [hero.name].","Hello [score].",Plain]);
        Assert.Null(Assert.Single(_requests).Known);
        Assert.Equal("测试 [hero.name].",Read("Hello [hero.name]."));
    }
}
