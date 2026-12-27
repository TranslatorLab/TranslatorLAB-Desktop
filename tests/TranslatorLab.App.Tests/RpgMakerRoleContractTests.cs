using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RpgMakerRoleContractTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tlab-rpgm-roles-");
    private TranslationCache Cache() => new(Path.Combine(_root.FullName, "translations.json"), repairRpgMakerText: true);
    private static string Encoded(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    public void Dispose()
    {
        ChapterProgress.Clear(_root.FullName);
        _root.Delete(recursive:true);
    }

    [Fact]
    public async Task SocketCaptureLookupAndReceiptKeepDisplayKindAndRejectUnrelatedMessages()
    {
        const string location = "rpgm:Items.json:entry/1/description";
        var cache = Cache();
        cache.Set("en","zh-CN","ui",location,"Light","照明");
        cache.Set("en","zh-CN","description",location,"Light","重量轻");
        var settings = new AppSettings { PrimaryTranslationEngine="test", SourceLanguage="en", TargetLanguage="zh-CN" };
        var provider = new NeverCalled();
        await using var coordinator = new TranslationCoordinator(cache, provider, settings);
        await using var server = new BridgeServer(coordinator);
        var observed = new List<BridgeRuntimeTextObservation>();
        server.RuntimeTextObserved += observed.Add;
        var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.DebugMessage += line =>
        {
            if (line.Contains("[description] ID=typed", StringComparison.Ordinal)) receipt.TrySetResult();
        };
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback,server.Start());
        using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false), leaveOpen:true) { AutoFlush=true };
        using var reader = new StreamReader(client.GetStream(), Encoding.UTF8, leaveOpen:true);
        foreach (var kind in new[] { "plugin", "script", "description", "name" })
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { type="capture", kind, context=location, text="Light" }));
        await writer.WriteLineAsync(JsonSerializer.Serialize(new { type="lookup", id="invalid", kind="attribute", context=location, text="Light" }));
        await writer.WriteLineAsync(JsonSerializer.Serialize(new { type="lookup", id="typed", kind="description", context=location, text="Light" }));
        using var reply = JsonDocument.Parse((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)))!);
        Assert.Equal("typed", reply.RootElement.GetProperty("id").GetString());
        Assert.Equal("description", reply.RootElement.GetProperty("kind").GetString());
        Assert.Equal("重量轻", reply.RootElement.GetProperty("translation").GetString());
        await writer.WriteLineAsync("""{"type":"translation_applied","id":"typed","kind":"description","status":"applied"}""");
        await receipt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "description","name" }, observed.Select(row => row.Kind));
        Assert.Equal(0, provider.Calls);
    }

    [Fact]
    public void DescriptionIsAnInteractiveDeltaAndCannotBeSmuggledIntoAnAtomicMessagePage()
    {
        const string path = "rpgm:runtime:description:Heal 12";
        var line = $"v1\tdescription\t{Encoded("Heal 12")}\t{Encoded(path)}\t{Encoded(path)}";
        Assert.True(TranslationRuntime.TryParseRuntimeProgressLine(line, out var row));
        Assert.Equal("description", row.Kind);
        Assert.Equal("Heal 12", RuntimeTextSource.Normalize(row.Kind, row.Text));
        Assert.False(TranslationRuntime.TryParseRuntimeProgressLine(line.Replace("description","plugin"), out _));
        Assert.False(TranslationRuntime.TryParseRuntimeProgressLine(line.Replace("v1\t","v3\tabc\t1\t"), out _));
        var older = new TranslationRuntime.RuntimeProgressEntry("dialogue","Old line","","rpgm:runtime:dialogue:Old line");
        var delta = new TranslationRuntime.RuntimeResolvedProgressEntry(row, null, 1);
        Assert.Equal(delta, Assert.Single(TranslationRuntime.SelectCurrentScreenProgress([new(older,null,0),delta])));
        var current = older with { ScreenId="rpgm:test:1", ScreenRevision=1 };
        Assert.Equal(2,TranslationRuntime.SelectCurrentScreenProgress([new(current,null,0),delta]).Count);
        Assert.False(RpgMakerScreenProtocol.TryParse(
            """{"screen_id":"rpgm:test:1","screen_revision":1,"entries":[{"kind":"description","text":"Heal 12","location":"rpgm:test"}]}""",
            "",out _));
    }

    [Theory]
    [InlineData("rpgm:Items.json:entry/1/name","ui")]
    [InlineData("rpgm:sKiLlS.JSON:entry/12/name","ui")]
    [InlineData("Quests:name","ui")]
    [InlineData("rpgm:Actors.json:entry/1/name","name")]
    [InlineData("rpgm:runtime:ui:Items:name","name")]
    [InlineData("","name")]
    public void HistoryOnlyRetypesExplicitNonActorLocationsInRpgMaker(string location, string expected)
    {
        var file = Path.Combine(_root.FullName,"runtime-misses.tsv");
        var original = $"name\t{Encoded("Rose")}\t{location}\n";
        File.WriteAllText(file, original);
        var entry = Assert.Single(GameTextCatalogScanner.ReadRuntimeMisses(
            _root.FullName, runtimeData:_root.FullName, engine:GameEngineKind.RpgMakerMv));
        Assert.Equal(expected, entry.Kind);
        Assert.Equal(expected == "name", CatalogSpeaker.IsSpeaker(entry));
        Assert.Equal("name", Assert.Single(GameTextCatalogScanner.ReadRuntimeMisses(
            _root.FullName, runtimeData:_root.FullName, engine:GameEngineKind.RenPy)).Kind);
        Assert.Equal(original,File.ReadAllText(file));
    }

    [Fact]
    public void DynamicChoicesAreSeparateFromInterfaceAndOtherEnginesKeepTheirExistingRules()
    {
        const string location = "rpgm:runtime:menu:Stop";
        using var tracker = new TranslationProgressTracker(Cache(),"en","zh-CN");
        tracker.Observe("menu",location,"Stop");
        tracker.Observe("menu","rpgm:Map009.json:event/1/page/0/list/4:choice/0","Go");
        tracker.Observe("ui","rpgm:runtime:ui:Stop","Stop");
        Assert.Equal(2,tracker.Groups("").Choices.Total);
        Assert.Equal(1,tracker.Groups("").Interface.Total);
        var rpg = new CatalogAdmission(rpgMakerSyntax:true);
        Assert.True(rpg.Admit(new("ui","Light","","",""),"Light"));
        Assert.True(rpg.Admit(new("description","Light","","",""),"Light"));
        Assert.False(rpg.Admit(new("description","Light","","",""),"Light"));
        var generic = new CatalogAdmission();
        Assert.True(generic.Admit(new("ui","Light","","",""),"Light"));
        Assert.False(generic.Admit(new("description","Light","","",""),"Light"));
        Assert.False(CatalogChoice.IsChoice(new("menu","Stop","screen:confirm","game/test.rpy","line:2")));
    }

    [Fact]
    public async Task SequentialPassKeepsChoiceRolesAndDoesNotDropSameTextDescriptions()
    {
        CatalogEntry[] rows = [
            new("ui","Light","Items:name","www/data/Items.json","$[1].name"),
            new("description","Light","Items:description","www/data/Items.json","$[1].description"),
            new("description","Light","Items:description","www/data/Items.json","$[2].description"),
            new("menu","East","event:script-choices","www/js/plugins/Travel.js","line:2"),
            new("dialogue","Which way?","event:show-text","www/data/Map001.json","$.events[1].pages[0].list[1].parameters[0]"),
            new("menu","West","event:show-choices","www/data/Map001.json","$.events[1].pages[0].list[2].parameters[0][0]"),
        ];
        var settings = new AppSettings { SourceLanguage="en", TargetLanguage="zh-CN",
            PrimaryTranslationEngine="offline", OfflineTranslationModel="hy-mt3", SequentialTranslation=true, WorkerParallelism=1 };
        var cache = Cache();
        await using var owner = new TranslationCoordinator(cache, new OfflineTranslationProvider(
            Path.Combine(_root.FullName,"no-runtime")), settings);
        var phases = new List<string>();
        owner.AttachChapters(rows,_root.FullName, GameEngineKind.RpgMakerMz, submitGroup:(inputs,_,finish,_,_,_) =>
        {
            var request = Assert.Single(inputs);
            var role = request.Contexts?[0].Kind ?? "story";
            phases.Add(role);
            if (role=="choice") Assert.Equal(new[]{"East","West"},request.Texts.Order(StringComparer.Ordinal));
            if (role=="story") Assert.Equal(new[]{"Which way?","West"},request.Texts);
            finish(0,request.Texts.Select(text => text switch
            {
                "Light" when role=="ui" => "照明",
                "Light" when role=="other" => "重量轻",
                "East" => "向东",
                "West" => "向西",
                _ => "往哪走？"
            }).ToArray(), null);
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,owner,cache,settings,null,default);
        Assert.Equal(new[]{"ui","choice","other","story"}, phases);
        Assert.Equal(new TranslationGroupCount(2,2,0,0), owner.TranslationGroups.Choices);
        Assert.Equal(new TranslationGroupCount(1,1,0,0), owner.TranslationGroups.Interface);
        Assert.Equal(new TranslationGroupCount(1,1,0,0), owner.TranslationGroups.Other);
        Assert.Equal(1, owner.TranslationGroups.Chapters.Completed);
        Assert.True(cache.TryGet("en","zh-CN","ui","","Light",out var ui));
        Assert.Equal("照明",ui);
        Assert.True(cache.TryGet("en","zh-CN","description","","Light",out var description));
        Assert.Equal("重量轻",description);
    }

    [Theory]
    [InlineData((int)GameEngineKind.RpgMakerMv,5)]
    [InlineData((int)GameEngineKind.RpgMakerMz,5)]
    [InlineData((int)GameEngineKind.UnityMono,1)]
    public async Task StartupRestoresExactAndGeneralKeysWithoutCrossingKindsLanguagesOrBranches(int engine, int restored)
    {
        const string branchA = "rpgm:Map001.json:event/1/page/0/list/3:dialogue";
        const string branchB = "rpgm:Map001.json:event/2/page/0/list/1:dialogue";
        var originalRoot = GameLibrary.IsolatedRoot.Value;
        GameLibrary.IsolatedRoot.Value = Path.Combine(_root.FullName, "Library");
        try
        {
            var root = _root.CreateSubdirectory("sample").FullName;
            var game = new GameInfo((GameEngineKind)engine,Path.Combine(root,"Game.exe"),root,root,"fixture");
            File.WriteAllText(game.ExecutablePath,"fixture");
            var path = Path.Combine(GameLibrary.Legacy(game),"translations.json");
            var legacy = new TranslationCache(path);
            legacy.Publish("en","zh-CN","dialogue",branchA,"Open","开门",TranslationResultQuality.Curated,true);
            legacy.Set("en","zh-CN","dialogue","Open","打开");
            legacy.Set("en","zh-CN","menu","Open","开启");
            legacy.Set("en","zh-CN","ui","Open","打开面板");
            legacy.Set("en","zh-CN","description","Open","开放的");
            legacy.Set("en","zh-CN","ui","Close","关");
            legacy.Set("en","zh-CN","name","Rose","罗丝");
            legacy.Set("en","zh-CN","dialogue",branchA,"Next","下一步");
            legacy.Set("en","zh-CN","ui","Secret","秘密");
            legacy.Set("en","zh-CN","ui","Absent","缺席");
            legacy.Set("ja","zh-CN","ui","Test","测试");
            legacy.Set("en","fr","ui","Test","Essai");
            await legacy.SavePendingAsync(default);
            var bytes = File.ReadAllBytes(path);
            var cache = TranslationCache.OpenLibrary(new GameLibrary(game,default),"en","zh-CN",default);
            cache.Publish("en","zh-CN","ui","","Close","收起",TranslationResultQuality.Curated,true);
            CatalogEntry[] rows = [
                new("dialogue","Open",branchA,"LiveTranslatorData/runtime-misses.tsv","line:2"),
                new("dialogue","Open","event:show-text","data/Map001.json","A"),
                new("menu","Open","event:show-choices","data/Map001.json","B"),
                new("ui","Open","Items:name","data/Items.json","C"),
                new("description","Open","Items:description","data/Items.json","D"),
                new("ui","Close","Items:name","data/Items.json","E"),
                new("ui","Rose","Items:name","data/Items.json","F"),
                new("dialogue","Next",branchB,"LiveTranslatorData/runtime-misses.tsv","line:3"),
                new("ui","Secret",RenPyNativeLanguageContext.Scope("english",""),"example","X"),
                new("ui","Test","System:terms","data/System.json","Y"),
            ];
            Assert.Equal(restored,cache.RecallCatalog(rows,"en","zh-CN",default));
            Assert.Equal(1+restored,cache.Count);
            Assert.Equal(0,cache.RecallCatalog(rows,"en","zh-CN",default));
            Assert.True(cache.TryGetEntry("en","zh-CN","dialogue",branchA,"Open",out var exact));
            Assert.Equal("开门",exact.Text);
            Assert.Equal(TranslationResultQuality.Curated,exact.Quality);
            Assert.True(cache.TryGetEntry("en","zh-CN","ui","","Close",out var active));
            Assert.Equal("收起",active.Text);
            Assert.False(cache.TryGet("en","zh-CN","dialogue",branchB,"Open",out _));
            Assert.False(cache.TryGet("en","zh-CN","dialogue",branchB,"Next",out _));
            Assert.False(cache.TryGet("en","zh-CN","ui","","Rose",out _));
            Assert.False(cache.TryGet("en","zh-CN","ui","","Test",out _));
            Assert.Equal(1+restored,cache.Count);
            Assert.Equal(bytes,File.ReadAllBytes(path));
        }
        finally { GameLibrary.IsolatedRoot.Value = originalRoot; }
    }

    private sealed class NeverCalled : ITranslationProvider
    {
        internal int Calls;
        public string DisplayName => "Isolated role protocol test";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("Unexpected uncached call");
        }
    }
}
