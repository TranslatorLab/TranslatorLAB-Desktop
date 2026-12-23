using System.Text;
using System.Text.Json;
using TranslatorLab.App;
using TranslatorLab.Shared;

namespace TranslatorLab.App.Tests;

public sealed class RenPyInterpolationAdmissionTests
{
    [Theory]
    [InlineData("{color=#f00}{size=+40}Warning{/size}{vspace=40}{/color} 12",
        "{{color=#f00}}{{size=+40}}Warning{{/size}}{{vspace=40}}{{/color}} {0}")]
    [InlineData("{#file_time}{#weekday}Warning 24 {#month}12 05:48",
        "{{#file_time}}{{#weekday}}Warning {0} {{#month}}{1} {2}:{3}")]
    [InlineData("{b}{size=-13}{alpha=1}{color=ff2e6e}Warning 7{/color}{/alpha}{/size}{/b}",
        "{{b}}{{size=-13}}{{alpha=1}}{{color=ff2e6e}}Warning {0}{{/color}}{{/alpha}}{{/size}}{{/b}}")]
    [InlineData("{#slot2}{color=[palette[1]]}Warning 3{/color} [hero]",
        "{{#slot2}}{{color=[palette[1]]}}Warning {0}{{/color}} [hero]")]
    public void NumericUiTagsStayOpaqueFromNormalizationThroughRendering(string visible, string expected)
    {
        var template = RuntimeTextSource.Normalize("ui", visible);
        Assert.Equal(expected, template);
        Assert.Equal(template, RuntimeTextSource.Normalize("ui", template));
        var masked = RenPyTextProtector.Protect(template, renPySyntax: true);
        Assert.DoesNotContain("{", masked.Text);
        Assert.DoesNotContain("}", masked.Text);
        Assert.DoesNotContain("color", masked.Text);
        Assert.DoesNotContain("#", masked.Text);
        Assert.Contains("Warning", masked.Text);
        Assert.All(masked.Tokens.Values, token => Assert.NotEqual("{{", token));
        var restored = RenPyTextProtector.Restore(masked.Text.Replace("Warning", "警告"), masked);
        Assert.Equal(template.Replace("Warning", "警告"), restored);
        Assert.True(RuntimeTextTemplate.TryApply(template, restored, visible, out var rendered));
        Assert.Equal(visible.Replace("Warning", "警告"), rendered);
    }

    [Theory]
    [InlineData("{{color=#f00}}Warning{{/color}}", "{{颜色为红色}警告{{/color}}")]
    [InlineData("{{#file_time}}{{#weekday}}Day {0}", "{{#file_time}}{{#周几}}星期 {0}")]
    [InlineData("{{size=+40}}Warning{{/size}}", "{{size=+4}}警告{{/size}}")]
    [InlineData("{{b}}{{i}}Warning{{/i}}{{/b}}", "{{i}}{{b}}警告{{/i}}{{/b}}")]
    [InlineData("{{color=#f00}}Warning {0}{{/color}}", "{{color=#f00}}警告 {1}{{/color}}")]
    [InlineData("{{color=#f00}}Warning {0}{{/color}}", "{{color=#f00}}警告 {0}{{/color}}}")]
    [InlineData("{{color=[theme}}Warning", "{{color=[theme}}警告")]
    [InlineData("Warning {0}", "{{vspace=40}}警告 {0}")]
    public void DamagedDoubledControlsFailProviderAndDraftAdmission(string source, string translated)
    {
        Assert.False(RenPyTextProtector.HasSameRenPyControls(source, translated));
        Assert.False(CreatorReview.Safe(source,translated));
        using var temporary = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temporary.Path,"translations.json"),
            new RenPyNativeTranslationStore(Path.Combine(temporary.Path,"game"),"en","zh-CN"));
        Assert.False(cache.CanPublishChapterLine("en","zh-CN","ui","",source,translated));
        Assert.False(cache.Publish("en","zh-CN","ui","",source,translated,
            TranslationResultQuality.MachineDraft,true).CandidateAccepted);
    }

    [Theory]
    [InlineData("{{literal}}")]
    [InlineData("{{literal}")]
    [InlineData("{{literal words}}")]
    [InlineData("{{size=40}")]
    [InlineData("{{#not an identifier}}")]
    public void EscapedProseRemainsTranslatable(string source)
    {
        var masked = RenPyTextProtector.Protect(source,renPySyntax:true);
        Assert.Equal("{{", Assert.Single(masked.Tokens.Values));
        Assert.Equal("{{文字}}", RenPyTextProtector.Restore(masked.Tokens.Keys.Single()+"文字}}",masked));
    }

    [Fact]
    public async Task OnlyBrokenRenPyUiDraftsAreQuarantinedAndOldMemoryRemainsReadOnly()
    {
        using var temporary = new TemporaryDirectory();
        var previous = GameLibrary.IsolatedRoot.Value;
        GameLibrary.IsolatedRoot.Value = Path.Combine(temporary.Path, "library");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(temporary.Path,"fixture")).FullName;
            var game = Directory.CreateDirectory(Path.Combine(root,"game")).FullName;
            var exe = Path.Combine(root,"Sample.exe");
            File.WriteAllText(exe,"fixture");
            File.WriteAllText(Path.Combine(game,"script.rpy"),"label start:\n    return\n");
            var library = new GameLibrary(new GameInfo(GameEngineKind.RenPy,exe,root,game,"fixture"),default);
            Directory.CreateDirectory(library.Data);
            const string source = "{{color=#f00}}Warning {0}{{/color}}";
            const string damaged = "{{颜色}}警告 {0}{{/color}}";
            const string corrected = "{{color=#f00}}警告 {0}{{/color}}";
            string Key(string context) => TranslationCache.Key("en","zh-CN","ui",context,source);
            var entries = new[] { "draft","curated","final","unknown" }.ToDictionary(Key, _ => damaged);
            var qualities = new Dictionary<string,int> { [Key("draft")]=0, [Key("curated")]=200, [Key("final")]=100 };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=1,entries,qualities});
            var path = Path.Combine(library.Data,"translations.json");
            var memory = Path.Combine(library.Data, "memory-" + GameLibrary.Hash("en\u001ezh-CN\u001e") + ".json");
            File.WriteAllBytes(path,bytes);
            File.WriteAllBytes(memory,bytes);
            Assert.True(new TranslationCache(path).TryGet("en","zh-CN","ui","draft",source,out _));
            Assert.Equal(0, TranslationCache.OpenLibrary(library,"en","fr",default).RejectedDraftErrorCount);
            var cache = TranslationCache.OpenLibrary(library,"en","zh-CN",default);
            Assert.Equal(1,cache.RejectedDraftErrorCount);
            Assert.Equal(bytes,File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(library.Data,"language-repairs")))));
            Assert.False(cache.TryGet("en","zh-CN","ui","draft",source,out _));
            foreach (var context in new[] { "curated","final","unknown" })
            {
                Assert.True(cache.TryGet("en","zh-CN","ui",context,source,out var value));
                Assert.Equal(damaged,value);
                Assert.False(cache.Publish("en","zh-CN","ui",context,source,corrected,
                    TranslationResultQuality.MachineDraft,true).CandidateAccepted);
            }
            Assert.True(cache.Publish("en","zh-CN","ui","draft",source,corrected,
                TranslationResultQuality.MachineDraft,true).CandidateAccepted);
            await cache.SavePendingAsync(default);
            Assert.Equal(bytes,File.ReadAllBytes(memory));
            var reopened = TranslationCache.OpenLibrary(library,"en","zh-CN",default);
            Assert.Equal(0,reopened.RejectedDraftErrorCount);
            Assert.True(reopened.TryGet("en","zh-CN","ui","draft",source,out var replacement));
            Assert.Equal(corrected,replacement);
        }
        finally { GameLibrary.IsolatedRoot.Value=previous; }
    }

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
