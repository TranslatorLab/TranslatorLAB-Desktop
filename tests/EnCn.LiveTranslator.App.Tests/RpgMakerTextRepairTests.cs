using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RpgMakerTextRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rpgmaker-text-repair-" + Guid.NewGuid().ToString("N"));
    private string CachePath => Path.Combine(_root, "LiveTranslatorData", "translations.json");
    private string Backups => Path.Combine(_root, "LiveTranslatorData", "rpgmaker-text-repairs");

    [Theory]
    [InlineData(@"\.[Are you ready?]")]
    [InlineData("[Wait!]")]
    [InlineData("[もう帰る？]")]
    public void BracketedDialogueReachesOfflineModelWithFrameIntact(string source)
    {
        var p=RenPyTextProtector.Protect(source,rpgMakerSyntax:true);
        var plan=OfflineTextPlan.Create([new("m","dialogue",p.Text,ProtectedPlaceholderPrefix:p.PlaceholderPrefix)],
            sourceLanguage:"en",targetLanguage:"zh-CN");
        Assert.Equal(source[(source.IndexOf('[')+1)..^1],Assert.Single(plan.Texts));
        var msg=plan.Restore(["准备好了"])["m"];
        Assert.Equal(source[..(source.IndexOf('[')+1)]+"准备好了]",RenPyTextProtector.Restore(msg,p));
        Assert.Null(RenPyTextProtector.Restore(msg.Replace("准备好了","插入]额外["),p));
        Assert.Null(RenPyTextProtector.Restore(msg.Replace("准备好了",@"插入\V[8]"),p));
    }

    [Theory]
    [InlineData(@"\V[12]")]
    [InlineData(@"\Plugin[Open the door.]")]
    [InlineData("[actor.name]")]
    [InlineData("[image.png]")]
    [InlineData("[hero]")]
    [InlineData("[stats[index]]")]
    public void OpaqueBracketArgumentsStayProtected(string text)
    {
        var p=RenPyTextProtector.Protect(text,rpgMakerSyntax:true);
        Assert.Equal(text,Assert.Single(p.Tokens.Values));
    }

    [Theory]
    [InlineData(@"\fbWho else?", @"\fb", "Who else?")]
    [InlineData(@"\FIHello", @"\FI", "Hello")]
    [InlineData(@"\frReset", @"\fr", "Reset")]
    [InlineData(@"\fBWait", @"\fB", "Wait")]
    public void FontPrefixesDoNotConsumeVisibleWords(string source, string control, string visible)
    {
        var item = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Equal([control], item.Tokens.Values);
        Assert.Equal("__RPT_0000__" + visible, item.Text);
        Assert.Equal(control + "已翻译", RenPyTextProtector.Restore("__RPT_0000__已翻译", item));
    }

    [Theory]
    [InlineData(@"\n<Tired Girl>")]
    [InlineData(@"\NC<Tired Girl>")]
    [InlineData(@"\nr<Tired Girl>")]
    [InlineData(@"\N1<Tired Girl>")]
    [InlineData(@"\ND5<Tired Girl>")]
    [InlineData(@"\NDC<Tired Girl>")]
    [InlineData(@"\NTR<Tired Girl>")]
    public void NameBoxExposesDisplayNameWhileProtectingItsFrame(string source)
    {
        var item = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Equal(2, item.Tokens.Count);
        Assert.Equal("__RPT_0000__Tired Girl__RPT_0001__", item.Text);
        Assert.Equal(source.Replace("Tired Girl", "疲惫的女孩"),
            RenPyTextProtector.Restore(item.Text.Replace("Tired Girl", "疲惫的女孩"), item));
        Assert.Null(RenPyTextProtector.Restore(item.Text.Replace("Tired Girl", "姓名>"), item));
        Assert.Null(RenPyTextProtector.Restore(item.Text.Replace("Tired Girl", @"姓名\V[999]"), item));
    }

    [Fact]
    public void NameBoxKeepsInnerVariablesColorsAndFontControls()
    {
        const string source = @"\n<\C[2]\fbGuard \V[1]\C[0]>Hello \N[2] %1 ${hero.name}";
        var item = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Contains("Guard", item.Text);
        Assert.DoesNotContain("hero.name", item.Text);
        Assert.Equal(source.Replace("Guard", "守卫").Replace("Hello", "你好"),
            RenPyTextProtector.Restore(item.Text.Replace("Guard", "守卫").Replace("Hello", "你好"), item));
    }

    [Theory]
    [InlineData(@"\n<\N[2]>")]
    [InlineData(@"\n<portrait.png>")]
    [InlineData(@"\FN<fonts/game.ttf>")]
    [InlineData(@"\FRAME[portrait.png]")]
    [InlineData(@"\UNKNOWN[img/face]")]
    [InlineData(@"\RESOURCE<voice.ogg>")]
    public void VariablesResourcesAndUnknownCommandsRemainOpaque(string source)
    {
        var item = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Equal([source], item.Tokens.Values);
        Assert.Equal(source, RenPyTextProtector.Restore(item.Text, item));
    }

    [Fact]
    public void RenPyDefaultAndEscapedLiteralBackslashesKeepTheirPreviousContract()
    {
        const string source = @"{b}Hello{/b} [player] \n<Alice> \fbWord";
        var item = RenPyTextProtector.Protect(source);
        Assert.False(item.RpgMakerSyntax);
        Assert.Contains(@"\n<Alice>", item.Tokens.Values);
        Assert.Contains(@"\fbWord", item.Tokens.Values);
        Assert.Equal(source.Replace("Hello", "你好"), RenPyTextProtector.Restore(item.Text.Replace("Hello", "你好"), item));
        var literal = RenPyTextProtector.Protect(@"\\fbWho", rpgMakerSyntax: true);
        Assert.Equal([@"\\"], literal.Tokens.Values);
        Assert.Contains("fbWho", literal.Text);
        Assert.False(RpgMakerTextSyntax.HasLegacyProtectionResidue(@"\\fbWho", @"\\fbWho", "zh-CN"));
    }

    [Theory]
    [InlineData(@"\fbWho else?", @"\fbWho还有谁？")]
    [InlineData(@"\fiProbably.", @"\fiProbably。")]
    [InlineData(@"\n<Tired Girl>", @"\n<Tired Girl>")]
    public void ResponseGuardRejectsVisibleEnglishProseAndUntranslatedRoleLabels(string source, string target)
    {
        Assert.True(RpgMakerTextSyntax.HasLegacyProtectionResidue(source, target, "zh-CN"));
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleText(source, target, "zh-CN"));
    }

    [Fact]
    public void LegacyResidueDoesNotRequireWordBoundaryButNewBrandGuardRemainsConservative()
    {
        const string source = @"\fbYOU start here";
        const string joined = @"\fbYOUYou can start here.";
        Assert.True(RpgMakerTextSyntax.HasLegacyProtectionResidue(source, joined, "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleText(source, joined, "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleText(@"\fbSteam", @"\fbSteam", "zh-CN"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void MigrationQuarantinesJoinedLegacyFontTokenAfterExactBackup(int quality)
    {
        const string source = @"\fbYOU start here";
        var original = WriteCache(new() { [Key(source)] = @"\fbYOUYou can start here." },
            new() { [Key(source)] = (TranslationResultQuality)quality });
        var cache = new TranslationCache(CachePath, repairRpgMakerText: true);
        Assert.Equal(1, cache.RejectedRpgMakerEntryCount);
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", source, out _));
        Assert.Equal(original, File.ReadAllBytes(CachePath));
        Assert.Equal(original, File.ReadAllBytes(Assert.IsType<string>(cache.RpgMakerRepairBackupPath)));
    }

    [Theory]
    [InlineData(@"\fbSteam", @"\fbSteam", "zh-CN")]
    [InlineData(@"\n<John Smith>", @"\n<John Smith>", "zh-CN")]
    [InlineData(@"\fbWho else?", @"\fbQui d'autre ?", "fr")]
    [InlineData(@"\fbWho else?", @"\fb还有谁？", "zh-CN")]
    [InlineData(@"\n<\N[2]>", @"\n<\N[2]>", "zh-CN")]
    public void ResponseGuardAllowsNamesBrandsOtherTargetsAndCorrectedText(string source, string target, string language) =>
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleText(source, target, language));

    [Fact]
    public async Task MigrationRequiresEngineOptInAndBacksUpBeforeRemovingOnlyExplicitGeneratedResidue()
    {
        var entries = new Dictionary<string, string>
        {
            [Key(@"\fbWho else?")] = @"\fbWho还有谁？",
            [Key(@"\n<Tired Girl>")] = @"\n<Tired Girl>",
            [Key(@"\fbHello")] = @"\fb你好",
            [Key(@"\fiCurated term")] = @"\fiCurated 词条",
            [Key(@"\frUnproven")]=@"\frUnproven",
            [Key(@"\fbWho else?", "fr")] = @"\fbWho d'autre ?",
        };
        var qualities = new Dictionary<string, TranslationResultQuality>
        {
            [Key(@"\fbWho else?")] = TranslationResultQuality.MachineDraft,
            [Key(@"\n<Tired Girl>")] = TranslationResultQuality.CodexFinal,
            [Key(@"\fbHello")] = TranslationResultQuality.CodexFinal,
            [Key(@"\fiCurated term")] = TranslationResultQuality.Curated,
            [Key(@"\fbWho else?", "fr")] = TranslationResultQuality.CodexFinal,
        };
        var original = WriteCache(entries, qualities, bom: true);
        var untouched = new TranslationCache(CachePath);
        Assert.Equal(0, untouched.RejectedRpgMakerEntryCount);
        Assert.True(untouched.TryGet("en", "zh-CN", "dialogue", @"\fbWho else?", out _));
        Assert.False(Directory.Exists(Backups));
        var repaired = new TranslationCache(CachePath, repairRpgMakerText: true);
        Assert.Equal(2, repaired.RejectedRpgMakerEntryCount);
        Assert.True(repaired.UsesRpgMakerTextSyntax);
        Assert.Equal(original, File.ReadAllBytes(CachePath));
        Assert.Equal(original, File.ReadAllBytes(Assert.IsType<string>(repaired.RpgMakerRepairBackupPath)));
        Assert.False(repaired.TryGet("en", "zh-CN", "dialogue", @"\fbWho else?", out _));
        Assert.False(repaired.TryGet("en", "zh-CN", "dialogue", @"\n<Tired Girl>", out _));
        foreach (var text in new[] { @"\fbHello", @"\fiCurated term", @"\frUnproven" })
            Assert.True(repaired.TryGet("en", "zh-CN", "dialogue", text, out _));
        Assert.True(repaired.TryGet("en", "fr", "dialogue", @"\fbWho else?", out _));
        await repaired.SavePendingAsync(default);
        using var persisted = JsonDocument.Parse(File.ReadAllBytes(CachePath));
        Assert.Equal(2, persisted.RootElement.GetProperty("rpgMakerTextSyntaxVersion").GetInt32());
        var again = new TranslationCache(CachePath, repairRpgMakerText: true);
        Assert.Equal(0, again.RejectedRpgMakerEntryCount);
        Assert.Null(again.RpgMakerRepairBackupPath);
        Assert.Single(Directory.GetFiles(Backups));
    }

    [Fact]
    public void BackupConflictAbortsWithoutTouchingOriginalOrPriorBackup()
    {
        var original = WriteCache(new() { [Key(@"\fbWho?")] = @"\fbWho？" });
        Directory.CreateDirectory(Backups);
        var backup = Path.Combine(Backups, "translations-" + Convert.ToHexString(SHA256.HashData(original)) + ".json.backup");
        File.WriteAllText(backup, "prior unrelated content");
        Assert.Throws<IOException>(() => new TranslationCache(CachePath, repairRpgMakerText: true));
        Assert.Equal(original, File.ReadAllBytes(CachePath));
        Assert.Equal("prior unrelated content", File.ReadAllText(backup));
        Assert.Empty(Directory.GetFiles(Backups, "*.tmp"));
    }

    [Fact]
    public void BlockedBackupDirectoryAbortsAndMatchingBackupCanBeReused()
    {
        var original = WriteCache(new() { [Key(@"\fbWho?")] = @"\fbWho？" });
        File.WriteAllText(Backups, "blocked");
        Assert.ThrowsAny<IOException>(() => new TranslationCache(CachePath, repairRpgMakerText: true));
        Assert.Equal(original, File.ReadAllBytes(CachePath));
        File.Delete(Backups);
        var first = new TranslationCache(CachePath, repairRpgMakerText: true);
        var second = new TranslationCache(CachePath, repairRpgMakerText: true);
        Assert.Equal(1, first.RejectedRpgMakerEntryCount);
        Assert.Equal(first.RpgMakerRepairBackupPath, second.RpgMakerRepairBackupPath);
        Assert.Single(Directory.GetFiles(Backups));
    }

    [Fact]
    public void VersionTwoRepairsOnlyGeneratedOpaqueNarrationAndKeepsVersionOneBrands()
    {
        const string text=@"\.[What happened?]";
        const string brand=@"\fbSteam";
        const string manual="[Keep this.]";
        var bytes=WriteCache(new(){[Key(text)]=text,[Key(brand)]=brand,[Key(manual)]=manual},
            new(){[Key(text)]=TranslationResultQuality.MachineDraft,[Key(brand)]=TranslationResultQuality.CodexFinal,
                [Key(manual)]=TranslationResultQuality.Curated},marker:1);
        var cache=new TranslationCache(CachePath,repairRpgMakerText:true);
        Assert.Equal(1,cache.RejectedRpgMakerEntryCount);
        Assert.Equal(bytes,File.ReadAllBytes(cache.RpgMakerRepairBackupPath!));
        Assert.False(cache.TryGet("en","zh-CN","dialogue",text,out _));
        Assert.True(cache.TryGet("en","zh-CN","dialogue",brand,out _));
        Assert.True(cache.TryGet("en","zh-CN","dialogue",manual,out _));
    }

    [Fact]
    public async Task MigrationMarkerPreventsRequarantiningNewLegitimateBrandsAndSurvivesOrdinarySave()
    {
        WriteCache(new() { [Key(@"\fbSteam")] = @"\fbSteam" }, marker: 1);
        var cache = new TranslationCache(CachePath, repairRpgMakerText: true);
        Assert.Equal(0, cache.RejectedRpgMakerEntryCount);
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", @"\fbSteam", out _));
        await new TranslationCache(CachePath).SaveAsync(default);
        using var saved = JsonDocument.Parse(File.ReadAllBytes(CachePath));
        Assert.Equal(1, saved.RootElement.GetProperty("rpgMakerTextSyntaxVersion").GetInt32());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task BadStreamingTextNeverReachesWaiterCacheOrProgressBeforeCorrectedText(int quality)
    {
        var provider = new GatedProvider((TranslationResultQuality)quality);
        var cache = new TranslationCache(CachePath, repairRpgMakerText: true);
        await using var coordinator = new TranslationCoordinator(cache, provider,
            new AppSettings { PrimaryTranslationEngine = "test",  SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 }, minimumRequestInterval: TimeSpan.Zero);
        try
        {
            var request = coordinator.RequestAsync("dialogue", @"\fbWho else?");
            await provider.BadEmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(request.IsCompleted);
            Assert.False(cache.TryGet("en", "zh-CN", "dialogue", @"\fbWho else?", out _));
            Assert.Equal(0, coordinator.ProgressSnapshot.TranslatedLines);
            provider.Release.TrySetResult();
            Assert.Equal(@"\fb还有谁？", await request.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { provider.Release.TrySetResult(); }
    }

    private byte[] WriteCache(Dictionary<string, string> entries, Dictionary<string, TranslationResultQuality>? qualities = null,
        int marker = 0, bool bom = false)
    {
        qualities ??= entries.Keys.ToDictionary(key => key, _ => TranslationResultQuality.CodexFinal);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, revision = 10, entries, qualities, rpgMakerTextSyntaxVersion = marker });
        if (bom) bytes = Encoding.UTF8.GetPreamble().Concat(bytes).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        File.WriteAllBytes(CachePath, bytes);
        return bytes;
    }

    private static string Key(string text, string target = "zh-CN") => TranslationCache.Key("en", target, "dialogue", text);

    [Fact]
    public async Task ConfirmedNamesReachProviderContextWithoutChangingCacheIdentityOrAmbiguousWords()
    {
        var cache = new TranslationCache(CachePath, repairRpgMakerText: true);
        cache.Publish("en", "zh-CN", "name", "", "Alice", "爱丽丝", TranslationResultQuality.Curated, false);
        cache.Publish("en", "zh-CN", "name", "", "Will", "威尔", TranslationResultQuality.Curated, false);
        var provider = new NameContextProvider();
        await using var coordinator = new TranslationCoordinator(cache, provider,
            new AppSettings { PrimaryTranslationEngine = "test",  SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 }, minimumRequestInterval: TimeSpan.Zero);
        const string text = "Alice and Will are waiting.";
        Assert.Equal("爱丽丝和威尔正在等候。", await coordinator.RequestAsync("dialogue", text, "original scene", nodeId: "node-7")
            .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("Alice = 爱丽丝", provider.Item!.Context);
        Assert.Contains("original scene", provider.Item.Context);
        Assert.DoesNotContain("Will = 威尔", provider.Item.Context);
        Assert.Equal("node-7", provider.Item.NodeId);
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "original scene", text, out _));
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", provider.Item.Context, text, out _));
    }

    [Fact]
    public async Task LiveNarrationSurvivesCoordinatorAndCacheRoundTrip()
    {
        const string source=@"\.[Wait for me!]";
        var cache=new TranslationCache(CachePath,repairRpgMakerText:true);
        var provider=new NarrationProvider();
        await using var coordinator=new TranslationCoordinator(cache,provider,
            new AppSettings{PrimaryTranslationEngine="test",SourceLanguage="en",TargetLanguage="zh-CN",WorkerParallelism=1},
            minimumRequestInterval:TimeSpan.Zero);
        Assert.Equal(@"\.[等我！]",await coordinator.RequestAsync("dialogue",source).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Wait for me!",provider.Received);
        await cache.SavePendingAsync(default);
        var reload=new TranslationCache(CachePath,repairRpgMakerText:true);
        Assert.True(reload.TryGet("en","zh-CN","dialogue",source,out var value));
        Assert.Equal(@"\.[等我！]",value);
    }

    private sealed class NarrationProvider : ITranslationProvider
    {
        public string? Received {get;private set;}
        public string DisplayName=>"Narration fixture";
        public TimeSpan MinimumRequestInterval(AppSettings settings)=>TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token)
        {
            var plan=OfflineTextPlan.Create(items,sourceLanguage:"en",targetLanguage:"zh-CN");
            Received=Assert.Single(plan.Texts);
            return Task.FromResult<IReadOnlyDictionary<string,string>>(plan.Restore(["等我！"]));
        }
    }

    private sealed class NameContextProvider : ITranslationProvider
    {
        public TranslationRequestItem? Item { get; private set; }
        public string DisplayName => "offline name context probe";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken token)
        {
            Item = Assert.Single(items);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(items.ToDictionary(item => item.Id, _ => "爱丽丝和威尔正在等候。"));
        }
    }

    private sealed class GatedProvider(TranslationResultQuality quality) : IStreamingTranslationProvider, ITranslationProviderResultQuality
    {
        public TaskCompletionSource BadEmitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string DisplayName => "offline RPG Maker quality probe";
        public TranslationResultQuality DefaultResultQuality => quality;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken token) => TranslateStreamingAsync(items, settings, progress, null, token);
        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, Action<TranslationProviderItem>? completed, CancellationToken token)
        {
            Assert.All(items, item => Assert.Equal("__RPT_0000__Who else?", item.Text));
            foreach (var item in items) completed?.Invoke(new(item.Id, "__RPT_0000__Who还有谁？", quality));
            BadEmitted.TrySetResult();
            await Release.Task.WaitAsync(token);
            foreach (var item in items) completed?.Invoke(new(item.Id, "__RPT_0000__还有谁？", quality));
            return items.ToDictionary(item => item.Id, _ => "__RPT_0000__还有谁？");
        }
    }

    public void Dispose()
    {
        var root = Path.GetFullPath(_root);
        if (!root.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(root).StartsWith("rpgmaker-text-repair-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected fixture cleanup path.");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
