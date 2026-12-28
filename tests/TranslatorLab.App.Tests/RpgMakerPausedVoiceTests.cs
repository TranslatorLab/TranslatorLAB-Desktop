namespace TranslatorLab.App.Tests;

public sealed class RpgMakerPausedVoiceTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-paused-voice-").FullName;
    private readonly TranslationCache _cache;
    private readonly AppSettings _settings = new()
    {
        SourceLanguage="en", TargetLanguage="zh-CN", PrimaryTranslationEngine="offline",
        OfflineTranslationModel="hy-mt3", WorkerParallelism=1
    };
    private readonly TranslationCoordinator _coordinator;
    private readonly List<OfflineChapterInput> _requests = [];
    private static readonly string[] Context =
    [
        "Ask Marlow.", "Find Marlow.", "Where is Marlow?", "Go with Marlow.",
        "Please bring Marlow back.", @"\.[...Marlow’s old shop...]"
    ];

    public RpgMakerPausedVoiceTests()
    {
        _cache = new TranslationCache(Path.Combine(_root,"translations.json"),repairRpgMakerText:true);
        _coordinator = new TranslationCoordinator(_cache,
            new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(_root,"no-runtime"))),_settings);
    }

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root,recursive:true);
    }

    private void Seed(string source,string value,string kind="dialogue",
        TranslationResultQuality quality=TranslationResultQuality.Curated) =>
        Assert.True(_cache.Publish(_settings.SourceLanguage,_settings.TargetLanguage,kind,"",source,value,quality,true).CandidateAccepted);

    private string? Read(string source) =>
        _cache.TryGet(_settings.SourceLanguage,_settings.TargetLanguage,"dialogue","",source,out var value) ? value : null;

    private Task Run(string[] texts,GameEngineKind engine=GameEngineKind.RpgMakerMz,
        bool speaker=false,Action? during=null,bool damage=false,bool menu=false)
    {
        var rows = texts.Select((s,i)=>engine==GameEngineKind.RenPy
            ? new CatalogEntry("dialogue",s,"label:start","game/story.rpy","line:"+(i+1))
            : new CatalogEntry(menu?"menu":"dialogue",s,menu?"event:show-choices":"event:show-text",
                "Map001.json",$"$.events[1].pages[0].list[{i}].parameters[0]")).ToList();
        if (speaker) rows.Add(new CatalogEntry("name","Marlow","","Actors.json","$[1].name"));
        _coordinator.AttachChapters(rows,_root,engine,rolling:(initial,_,complete,_,_,_,_) =>
        {
            var input = Assert.Single(initial);
            _requests.Add(input);
            during?.Invoke();
            var output = input.Texts.Select((s,i)=>input.Known?.Contains(i)==true
                ? s : damage ? "[V999]错误。" : "正常译文。").ToArray();
            complete(0,output,null);
            return Task.CompletedTask;
        });
        return _coordinator.RunCatalogGroupsAsync([0],[],false,(_,_)=>{},default);
    }

    [Theory]
    [InlineData("auto","zh-CN",true,"你们")]
    [InlineData("en","zh-TW",false,"你們")]
    public async Task FillsOnlyMissingKeysRetainingEveryPositionAndPause(
        string source,string target,bool mv,string address)
    {
        _settings.SourceLanguage=source;
        _settings.TargetLanguage=target;
        const string sound=@"\.Ahhh....mmmm...", ordinary=@"\.Ahhhh...guys...",
            earlier=@"\.Mhhh...", edited=@"\.Uhhh...", pending="The boat is waiting.";
        Seed(earlier,@"\.旧稿...",quality:TranslationResultQuality.MachineDraft);
        Seed(edited,@"\.人工译文...");
        await Run([sound,ordinary,sound,earlier,edited,pending],mv?GameEngineKind.RpgMakerMv:GameEngineKind.RpgMakerMz);
        var sent = Assert.Single(_requests);
        Assert.Equal(6,sent.Texts.Count);
        Assert.Equal(new[]{0,1,2,3,4},sent.Known);
        Assert.Equal("[V001]Ahhh....mmmm...",sent.Texts[0]);
        Assert.Equal(@"\.啊....嗯...",Read(sound));
        Assert.Equal(@"\.啊..."+address+"...",Read(ordinary));
        Assert.Equal(@"\.旧稿...",Read(earlier));
        Assert.Equal(@"\.人工译文...",Read(edited));
        Assert.Equal("正常译文。",Read(pending));
    }

    [Theory]
    [InlineData(true,"马洛")]
    [InlineData(false,"Marlow")]
    public async Task FullyResolvedChapterNeedsNoInference(bool known,string name)
    {
        foreach(var s in Context) Seed(s,"已校对");
        if (known) Seed("Marlow","马洛","name");
        const string voice=@"\.Uhhh...Marlow...", reply=@"\.Marlow...but....",
            exclamation=@"\.Gosh....Marlow...", single=@"\.Humpfff....";
        await Run([..Context,voice,reply,exclamation,single],speaker:true);
        Assert.Empty(_requests);
        Assert.Equal(@"\.呃..."+name+"...",Read(voice));
        Assert.Equal(@"\."+name+"...可是....",Read(reply));
        Assert.Equal(@"\.天哪...."+name+"...",Read(exclamation));
        Assert.Equal(@"\.哼....",Read(single));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedChapterOrChangedNamePublishesNoPartialDraft(bool damage)
    {
        foreach(var s in Context) Seed(s,"已校对");
        Seed("Marlow","马洛","name");
        const string voice=@"\.Uhmmm...Marlow...", pending="The car is ready.";
        await Run([..Context,voice,pending],speaker:true,damage:damage,
            during:()=>{ if (!damage) Seed("Marlow","马罗","name"); });
        Assert.Contains(Context.Length,Assert.Single(_requests).Known!);
        Assert.Null(Read(voice));
        Assert.Null(Read(pending));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("hint")]
    [InlineData("engine")]
    [InlineData("menu")]
    public async Task OnlyEnglishRpgMakerDialogueToChinese(string variant)
    {
        if (variant=="source") _settings.SourceLanguage="fr";
        if (variant=="target") _settings.TargetLanguage="ja";
        if (variant=="hint") _coordinator.SetNativeSourceLanguageHint("ja");
        await Run([@"\.Mmmm..."],variant=="engine"?GameEngineKind.RenPy:GameEngineKind.RpgMakerMv,menu:variant=="menu");
        Assert.Null(Assert.Single(_requests).Known);
    }

    [Fact]
    public async Task NoGuessForOtherSyntaxOrInsufficientAddressEvidence()
    {
        foreach(var s in Context) Seed(s,"已校对");
        await Run([..Context[..4],Context[^1],@"\.Mmmm...Marlow...",@"\.Mmmm..\!",@"\!Mmmm...",
            @"\.Mmmm.....",@"\.Mmmm... Uhhh...",@"\.Mmmm...Uhhh...Mmmm...",@"\.Hello...World...",
            @"\.Mmmm...\N[1]",@"\.AHHH...",@"\.Unfamiliar..."]);
        Assert.Equal(new[]{0,1,2,3,4},Assert.Single(_requests).Known);
    }

    [Fact]
    public void EvidenceRequiresIndependentProseAndAnExactPossessive()
    {
        const string text = @"\.Mmmm...Marlow...";
        foreach (string[] insufficient in new string[][]
        {
            Context[..5], [..Context[..4],Context[0],Context[^1]],
            [..Context[..4],@"\N[2]Marlow said so.",Context[^1]],
            [..Context[..4],@"[V123]Marlow said so.",Context[^1]],
            [..Context[..4],text,@"\.Ahhhh...Marlow...",Context[^1]],
            [..Context[..5],"Find Marlowshire's post office."]
        })
        {
            Assert.False(RpgMakerPausedVoice.TryRender(text,insufficient,out var kept));
            Assert.Equal(text,kept);
        }
        Assert.True(RpgMakerPausedVoice.TryRender(text,[..Context[..5],"That's Marlow's bag."],out var resolved));
        Assert.Equal(@"\.嗯...Marlow...",resolved);
    }
}
