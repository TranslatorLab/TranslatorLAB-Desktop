using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RenPyInterpolationAdmissionTests
{
    [Theory]
    [InlineData("Hello", "你好{w=5}")]
    [InlineData("Hello", "你好{a=jump:elsewhere}点这里{/a}")]
    [InlineData("Hello", "你好{size=72}")]
    [InlineData("Hello", "你好{")]
    [InlineData("Hello", "你好{}")]
    [InlineData("Hello {b}there{/b}", "你好__RPT_0000__朋友__RPT_0001__{nw}")]
    [InlineData("Hello", "你好，[主角]！")]
    [InlineData("Hello [mc]", "你好__RPT_0000__[主角]")]
    [InlineData("Hello [mc]", "你好__RPT_0000__[mc]")]
    [InlineData("Hello [mc]", "你好[[mc]")]
    [InlineData("Hello", "你好[主角")]
    public void OwnedRenPyProviderResultsCannotInventOrEscapeExpressions(string source, string result)
    {
        var protectedText = RenPyTextProtector.Protect(source, renPySyntax: true);
        Assert.Null(RenPyTextProtector.Restore(result, protectedText));
    }

    [Theory]
    [InlineData("Hello {w=1}", "你好{w=2}")]
    [InlineData("{i}Hello{/i}", "你好")]
    [InlineData("{i}Hello{/i}", "{/i}你好{i}")]
    [InlineData("{b}Hello{/b}", "{{b}你好{/b}")]
    [InlineData("Hello", "你好{image=side.png}")]
    [InlineData("{a=[url]}Open{/a}", "{a=elsewhere}打开{/a}[url]")]
    public async Task DamagedTagCannotReachOwnedCacheOrNativeExport(string source,string result)
    {
        using var temporary=new TemporaryDirectory();
        var store=new RenPyNativeTranslationStore(Path.Combine(temporary.Path,"game"),"en","zh-CN");
        var cache=new TranslationCache(Path.Combine(temporary.Path,"translations.json"),store);
        Assert.False(cache.TrySetIfAbsent("en","zh-CN","dialogue","",source,result));
        var key=TranslationCache.Key("en","zh-CN","dialogue",source);
        await store.SaveAsync(new Dictionary<string,string>{[key]=result},
            new Dictionary<string,TranslationResultQuality>(),new Dictionary<string,string>(),1,default);
        Assert.Equal(1,store.LastSaveDiagnostics.SkippedEntryCount);
        Assert.False(CreatorReview.Safe(source,result));
    }

    [Fact]
    public void OtherEngineAndBrowserProseRetainsExistingBracketBehavior()
    {
        var protectedText = RenPyTextProtector.Protect("Hello");
        Assert.Equal("你好[主角]", RenPyTextProtector.Restore("你好[主角]", protectedText));
        using var temporary = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temporary.Path, "translations.json"));
        cache.Set("en", "zh-CN", "dialogue", "Hello", "你好[主角]");
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "Hello", out var result));
        Assert.Equal("你好[主角]", result);
    }

    [Theory]
    [InlineData("Hello", "你好{{字面文字}")]
    [InlineData("Hello {i}[mc]{/i}{w=.2}", "你好 {i}[mc]{/i}{w=.2}")]
    [InlineData("Hello {a=player's page}link{/a}", "你好 {a=player's page}链接{/a}")]
    [InlineData("Hello {color=[pal['}']]}X{/color}", "你好 {color=[pal['}']]}X{/color}")]
    [InlineData("Hello", "你好[[主角]")]
    [InlineData("Hello [[literal]", "你好[[主角]")]
    [InlineData("Hello [[[mc]]", "你好[[[mc]]")]
    [InlineData("Hello [mc]", "你好[mc]")]
    [InlineData("Hello [主角]", "你好[主角]")]
    [InlineData("Hello [players[index]!q]", "你好[players[index]!q]")]
    [InlineData("Hello [stats['a]b']:>10]", "你好[stats['a]b']:>10]")]
    [InlineData("Hello [stats[\"a]b\"]!r]", "你好[stats[\"a]b\"]!r]")]
    [InlineData("Hello [stats['''a]b''']!q]", "你好[stats['''a]b''']!q]")]
    [InlineData("Hello [stats['a\\\'b']]", "你好[stats['a\\\'b']]")]
    [InlineData("Hello [func(data[2], ']')!q]", "你好[func(data[2], ']')!q]")]
    [InlineData("Hello [({'a': 1})['a']]", "你好[({'a': 1})['a']]")]
    [InlineData("Hello [mc:']", "你好[mc:']")]
    [InlineData("Hello [mc] [friend]", "你好[friend] [mc]")]
    public void InterpolationPairGuardPreservesEscapesFormatsAndExistingExpressions(string source, string result)
    {
        Assert.True(RenPyTextProtector.HasSameRenPyControls(source, result));
        var protectedText = RenPyTextProtector.Protect(source, renPySyntax: true);
        Assert.Equal(source.Replace("Hello", "你好"), RenPyTextProtector.Restore(
            protectedText.Text.Replace("Hello", "你好"), protectedText));
    }

    [Theory]
    [InlineData("Hello [mc]", "你好[主角]")]
    [InlineData("Hello [mc]", "你好[[mc]")]
    [InlineData("Hello [[mc]", "你好[mc]")]
    [InlineData("Hello [mc]", "你好[mc][mc]")]
    [InlineData("Hello [players[index]!q]", "你好[players[主角]!q]")]
    [InlineData("Hello [mc:>10]", "你好[mc:>20]")]
    [InlineData("Hello [func()", "你好[func()")]
    public void InterpolationPairGuardRejectsChangedOrMalformedExpressionsWithoutEvaluation(string source, string result)
    {
        Assert.False(RenPyTextProtector.HasSameRenPyControls(source, result));
    }

    [Fact]
    public void OwnedRenPyProviderRoundTripKeepsLiteralBracketTranslation()
    {
        var protectedText = RenPyTextProtector.Protect("Hello [[literal] [mc]", renPySyntax: true);
        Assert.Equal("你好 [[主角] [mc]", RenPyTextProtector.Restore(
            protectedText.Text.Replace("Hello", "你好").Replace("literal", "主角"), protectedText));
    }

    [Fact]
    public void OwnedCacheRejectsUnsafePublicationWithoutDisplacingValidEntryOrNotifyingReady()
    {
        using var temporary = new TemporaryDirectory();
        var store = new RenPyNativeTranslationStore(Path.Combine(temporary.Path, "game"), "en", "zh-CN");
        var cache = new TranslationCache(Path.Combine(temporary.Path, "data", "translations.json"), store);
        cache.Set("en", "zh-CN", "dialogue", "Hello [mc]", "你好[mc]");
        var revision = cache.Revision;
        var notifications = new List<CacheTranslationPublication>();
        using var observation = cache.SubscribeDisplayableTranslations("en", "zh-CN", notifications.Add);
        var result = cache.Publish("en", "zh-CN", "dialogue", "", "Hello [mc]", "你好[主角]",
            TranslationResultQuality.Curated, replaceEqualQuality: true);
        Assert.False(result.CandidateAccepted);
        Assert.False(result.StateChanged);
        Assert.Equal("你好[mc]", result.Translation);
        Assert.Equal(revision, cache.Revision);
        Assert.Empty(notifications);
        Assert.False(cache.TrySetIfAbsent("en", "zh-CN", "dialogue", "", "Plain", "[主角]"));
        cache.Set("en", "zh-CN", "dialogue", "Other", "[主角]");
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", "Other", out _));
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void LegacyOwnedCacheUnsafeEntriesStayPreservedButCannotSatisfyCurrentOrReady()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var badKey = TranslationCache.Key("en", "zh-CN", "dialogue", "Hello [mc]");
        var goodKey = TranslationCache.Key("en", "zh-CN", "dialogue", "Goodbye [mc]");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new {
            version = 5,
            entries = new Dictionary<string, string> { [badKey] = "你好[主角]", [goodKey] = "再见[mc]" },
            qualities = new Dictionary<string, TranslationResultQuality> { [badKey] = TranslationResultQuality.Curated,
                [goodKey] = TranslationResultQuality.CodexFinal }
        });
        File.WriteAllBytes(path, bytes);
        var cache = new TranslationCache(path, new RenPyNativeTranslationStore(Path.Combine(temporary.Path, "game"), "en", "zh-CN"));
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", "Hello [mc]", out _));
        Assert.False(cache.TryGetEntry("en", "zh-CN", "dialogue", "Hello [mc]", out _));
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "Goodbye [mc]", out var good));
        Assert.Equal("再见[mc]", good);
        using var observation = cache.SubscribeDisplayableTranslations("en", "zh-CN", _ => { });
        Assert.DoesNotContain(badKey, observation.InitiallyDisplayableKeys);
        Assert.Contains(goodKey, observation.InitiallyDisplayableKeys);
        Assert.Equal(2, cache.Count); // Preserved in memory, not silently deleted.
        Assert.Equal(bytes, File.ReadAllBytes(path));
        var replacement = cache.Publish("en", "zh-CN", "dialogue", "", "Hello [mc]", "你好[mc]",
            TranslationResultQuality.MachineDraft, replaceEqualQuality: true);
        Assert.True(replacement.CandidateAccepted); // Unsafe legacy Curated must not block repair.
        Assert.True(cache.TryGetEntry("en", "zh-CN", "dialogue", "Hello [mc]", out var repaired));
        Assert.Equal("你好[mc]", repaired.Text);
        Assert.Equal(bytes, File.ReadAllBytes(path)); // No automatic on-disk cache migration.
    }

    [Fact]
    public async Task NativeOutputAndExportExcludeUnsafeInterpolationButPreserveMetadataAndManualSource()
    {
        using var temporary = new TemporaryDirectory();
        var game = Path.Combine(temporary.Path, "game");
        var store = new RenPyNativeTranslationStore(game, "en", "zh-CN");
        var badKey = TranslationCache.Key("en", "zh-CN", "dialogue", "Hello [mc]");
        var goodKey = TranslationCache.Key("en", "zh-CN", "dialogue", "Goodbye [mc]");
        await store.SaveAsync(new Dictionary<string, string> { [badKey] = "你好[主角]", [goodKey] = "再见[mc]" },
            new Dictionary<string, TranslationResultQuality>(), new Dictionary<string, string>(), 1, CancellationToken.None);
        var path = Path.Combine(store.ManagedDirectory, "strings.rpy");
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("new \"你好[主角]\"", text);
        Assert.Contains("new \"再见[mc]\"", text);
        Assert.Equal(1, store.LastSaveDiagnostics.SkippedEntryCount);
        var loadedStore = new RenPyNativeTranslationStore(game, "en", "zh-CN");
        Assert.Equal("你好[主角]", loadedStore.Load()!.Entries[badKey]);
        var exported = Encoding.UTF8.GetString(Assert.Single((await loadedStore.GetStandaloneSnapshotAsync()).Files).Contents);
        Assert.DoesNotContain("[主角]", exported);
        Assert.Contains("再见[mc]", exported);

        // Explicit manual content is preserved on disk, yet cannot become a
        // ready cached translation or be propagated into a standalone package.
        File.WriteAllText(path, text.Replace("new \"再见[mc]\"", "new \"再见[主人公]\""));
        var manualBytes = File.ReadAllBytes(path);
        var manualCache = new TranslationCache(Path.Combine(temporary.Path, "data", "translations.json"),
            new RenPyNativeTranslationStore(game, "en", "zh-CN"));
        Assert.False(manualCache.TryGet("en", "zh-CN", "dialogue", "Goodbye [mc]", out _));
        Assert.Equal(manualBytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("Hello", "[主角]")]
    [InlineData("Hello [mc]", "[主角]")]
    [InlineData("Hello", "{w=10}")]
    [InlineData("Hello {i}[mc]{/i}", "{nw}")]
    public async Task ActualCoordinatorRejectsInventedStreamingExpressionBeforeWaiterCacheAndProgress(string source,string extra)
    {
        using var temporary = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temporary.Path, "translations.json"),
            new RenPyNativeTranslationStore(Path.Combine(temporary.Path, "game"), "en", "zh-CN"));
        var provider = new GatedProvider(extra);
        await using var coordinator = new TranslationCoordinator(cache, provider,
            new AppSettings { PrimaryTranslationEngine = "test", SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 },
            minimumRequestInterval: TimeSpan.Zero);
        try
        {
            var request = coordinator.RequestAsync("dialogue", source);
            await provider.WrongResultEmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(request.IsCompleted);
            Assert.False(cache.TryGet("en", "zh-CN", "dialogue", source, out _));
            Assert.Equal(0, coordinator.ProgressSnapshot.TranslatedLines);
            provider.Release.TrySetResult();
            Assert.Equal(source.Replace("Hello", "你好"), await request.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(cache.TryGet("en", "zh-CN", "dialogue", source, out var corrected));
            Assert.Equal(source.Replace("Hello", "你好"), corrected);
        }
        finally { provider.Release.TrySetResult(); }
    }

    [Fact]
    public async Task RepeatedInventedInterpolationUsesOnlyBoundedRepairAndNeverBecomesNativeText()
    {
        using var temporary = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temporary.Path, "translations.json"),
            new RenPyNativeTranslationStore(Path.Combine(temporary.Path, "game"), "en", "zh-CN"));
        var provider = new FixedBadProvider();
        await using var coordinator = new TranslationCoordinator(cache, provider,
            new AppSettings { PrimaryTranslationEngine = "test", SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 },
            minimumRequestInterval: TimeSpan.Zero);
        Assert.Null(await coordinator.RequestAsync("dialogue", "Hello").WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, provider.Calls);
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", "Hello", out _));
        Assert.Null(await coordinator.RequestAsync("dialogue", "Hello").WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, provider.Calls);
        var native = Path.Combine(cache.NativeStore!.ManagedDirectory, "strings.rpy");
        Assert.False(File.Exists(native) && File.ReadAllText(native).Contains("[主角]"));
    }

    private sealed class GatedProvider(string extra) : IStreamingTranslationProvider, ITranslationProviderResultQuality
    {
        public TaskCompletionSource WrongResultEmitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string DisplayName => "controlled RenPy interpolation provider";
        public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.CodexFinal;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken token) => TranslateStreamingAsync(items, settings, progress, null, token);
        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, Action<TranslationProviderItem>? completed, CancellationToken token)
        {
            foreach (var item in items) completed?.Invoke(new(item.Id, item.Text.Replace("Hello", "你好") + extra, DefaultResultQuality));
            WrongResultEmitted.TrySetResult();
            await Release.Task.WaitAsync(token);
            foreach (var item in items) completed?.Invoke(new(item.Id, item.Text.Replace("Hello", "你好"), DefaultResultQuality));
            return items.ToDictionary(item => item.Id, item => item.Text.Replace("Hello", "你好"));
        }
    }

    private sealed class FixedBadProvider : ITranslationProvider
    {
        public int Calls;
        public string DisplayName => "controlled invalid RenPy provider";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(items.ToDictionary(item => item.Id, _ => "你好[主角]"));
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "renpy-interpolation-admission-" + Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
