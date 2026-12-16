using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RenPyNativeTranslationStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "en-cn-native-tests-" + Guid.NewGuid().ToString("N"));
    private string CachePath => Path.Combine(_root, "data", "translations.json");
    private string GameDirectory => Path.Combine(_root, "game");
    private RenPyNativeTranslationStore Store(string target = "zh-CN") => new(GameDirectory, "en", target);
    private static string Key(string source, string context = "", string kind = "dialogue", string target = "zh-CN") =>
        TranslationCache.Key("en", target, kind, context, source);
    private static string SourcePath(RenPyNativeTranslationStore store) => Path.Combine(store.ManagedDirectory, "strings.rpy");
    private static Task Save(RenPyNativeTranslationStore store, Dictionary<string, string> entries,
        Dictionary<string, TranslationResultQuality>? qualities = null,
        Dictionary<string, string>? shared = null, long revision = 1, CancellationToken token = default) =>
        store.SaveAsync(entries, qualities ?? new(), shared ?? new(), revision, token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignNativeLayersRemainMetadataAndCannotOverrideBaseGlobalStrings(bool includeBase)
    {
        var store = new RenPyNativeTranslationStore(GameDirectory, "auto", "zh-CN");
        string NativeKey(string language) => TranslationCache.Key("auto", "zh-CN", "menu", RenPyNativeLanguageContext.Scope(language, "same-menu"), "Gift");
        var entries = new Dictionary<string, string> { [NativeKey("german")] = "毒药", [NativeKey("english")] = "英语礼物" };
        var qualities = entries.Keys.ToDictionary(key => key, _ => TranslationResultQuality.CodexFinal);
        if (includeBase) { entries[NativeKey("")] = "礼物"; qualities[NativeKey("")] = TranslationResultQuality.MachineDraft; }
        await Save(store, entries, qualities);
        var source = await File.ReadAllTextAsync(SourcePath(store));
        Assert.Equal(includeBase, source.Contains("old \"Gift\"", StringComparison.Ordinal));
        Assert.DoesNotContain("new \"毒药\"", source);
        Assert.DoesNotContain("new \"英语礼物\"", source);
        Assert.Equal(includeBase ? 1 : 0, store.LastSaveDiagnostics.RenderedStringCount);
        var loaded = store.Load()!;
        Assert.Equal(entries.OrderBy(pair => pair.Key), loaded.Entries.OrderBy(pair => pair.Key));
        await Save(store, loaded.Entries, loaded.Qualities, loaded.SharedUi, loaded.Revision + 1);
        var restored = new RenPyNativeTranslationStore(GameDirectory, "auto", "zh-CN").Load()!;
        Assert.Equal(entries.OrderBy(pair => pair.Key), restored.Entries.OrderBy(pair => pair.Key));
        Assert.Equal(qualities.OrderBy(pair => pair.Key), restored.Qualities.OrderBy(pair => pair.Key));
        var exported = Encoding.UTF8.GetString(Assert.Single((await store.GetStandaloneSnapshotAsync()).Files).Contents);
        Assert.Equal(includeBase, exported.Contains("old \"Gift\"", StringComparison.Ordinal));
        Assert.DoesNotContain("毒药", exported);
        Assert.DoesNotContain("英语礼物", exported);
    }

    [Fact]
    public async Task ExplicitResolvedSourceAndStoreLayerMayRenderWithoutExportingOtherLayers()
    {
        Directory.CreateDirectory(Path.Combine(GameDirectory, "tl", "english"));
        await File.WriteAllTextAsync(Path.Combine(GameDirectory, "tl", "english", "strings.rpy"),
            "translate english strings:\n    old \"Original source\"\n    new \"Gift\"\n");
        var store = Store();
        var entries = new Dictionary<string, string>
        {
            [Key("Gift", RenPyNativeLanguageContext.Scope("english", ""))] = "礼物",
            [Key("Gift", RenPyNativeLanguageContext.Scope("german", ""))] = "毒药",
            [Key("Managed word", RenPyNativeLanguageContext.Scope(store.LanguageName, ""))] = "托管译文",
        };
        await Save(store, entries);
        var source = await File.ReadAllTextAsync(SourcePath(store));
        Assert.Contains("new \"礼物\"", source);
        Assert.Contains("new \"托管译文\"", source);
        Assert.DoesNotContain("new \"毒药\"", source);
        Assert.Equal(3, store.Load()!.Entries.Count);
    }

    [Fact]
    public async Task NativeSourceRoundTripsContextQualityAndUnicodeWithoutPythonExecution()
    {
        var store = Store();
        var entries = new Dictionary<string, string>
        {
            [Key("Hello [name]!", "scene-a")] = "你好，[name]！",
            [Key("Hello [name]!", "scene-b")] = "您好，[name]！",
            [Key("Load", kind: "menu")] = "读取",
        };
        var qualities = entries.Keys.ToDictionary(key => key, _ => TranslationResultQuality.MachineDraft);
        qualities[Key("Load", kind: "menu")] = TranslationResultQuality.Curated;
        await Save(store, entries, qualities, revision: 42);
        var loaded = Assert.IsType<RenPyNativeTranslationSnapshot>(Store().Load());
        Assert.Equal(42, loaded.Revision);
        Assert.Equal(entries.OrderBy(pair => pair.Key), loaded.Entries.OrderBy(pair => pair.Key));
        Assert.Equal(qualities.OrderBy(pair => pair.Key), loaded.Qualities.OrderBy(pair => pair.Key));
        var source = await File.ReadAllTextAsync(SourcePath(store));
        Assert.Contains("translate live_translator_schinese strings:", source);
        Assert.Contains("old \"Load\"", source);
        Assert.Contains("new \"读取\"", source);
        Assert.DoesNotContain("old \"Hello [name]!\"", source);
        Assert.Equal(1, store.LastSaveDiagnostics.ConflictingSourceCount);
    }

    [Theory]
    [InlineData("Hello 😀", "你好 😀")]
    [InlineData("Icon \U000f0001", "图标 \U000f0001")]
    [InlineData("Name \U00020000", "姓名 \U00020000")]
    public async Task AstralSourceAndTargetUseScalarSafeNativeLiterals(string source, string target)
    {
        var store = Store();
        await Save(store, new() { [Key(source)] = target });
        var contents = await File.ReadAllTextAsync(SourcePath(store));
        Assert.Contains("old \"" + source + "\"", contents);
        Assert.Contains("new \"" + target + "\"", contents);
        var loaded = Store().Load()!;
        Assert.Equal(target, loaded.Entries[Key(source)]);
        var standalone = Assert.Single((await store.GetStandaloneSnapshotAsync()).Files);
        var exported = Encoding.UTF8.GetString(standalone.Contents);
        Assert.Contains("old \"" + source + "\"", exported);
        Assert.Contains("new \"" + target + "\"", exported);
    }

    [Fact]
    public async Task OldJsonSurrogateLiteralsRemainReadableAndUpgradeWithoutLosingEntries()
    {
        var store = Store();
        Directory.CreateDirectory(store.ManagedDirectory);
        await File.WriteAllTextAsync(SourcePath(store), "# EN-CN Live Translator standalone native strings v1\n"
            + "# Language pair: en -> zh-CN\ntranslate live_translator_schinese strings:\n"
            + "    old \"Hello \\uD83D\\uDE00\"\n    new \"你好 \\uDB80\\uDC01\"\n");
        var loaded = store.Load()!;
        Assert.Equal("你好 \U000f0001", loaded.Entries[Key("Hello 😀")]);
        await store.SaveAsync(loaded.Entries, loaded.Qualities, loaded.SharedUi, loaded.Revision, default);
        var upgraded = await File.ReadAllTextAsync(SourcePath(store));
        Assert.Contains("old \"Hello 😀\"", upgraded);
        Assert.Contains("new \"你好 \U000f0001\"", upgraded);
        Assert.Equal(loaded.Entries, Store().Load()!.Entries);
    }

    [Fact]
    public async Task UnicodeEscapeLookingTextStaysLiteralNextToAnAstralGlyph()
    {
        const string source = "Literal \\uD83D\\uDE00 😀";
        const string target = "字面 \\uDB80\\uDC01 \U000f0001";
        var store = Store();
        await Save(store, new() { [Key(source)] = target });
        var contents = await File.ReadAllTextAsync(SourcePath(store));
        Assert.Contains("old \"Literal \\\\uD83D\\\\uDE00 😀\"", contents);
        Assert.Contains("new \"字面 \\\\uDB80\\\\uDC01 \U000f0001\"", contents);
        Assert.Equal(target, Store().Load()!.Entries[Key(source)]);
    }

    [Fact]
    public async Task UniqueHighestQualityRendersWhileLowerCandidatesRemainRecoverable()
    {
        var store = Store();
        var entries = new Dictionary<string, string> { [Key("Ready", "a")] = "准备", [Key("Ready", "b")] = "就绪" };
        await Save(store, entries, new() { [Key("Ready", "a")] = TranslationResultQuality.MachineDraft,
            [Key("Ready", "b")] = TranslationResultQuality.CodexFinal });
        var source = await File.ReadAllTextAsync(SourcePath(store));
        Assert.Contains("new \"就绪\"", source);
        Assert.DoesNotContain("new \"准备\"", source);
        Assert.Equal(2, Store().Load()!.Entries.Count);
    }

    [Fact]
    public async Task IdenticalContextualTranslationsRenderOnlyOnce()
    {
        var store = Store();
        await Save(store, new() { [Key("Hello", "a")] = "你好", [Key("Hello", "b")] = "你好" });
        Assert.Equal(1, store.LastSaveDiagnostics.RenderedStringCount);
        Assert.Equal(2, Store().Load()!.Entries.Count);
    }

    [Fact]
    public async Task ManualNewTextTakesPrecedenceOverMetadataAndDerivedJson()
    {
        var cache = new TranslationCache(CachePath, Store());
        cache.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        await cache.SaveAsync(default);
        var file = SourcePath(cache.NativeStore!);
        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace("new \"你好\"", "new \"您好\""));
        var reloaded = new TranslationCache(CachePath, Store());
        Assert.True(reloaded.TryGetEntry("en", "zh-CN", "dialogue", "Hello", out var entry));
        Assert.Equal("您好", entry.Text);
        Assert.Equal(TranslationResultQuality.Curated, entry.Quality);
        await reloaded.SaveAsync(default);
        Assert.Contains("您好", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task ManualConflictResolutionRetainsEveryIdentityAndUsesCuratedQuality()
    {
        var store = Store();
        await Save(store, new() { [Key("Ready", "a")] = "准备", [Key("Ready", "b")] = "就绪" });
        await File.AppendAllTextAsync(SourcePath(store), "\ntranslate live_translator_schinese strings:\n    old \"Ready\"\n    new \"准备就绪\"\n");
        var loaded = Store().Load()!;
        Assert.Equal(2, loaded.Entries.Count);
        Assert.All(loaded.Entries.Values, value => Assert.Equal("准备就绪", value));
        Assert.All(loaded.Qualities.Values, value => Assert.Equal(TranslationResultQuality.Curated, value));
    }

    [Fact]
    public async Task ManualAddedAndDeletedPairsRemainAuthoritative()
    {
        var store = Store();
        await Save(store, new() { [Key("Hello")] = "你好", [Key("Bye")] = "再见" });
        var text = (await File.ReadAllTextAsync(SourcePath(store))).Replace("\n    old \"Hello\"\n    new \"你好\"\n", "\n");
        await File.WriteAllTextAsync(SourcePath(store), text + "\n    old \"Welcome\"\n    new \"欢迎\"\n");
        var loaded = Store().Load()!;
        Assert.DoesNotContain(Key("Hello"), loaded.Entries.Keys);
        Assert.Equal("欢迎", loaded.Entries[Key("Welcome")]);
        Assert.Equal("再见", loaded.Entries[Key("Bye")]);
    }

    [Theory]
    [InlineData("    new not_a_string\n")]
    [InlineData("init python:\n    raise Exception('must never execute')\n")]
    [InlineData("translate other_language strings:\n    old \"x\"\n    new \"y\"\n")]
    [InlineData("    old \"missing new\"\n")]
    [InlineData("    old \"Hello\"\n    new \"duplicate\"\n")]
    public async Task InvalidNativeSyntaxFailsWithoutFallingBackToJson(string suffix)
    {
        var store = Store();
        var cache = new TranslationCache(CachePath, store);
        cache.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        await cache.SaveAsync(default);
        await File.AppendAllTextAsync(SourcePath(store), suffix);
        var before = await File.ReadAllBytesAsync(SourcePath(store));
        Assert.Throws<InvalidDataException>(() => new TranslationCache(CachePath, Store()));
        Assert.Equal(before, await File.ReadAllBytesAsync(SourcePath(store)));
    }

    [Fact]
    public async Task ExternalEditPreventsBackgroundOverwriteAndJsonCommit()
    {
        var cache = new TranslationCache(CachePath, Store());
        cache.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        await cache.SaveAsync(default);
        var before = await File.ReadAllBytesAsync(CachePath);
        await File.AppendAllTextAsync(SourcePath(cache.NativeStore!), "\n# human edit\n");
        cache.Set("en", "zh-CN", "dialogue", "Hello", "您好");
        await Assert.ThrowsAsync<IOException>(() => cache.SaveAsync(default));
        Assert.Equal(before, await File.ReadAllBytesAsync(CachePath));
        Assert.Contains("# human edit", await File.ReadAllTextAsync(SourcePath(cache.NativeStore!)));
    }

    [Fact]
    public async Task UnknownFilesOrForeignManifestAreNeverOverwritten()
    {
        var store = Store();
        Directory.CreateDirectory(store.ManagedDirectory);
        var other = Path.Combine(store.ManagedDirectory, "other.rpy");
        await File.WriteAllTextAsync(other, "third-party");
        await Assert.ThrowsAsync<IOException>(() => Save(store, new()));
        Assert.Equal("third-party", await File.ReadAllTextAsync(other));
    }

    [Fact]
    public async Task ManagedDirectoryRejectsAdditionalUnknownFilesButAllowsCompiledDerivative()
    {
        var store = Store();
        await Save(store, new() { [Key("Hello")] = "你好" });
        await File.WriteAllBytesAsync(Path.Combine(store.ManagedDirectory, "strings.rpyc"), new byte[] { 1, 2, 3 });
        Assert.Single((await store.GetStandaloneSnapshotAsync()).Files);
        await File.WriteAllTextAsync(Path.Combine(store.ManagedDirectory, "unknown.txt"), "unowned");
        Assert.Throws<IOException>(() => Store().Load());
    }

    [Fact]
    public async Task ManifestPairOrVersionMismatchFailsSafely()
    {
        var store = Store();
        await Save(store, new());
        Assert.Throws<InvalidDataException>(() => new RenPyNativeTranslationStore(GameDirectory, "ja", "zh-CN", store.LanguageName).Load());
        var path = Path.Combine(store.ManagedDirectory, "manifest.json");
        await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("\"schemaVersion\":1", "\"schemaVersion\":99"));
        Assert.Throws<InvalidDataException>(() => Store().Load());
    }

    [Theory]
    [InlineData("../chinese")]
    [InlineData("chinese/other")]
    [InlineData("chinese\\other")]
    [InlineData("中文")]
    [InlineData("None")]
    [InlineData("class")]
    [InlineData("a-b")]
    [InlineData("1chinese")]
    [InlineData("chinese\n")]
    public void UnsafeLanguageIdentifiersAreRejected(string language) =>
        Assert.Throws<ArgumentException>(() => new RenPyNativeTranslationStore(GameDirectory, "en", "zh-CN", language));

    [Fact]
    public void OversizedIdentifierIsRejected() =>
        Assert.Throws<ArgumentException>(() => new RenPyNativeTranslationStore(GameDirectory, "en", "zh-CN", new string('a', 65)));

    [Fact]
    public async Task StandaloneSnapshotContainsOnlyLegalSourceWithoutIdentityMetadataOrOtherLanguages()
    {
        var store = Store();
        await Save(store, new() { [Key("Hello", "private-context")] = "你好", [Key("Hello", target: "fr")] = "Bonjour" });
        var snapshot = await store.GetStandaloneSnapshotAsync();
        var file = Assert.Single(snapshot.Files);
        Assert.Equal("game/tl/live_translator_schinese/live_translator/strings.rpy", file.RelativePath);
        var text = Encoding.UTF8.GetString(file.Contents);
        Assert.Contains("old \"Hello\"", text);
        Assert.DoesNotContain("lt-entry", text);
        Assert.DoesNotContain("lt-revision", text);
        Assert.DoesNotContain("private-context", text);
        Assert.DoesNotContain("Bonjour", text);
        Assert.Equal(1, snapshot.Diagnostics.RenderedStringCount);
    }

    [Fact]
    public async Task SharedUiNeverOverridesGameSpecificConflict()
    {
        var store = Store();
        await Save(store, new() { [Key("Load", "a")] = "加载", [Key("Load", "b")] = "读取存档" },
            shared: new() { [Key("Load", kind: TranslationCache.NativeUiCacheKind)] = "读取" });
        Assert.Equal(1, store.LastSaveDiagnostics.ConflictingSourceCount);
        Assert.Equal(0, store.LastSaveDiagnostics.RenderedStringCount);
        Assert.Single(Store().Load()!.SharedUi);
    }

    [Fact]
    public async Task ExactUnchangedSaveDoesNotRewriteSource()
    {
        var store = Store();
        var entries = new Dictionary<string, string> { [Key("Hello")] = "你好" };
        await Save(store, entries);
        var stamp = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(SourcePath(store), stamp);
        await Save(store, entries);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(SourcePath(store)));
    }

    [Fact]
    public async Task CancellationBeforeSavingCreatesNoTranslationFilesAndRetryWorks()
    {
        var store = Store();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Save(store, new(), token: cancel.Token));
        Assert.False(File.Exists(SourcePath(store)));
        await Save(store, new() { [Key("Hello")] = "你好" });
        Assert.NotNull(Store().Load());
    }

    [Fact]
    public async Task AnotherLoadedWriterCannotReplaceNewerNativeState()
    {
        var first = Store();
        var second = Store();
        Assert.Null(first.Load());
        Assert.Null(second.Load());
        await Save(first, new() { [Key("Hello")] = "你好" });
        await Assert.ThrowsAsync<IOException>(() => Save(second, new() { [Key("Bye")] = "再见" }));
        Assert.Equal("你好", Store().Load()!.Entries[Key("Hello")]);
    }

    [Fact]
    public async Task MigrationPreservesExactImmutableMultiLanguageBackup()
    {
        var legacy = new TranslationCache(CachePath);
        legacy.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        legacy.Set("en", "fr", "dialogue", "Hello", "Bonjour");
        await legacy.SaveAsync(default);
        var original = await File.ReadAllBytesAsync(CachePath);
        var chinese = new TranslationCache(CachePath, Store());
        await chinese.SaveAsync(default);
        Assert.Equal(original, await File.ReadAllBytesAsync(CachePath + ".before-native-v1.json"));
        Assert.True(new TranslationCache(CachePath).TryGet("en", "fr", "dialogue", "Hello", out _));
        var french = new TranslationCache(CachePath, Store("fr"));
        await french.SaveAsync(default);
        Assert.Equal(original, await File.ReadAllBytesAsync(CachePath + ".before-native-v1.json"));
        Assert.Equal("Bonjour", Store("fr").Load()!.Entries[Key("Hello", target: "fr")]);
    }

    [Fact]
    public async Task SecondLanguageCanMigrateFromOriginalBackupAfterDerivedViewWasRemoved()
    {
        var legacy = new TranslationCache(CachePath);
        legacy.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        legacy.Set("en", "fr", "dialogue", "Hello", "Bonjour");
        await legacy.SaveAsync(default);
        await new TranslationCache(CachePath, Store()).SaveAsync(default);
        File.Delete(CachePath);
        var french = new TranslationCache(CachePath, Store("fr"));
        Assert.True(french.TryGet("en", "fr", "dialogue", "Hello", out var value));
        Assert.Equal("Bonjour", value);
    }

    [Fact]
    public async Task NativeOnlyExportSaveNeverRewritesLiveJsonOrMarksItSaved()
    {
        var cache = new TranslationCache(CachePath, Store());
        cache.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        await cache.SaveAsync(default);
        var original = await File.ReadAllBytesAsync(CachePath);
        cache.Set("en", "zh-CN", "dialogue", "Bye", "再见");
        Assert.Same(cache.NativeStore, await cache.SaveNativePackageAsync(default));
        Assert.Equal(original, await File.ReadAllBytesAsync(CachePath));
        Assert.Equal(2, Store().Load()!.Entries.Count);
        var save = await cache.SavePendingWithResultAsync(default);
        Assert.True(save.Saved);
        Assert.NotEqual(original, await File.ReadAllBytesAsync(CachePath));
    }

    [Fact]
    public async Task NativeRecoveryWorksAfterJsonIsDeleted()
    {
        var cache = new TranslationCache(CachePath, Store());
        cache.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        await cache.SaveAsync(default);
        File.Delete(CachePath);
        var reloaded = new TranslationCache(CachePath, Store());
        Assert.True(reloaded.TryGet("en", "zh-CN", "dialogue", "Hello", out var value));
        Assert.Equal("你好", value);
    }

    [Fact]
    public async Task EscapedQuotesSlashesAndControlCharactersCannotCreateExecutableStatements()
    {
        var store = Store();
        var source = "He said \"hello\".\\next\n[name]";
        var translation = "你好\"\ninit python:\n    raise Exception(\"never run\")\\尾巴[name]";
        await Save(store, new() { [Key(source)] = translation });
        Assert.Equal(translation, Store().Load()!.Entries[Key(source)]);
        var text = Encoding.UTF8.GetString(Assert.Single((await store.GetStandaloneSnapshotAsync()).Files).Contents);
        Assert.DoesNotContain("\ninit python:", text);
        Assert.Contains("\\ninit python:", text);
    }

    [Fact]
    public async Task NativeSharedUiCapturesExactObservedSourceWithoutAddingTranslationEntries()
    {
        var cache = new TranslationCache(CachePath, Store());
        cache.InstallSharedUi("en", "zh-CN");
        await cache.SaveAsync(default);
        var before = cache.Revision;
        Assert.True(cache.TryGetEntry("en", "zh-CN", "ui", "menu:main", "Load", out var entry));
        Assert.Equal("读取存档", entry.Text);
        Assert.Equal(0, cache.Count);
        Assert.True(cache.Revision > before);
        Assert.True((await cache.SavePendingWithResultAsync(default)).Saved);
        var text = Encoding.UTF8.GetString(Assert.Single((await cache.NativeStore!.GetStandaloneSnapshotAsync()).Files).Contents);
        Assert.Contains("old \"Load\"", text);
        Assert.DoesNotContain("old \"load\"", text);
        Assert.DoesNotContain("old \"save\"", text);
        Assert.True(new TranslationCache(CachePath, Store()).TryGet("en", "zh-CN", "ui", "menu:main", "Load", out _));
    }

    [Fact]
    public async Task ManualNativeMenuEditSurvivesInstallingBuiltInVocabularyAgain()
    {
        var cache = new TranslationCache(CachePath, Store());
        cache.InstallSharedUi("en", "zh-CN");
        Assert.True(cache.TryGet("en", "zh-CN", "ui", "menu:main", "Load", out _));
        await cache.SaveAsync(default);
        var path = SourcePath(cache.NativeStore!);
        await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("new \"读取存档\"", "new \"继续读取\""));
        var reloaded = new TranslationCache(CachePath, Store());
        reloaded.InstallSharedUi("en", "zh-CN");
        Assert.True(reloaded.TryGet("en", "zh-CN", "ui", "menu:main", "Load", out var value));
        Assert.Equal("继续读取", value);
        Assert.Equal(0, reloaded.Count);
    }

    [Fact]
    public async Task InterruptedFirstCommitRecoversOwnedSourceAndRebuildsManifest()
    {
        var store = Store();
        await Save(store, new() { [Key("Hello", "scene")] = "你好" });
        File.Delete(Path.Combine(store.ManagedDirectory, "manifest.json"));
        var recovered = Store();
        var snapshot = recovered.Load()!;
        Assert.Equal("你好", snapshot.Entries[Key("Hello", "scene")]);
        await recovered.SaveAsync(snapshot.Entries, snapshot.Qualities, snapshot.SharedUi, snapshot.Revision, default);
        Assert.True(File.Exists(Path.Combine(store.ManagedDirectory, "manifest.json")));
    }

    [Fact]
    public async Task CleanExportCanBeReopenedForContinuationWithoutWorkMetadata()
    {
        var store = Store();
        await Save(store, new() { [Key("Hello", "scene")] = "你好" });
        var source = Assert.Single((await store.GetStandaloneSnapshotAsync()).Files);
        var other = new RenPyNativeTranslationStore(Path.Combine(_root, "other-game", "game"), "en", "zh-CN");
        Directory.CreateDirectory(other.ManagedDirectory);
        await File.WriteAllBytesAsync(SourcePath(other), source.Contents);
        var recovered = other.Load()!;
        Assert.Equal("你好", recovered.Entries[Key("Hello")]);
        Assert.Equal(TranslationResultQuality.Curated, recovered.Qualities[Key("Hello")]);
        await other.SaveAsync(recovered.Entries, recovered.Qualities, recovered.SharedUi, recovered.Revision, default);
        Assert.True(File.Exists(Path.Combine(other.ManagedDirectory, "manifest.json")));
        Assert.Contains("# lt-entry ", await File.ReadAllTextAsync(SourcePath(other)));
    }

    [Fact]
    public async Task MissingManifestNeverMakesUnownedOrExecutableSourceTrusted()
    {
        var store = Store();
        Directory.CreateDirectory(store.ManagedDirectory);
        await File.WriteAllTextAsync(SourcePath(store), "# unrelated translation\ntranslate live_translator_schinese strings:\n    old \"x\"\n    new \"y\"\n");
        Assert.Throws<InvalidDataException>(() => store.Load());
        await File.WriteAllTextAsync(SourcePath(store), "# EN-CN Live Translator standalone native strings v1\n# Language pair: en -> zh-CN\ninit python:\n    raise Exception('never execute')\n");
        Assert.Throws<InvalidDataException>(() => store.Load());
    }

    [Fact]
    public async Task CleanExportMenuEditIsNotReplacedByBuiltInUiVocabularyOnImport()
    {
        var store = Store();
        Directory.CreateDirectory(store.ManagedDirectory);
        await File.WriteAllTextAsync(SourcePath(store), "# EN-CN Live Translator standalone native strings v1\n# Language pair: en -> zh-CN\ntranslate live_translator_schinese strings:\n    old \"Load\"\n    new \"继续读取\"\n");
        var cache = new TranslationCache(CachePath, store);
        cache.InstallSharedUi("en", "zh-CN");
        Assert.True(cache.TryGet("en", "zh-CN", "ui", "menu:main", "Load", out var value));
        Assert.Equal("继续读取", value);
        await cache.SaveAsync(default);
        Assert.Contains("new \"继续读取\"", await File.ReadAllTextAsync(SourcePath(store)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
