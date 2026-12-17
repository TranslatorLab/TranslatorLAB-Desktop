using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CoreTests
{
    

    

    

    

    

    

    

    

    

    

    

    

    [Fact]
    public async Task CacheUsesExactLanguageKindAndSourceTextAlignment()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var cache = new TranslationCache(path);
        cache.Set("en", "zh-CN", "dialogue", "Open it.", "打开它。");
        cache.Set("en", "zh-CN", "menu", "Open it.", "选择打开");
        await cache.SaveAsync(CancellationToken.None);

        var reloaded = new TranslationCache(path);

        Assert.True(reloaded.TryGet("en", "zh-CN", "dialogue", "Open it.", out var dialogue));
        Assert.Equal("打开它。", dialogue);
        Assert.True(reloaded.TryGet("en", "zh-CN", "menu", "Open it.", out var menu));
        Assert.Equal("选择打开", menu);
        Assert.False(reloaded.TryGet("en", "ja", "dialogue", "Open it.", out _));
        Assert.False(reloaded.TryGet("en", "zh-CN", "dialogue", "open it.", out _));
    }

    [Fact]
    public void CacheMigratesLegacyTrailingWhitespaceAndLineEndingVariants()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var legacyKey = string.Join(
            '\u001e',
            "en",
            "zh-CN",
            "dialogue",
            "First line.\rSecond line. \r");
        File.WriteAllText(
            path,
            System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1,
                entries = new Dictionary<string, string>
                {
                    [legacyKey] = "第一行。\n第二行。",
                },
            }));

        var cache = new TranslationCache(path);

        Assert.True(cache.TryGet(
            "en",
            "zh-CN",
            "dialogue",
            "  First line.\r\nSecond line.\n",
            out var translation));
        Assert.Equal("第一行。\n第二行。", translation);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public async Task CacheKeepsLegacyFourPartKeysAndSeparatesNonEmptyContexts()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var cache = new TranslationCache(path);
        cache.Set("en", "zh-CN", "dialogue", "Same", "旧上下文译文");
        cache.Set("en", "zh-CN", "dialogue", "route/a", "Same", "甲路线");
        cache.Set("en", "zh-CN", "dialogue", "route/b", "Same", "乙路线");
        await cache.SaveAsync(CancellationToken.None);

        var reloaded = new TranslationCache(path);

        Assert.True(reloaded.TryGet("en", "zh-CN", "dialogue", "Same", out var legacy));
        Assert.Equal("旧上下文译文", legacy);
        Assert.True(reloaded.TryGet(
            "en", "zh-CN", "dialogue", "route/a", "Same", out var routeA));
        Assert.Equal("甲路线", routeA);
        Assert.True(reloaded.TryGet(
            "en", "zh-CN", "dialogue", "route/b", "Same", out var routeB));
        Assert.Equal("乙路线", routeB);
        Assert.Equal(4, TranslationCache.Key("en", "zh-CN", "dialogue", "Same")
            .Split('\u001e').Length);
        Assert.Equal(5, TranslationCache.Key("en", "zh-CN", "dialogue", "route/a", "Same")
            .Split('\u001e').Length);
    }

    [Fact]
    public async Task CacheMigratesContextualNamesIntoOneReusableGlossaryEntry()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var routeA = string.Join('\u001e', "en", "zh-CN", "name", "scene/a", "Anna");
        var routeB = string.Join('\u001e', "en", "zh-CN", "name", "scene/b", "Anna");
        File.WriteAllText(
            path,
            System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 4,
                revision = 7,
                entries = new Dictionary<string, string>
                {
                    [routeA] = "安纳草稿",
                    [routeB] = "安娜",
                },
                qualities = new Dictionary<string, TranslationResultQuality>
                {
                    [routeA] = TranslationResultQuality.MachineDraft,
                    [routeB] = TranslationResultQuality.CodexFinal,
                },
            }));

        var cache = new TranslationCache(path);

        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet(
            "en", "zh-CN", "name", "scene/c", "Anna", out var translation));
        Assert.Equal("安娜", translation);
        Assert.Equal(
            TranslationCache.Key("en", "zh-CN", "name", "scene/a", "Anna"),
            TranslationCache.Key("en", "zh-CN", "name", "scene/b", "Anna"));
        Assert.Equal(4, TranslationCache.Key("en", "zh-CN", "name", "scene/c", "Anna")
            .Split('\u001e').Length);

        await cache.SavePendingAsync(CancellationToken.None);
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(5, document.RootElement.GetProperty("version").GetInt32());
        var saved = Assert.Single(document.RootElement.GetProperty("entries").EnumerateObject());
        Assert.Equal(4, saved.Name.Split('\u001e').Length);
        Assert.Equal("安娜", saved.Value.GetString());
    }

    [Fact]
    public void TextProtectorRoundTripsRenPyTagsAndVariables()
    {
        const string source = "{b}Hello{/b}, [player_name].{w=0.2}";
        var protectedText = RenPyTextProtector.Protect(source);

        Assert.Equal("__RPT_0000__Hello__RPT_0001__, __RPT_0002__.__RPT_0003__", protectedText.Text);
        Assert.Equal("{b}你好{/b}, [player_name].{w=0.2}",
            RenPyTextProtector.Restore(
                "__RPT_0000__你好__RPT_0001__, __RPT_0002__.__RPT_0003__",
                protectedText.Tokens));
        Assert.Null(RenPyTextProtector.Restore("你好", protectedText.Tokens));
    }

    [Fact]
    public void TextProtectorPreservesRenPyChoiceControlMarkers()
    {
        const string source = "Enough time. [dlcmenu1] (R) (disabled)";
        var protectedText = RenPyTextProtector.Protect(source);

        Assert.Equal(
            ["[dlcmenu1]", " (R)", " (disabled)"],
            protectedText.Tokens.Values);
        Assert.Equal(
            "来得及。[dlcmenu1] (R) (disabled)",
            RenPyTextProtector.Restore(
                "来得及。__RPT_0000____RPT_0001____RPT_0002__",
                protectedText));
    }

    [Fact]
    public void TextProtectorRoundTripsUnityRichTextTags()
    {
        const string source = "<color=#ffcc00><b>Hello</b></color>, <sprite name=\"coin\">";
        var protectedText = RenPyTextProtector.Protect(source);

        Assert.Equal(
            "__RPT_0000____RPT_0001__Hello__RPT_0002____RPT_0003__, __RPT_0004__",
            protectedText.Text);
        Assert.Equal(
            "<color=#ffcc00><b>你好</b></color>, <sprite name=\"coin\">",
            RenPyTextProtector.Restore(
                "__RPT_0000____RPT_0001__你好__RPT_0002____RPT_0003__, __RPT_0004__",
                protectedText.Tokens));
    }

    [Fact]
    public void TextProtectorHandlesNestedExpressionsEscapesAndLegacyPercentFormats()
    {
        const string source =
            "{color=[theme[0]]}Hello [players[index]]; [[literal]; {{literal}; " +
            "%(name)s %s %d %0.2f %% <b>";
        var protectedText = RenPyTextProtector.Protect(source);

        Assert.Equal(
            new[]
            {
                "{color=[theme[0]]}",
                "[players[index]]",
                "[[",
                "{{",
                "%(name)s",
                "%s",
                "%d",
                "%0.2f",
                "%%",
                "<b>",
            },
            protectedText.Tokens.Values);
        Assert.Equal(
            source.Replace("Hello", "你好", StringComparison.Ordinal),
            RenPyTextProtector.Restore(
                protectedText.Text.Replace("Hello", "你好", StringComparison.Ordinal),
                protectedText));
    }

    [Fact]
    public void TextProtectorUsesACollisionFreeNamespaceAndRejectsUnknownOrDuplicateTokens()
    {
        const string source = "Literal __RPT_0000__ [name]";
        var protectedText = RenPyTextProtector.Protect(source);

        Assert.Equal("__RPT1_", protectedText.PlaceholderPrefix);
        Assert.Contains("__RPT1_0000__", protectedText.Text, StringComparison.Ordinal);
        Assert.Equal(source, RenPyTextProtector.Restore(protectedText.Text, protectedText));
        Assert.Null(RenPyTextProtector.Restore(
            protectedText.Text + " __RPT1_9999__",
            protectedText));
        Assert.Null(RenPyTextProtector.Restore(
            protectedText.Text + " __RPT1_broken__",
            protectedText));
        Assert.Null(RenPyTextProtector.Restore(
            protectedText.Text + " __RPT1_0000__",
            protectedText));
        Assert.Null(RenPyTextProtector.Restore(
            "__RPT1_0001____RPT1_0000__",
            new Dictionary<string, string>
            {
                ["__RPT1_0000__"] = "[first]",
                ["__RPT1_0001__"] = "[second]",
            }));
    }

    [Fact]
    public void TextProtectorRoundTripsRpgMakerControlCodesAndYanflySpeakerTag()
    {
        const string source =
            @"\n<Alice>Hello \V[1] \N[2] \P[3] \G \C[4] \I[64] \{wide\}\.\|\!\>\<\^ \\ %1 ${hero.name}";

        var protectedText = RenPyTextProtector.Protect(source);
        var restored = RenPyTextProtector.Restore(
            protectedText.Text.Replace("Hello", "你好", StringComparison.Ordinal),
            protectedText);

        Assert.Equal(source.Replace("Hello", "你好", StringComparison.Ordinal), restored);
        Assert.Contains(@"\n<Alice>", protectedText.Tokens.Values);
        foreach (var token in new[]
                 {
                     @"\V[1]", @"\N[2]", @"\P[3]", @"\G", @"\C[4]", @"\I[64]",
                     @"\{", @"\}", @"\.", @"\|", @"\!", @"\>", @"\<", @"\^", @"\\",
                     "%1", "${hero.name}",
                 })
        {
            Assert.Contains(token, protectedText.Tokens.Values);
        }
    }

    [Fact]
    public void DetectorRecognizesRpgMakerMvAtTheExecutableRoot()
    {
        using var temporary = new TemporaryDirectory();
        var executable = Path.Combine(temporary.Path, "Game.exe");
        File.WriteAllBytes(executable, []);
        CreateRpgMakerLayout(temporary.Path, "mv", "1.6.1");

        var game = GameDetector.Detect(executable);

        Assert.Equal(GameEngineKind.RpgMakerMv, game.Engine);
        Assert.Equal(Path.Combine(temporary.Path, "data"), game.DataDirectory);
        Assert.Equal("1.6.1", game.Version);
    }

    [Fact]
    public void DetectorRecognizesRpgMakerMzInsideAwwwDirectory()
    {
        using var temporary = new TemporaryDirectory();
        var executable = Path.Combine(temporary.Path, "Game.exe");
        File.WriteAllBytes(executable, []);
        var webRoot = Path.Combine(temporary.Path, "www");
        CreateRpgMakerLayout(webRoot, "mz", "1.7.0");

        var game = GameDetector.Detect(executable);

        Assert.Equal(GameEngineKind.RpgMakerMz, game.Engine);
        Assert.Equal(Path.Combine(webRoot, "data"), game.DataDirectory);
        Assert.Equal("1.7.0", game.Version);
    }

    [Fact]
    public void DetectorRejectsAnOrdinaryNwJsApplicationAsRpgMaker()
    {
        using var temporary = new TemporaryDirectory();
        var executable = Path.Combine(temporary.Path, "App.exe");
        File.WriteAllBytes(executable, []);
        Directory.CreateDirectory(Path.Combine(temporary.Path, "data"));
        Directory.CreateDirectory(Path.Combine(temporary.Path, "js"));
        File.WriteAllText(Path.Combine(temporary.Path, "index.html"), "<script src=\"js/main.js\"></script>");
        File.WriteAllText(Path.Combine(temporary.Path, "package.json"), "{\"main\":\"index.html\"}");
        File.WriteAllText(Path.Combine(temporary.Path, "js", "main.js"), "console.log('ordinary nw.js');");

        var exception = Assert.Throws<InvalidOperationException>(() => GameDetector.Detect(executable));

        Assert.Contains("没有识别", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RpgMakerInstallerCreatesOneMarkedRegistrationAndPreservesFirstBackup()
    {
        using var temporary = new TemporaryDirectory();
        var webRoot = Path.Combine(temporary.Path, "game");
        var pluginsDirectory = Path.Combine(webRoot, "js", "plugins");
        Directory.CreateDirectory(pluginsDirectory);
        var pluginList = Path.Combine(webRoot, "js", "plugins.js");
        const string original = "var $plugins = [{name:\"Existing\",status:true,parameters:{}}];\n";
        File.WriteAllText(pluginList, original);
        var payload = Path.Combine(temporary.Path, "bridge.js");
        File.WriteAllText(payload, "/* bridge v1 */");
        var installer = new RpgMakerBridgeInstaller();

        installer.Install(webRoot, payload);
        var installedOnce = File.ReadAllText(pluginList);
        File.WriteAllText(payload, "/* bridge v2 */");
        installer.Install(webRoot, payload);
        var installedTwice = File.ReadAllText(pluginList);

        Assert.Equal(installedOnce, installedTwice);
        Assert.Equal(1, CountOccurrences(installedTwice, "// EN-CN LIVE TRANSLATOR BEGIN"));
        Assert.Equal(1, CountOccurrences(installedTwice, "$plugins.push({name:\"EN_CN_LiveTranslator_RPGMaker\""));
        Assert.Equal(
            original,
            File.ReadAllText(pluginList + ".en-cn-live-translator.bak"));
        Assert.Equal(
            "/* bridge v2 */",
            File.ReadAllText(Path.Combine(pluginsDirectory, "EN_CN_LiveTranslator_RPGMaker.js")));
    }

    [Fact]
    public void RpgMakerInstallerRejectsDamagedMarkersWithoutChangingAnyGameFile()
    {
        using var temporary = new TemporaryDirectory();
        var webRoot = Path.Combine(temporary.Path, "game");
        var pluginsDirectory = Path.Combine(webRoot, "js", "plugins");
        Directory.CreateDirectory(pluginsDirectory);
        var pluginList = Path.Combine(webRoot, "js", "plugins.js");
        const string damaged =
            "var $plugins = [];\n// EN-CN LIVE TRANSLATOR BEGIN\n$plugins.push({name:\"broken\"});\n";
        File.WriteAllText(pluginList, damaged);
        var payload = Path.Combine(temporary.Path, "bridge.js");
        File.WriteAllText(payload, "/* bridge */");

        var exception = Assert.Throws<InvalidOperationException>(
            () => new RpgMakerBridgeInstaller().Install(webRoot, payload));

        Assert.Contains("标记不完整", exception.Message, StringComparison.Ordinal);
        Assert.Equal(damaged, File.ReadAllText(pluginList));
        Assert.False(File.Exists(pluginList + ".en-cn-live-translator.bak"));
        Assert.False(File.Exists(Path.Combine(pluginsDirectory, "EN_CN_LiveTranslator_RPGMaker.js")));
    }

    [Fact]
    public void DetectorRecognizesAUnityMonoX64Layout()
    {
        using var temporary = new TemporaryDirectory();
        var executable = Path.Combine(temporary.Path, "Example.exe");
        WritePeExecutable(executable, 0x8664);
        File.WriteAllBytes(Path.Combine(temporary.Path, "UnityPlayer.dll"), []);
        var managed = Path.Combine(temporary.Path, "Example_Data", "Managed");
        Directory.CreateDirectory(managed);
        File.WriteAllBytes(Path.Combine(managed, "UnityEngine.CoreModule.dll"), []);
        File.WriteAllBytes(Path.Combine(managed, "Assembly-CSharp.dll"), []);

        var game = GameDetector.Detect(executable);

        Assert.Equal(GameEngineKind.UnityMono, game.Engine);
        Assert.Equal(Path.Combine(temporary.Path, "Example_Data"), game.DataDirectory);
    }

    [Fact]
    public void DetectorRejectsUnityIl2CppBeforeLaunch()
    {
        using var temporary = new TemporaryDirectory();
        var executable = Path.Combine(temporary.Path, "Example.exe");
        WritePeExecutable(executable, 0x8664);
        File.WriteAllBytes(Path.Combine(temporary.Path, "UnityPlayer.dll"), []);
        File.WriteAllBytes(Path.Combine(temporary.Path, "GameAssembly.dll"), []);
        var managed = Path.Combine(temporary.Path, "Example_Data", "Managed");
        Directory.CreateDirectory(managed);
        File.WriteAllBytes(Path.Combine(managed, "UnityEngine.CoreModule.dll"), []);
        File.WriteAllBytes(Path.Combine(managed, "Assembly-CSharp.dll"), []);

        var exception = Assert.Throws<InvalidOperationException>(() => GameDetector.Detect(executable));

        Assert.Contains("IL2CPP", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnityLoaderFreshInstallCopiesRuntimeAndPlugin()
    {
        using var temporary = new TemporaryDirectory();
        var payload = Path.Combine(temporary.Path, "payload");
        var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(game);
        CreateUnityPayload(payload);

        new UnityLoaderInstaller().Install(game, payload);

        Assert.True(File.Exists(Path.Combine(game, "winhttp.dll")));
        Assert.True(File.Exists(Path.Combine(game, "doorstop_config.ini")));
        Assert.True(File.Exists(Path.Combine(game, "BepInEx", "core", "BepInEx.dll")));
        Assert.Equal(
            "plugin",
            File.ReadAllText(Path.Combine(game, "BepInEx", "plugins", "EnCn.LiveTranslator.UnityPlugin.dll")));
    }

    [Fact]
    public void UnityLoaderExistingInstallPreservesCoreAndOnlyAddsPlugin()
    {
        using var temporary = new TemporaryDirectory();
        var payload = Path.Combine(temporary.Path, "payload");
        var game = Path.Combine(temporary.Path, "game");
        CreateUnityPayload(payload);
        var core = Path.Combine(game, "BepInEx", "core");
        Directory.CreateDirectory(core);
        File.WriteAllText(Path.Combine(core, "BepInEx.dll"), "existing-core");

        new UnityLoaderInstaller().Install(game, payload);

        Assert.Equal("existing-core", File.ReadAllText(Path.Combine(core, "BepInEx.dll")));
        Assert.Equal(
            "plugin",
            File.ReadAllText(Path.Combine(game, "BepInEx", "plugins", "EnCn.LiveTranslator.UnityPlugin.dll")));
    }

    [Fact]
    public void UnityLoaderDoesNotOverwriteAnUnknownDoorstopLoader()
    {
        using var temporary = new TemporaryDirectory();
        var payload = Path.Combine(temporary.Path, "payload");
        var game = Path.Combine(temporary.Path, "game");
        CreateUnityPayload(payload);
        Directory.CreateDirectory(game);
        var winHttp = Path.Combine(game, "winhttp.dll");
        File.WriteAllText(winHttp, "unknown-loader");

        var exception = Assert.Throws<InvalidOperationException>(
            () => new UnityLoaderInstaller().Install(game, payload));

        Assert.Contains("其他加载器", exception.Message, StringComparison.Ordinal);
        Assert.Equal("unknown-loader", File.ReadAllText(winHttp));
        Assert.False(Directory.Exists(Path.Combine(game, "BepInEx")));
    }

    [Fact]
    public void UnityLoaderIncompletePayloadLeavesFreshGameUnchanged()
    {
        using var temporary = new TemporaryDirectory();
        var payload = Path.Combine(temporary.Path, "payload"); var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(game); CreateUnityPayload(payload);
        File.Delete(Path.Combine(payload, "winhttp.dll"));
        Assert.Throws<InvalidOperationException>(() => new UnityLoaderInstaller().Install(game, payload));
        Assert.Empty(Directory.EnumerateFileSystemEntries(game));
    }

    [Fact]
    public void UnityLoaderUnknownOwnedCoreAndCustomConfigurationStayUnchanged()
    {
        using var temporary = new TemporaryDirectory();
        var payload = Path.Combine(temporary.Path, "payload"); var game = Path.Combine(temporary.Path, "game");
        CreateUnityPayload(payload); CreateUnityPayload(game);
        var core = Path.Combine(game, "BepInEx", "core", "BepInEx.dll"); File.WriteAllText(core, "custom-core");
        var config = Path.Combine(game, "doorstop_config.ini"); File.WriteAllText(config, "custom-config");
        new UnityLoaderInstaller().Install(game, payload);
        Assert.Equal("custom-core", File.ReadAllText(core)); Assert.Equal("custom-config", File.ReadAllText(config));
        Assert.False(Directory.Exists(Path.Combine(game, "BepInEx", "LiveTranslator-runtime-backups")));
    }

    [Fact]
    public async Task CoordinatorDeliversDialogueAndMenuWithoutWaitingToFillABatchAndCachesThem()
    {
        using var temporary = new TemporaryDirectory();
        var cachePath = Path.Combine(temporary.Path, "translations.json");
        var translator = new RecordingProvider(items => items.ToDictionary(
            item => item.Id,
            item => item.Text switch
            {
                "Hello" => "你好",
                "Pick up the phone" => "拿起电话",
                "Let it ring" => "让它响",
                _ => throw new InvalidOperationException("Unexpected source text."),
            },
            StringComparer.Ordinal));
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };

        await using (var coordinator = new TranslationCoordinator(
                         new TranslationCache(cachePath), translator, settings))
        {
            var requests = new[]
            {
                coordinator.RequestAsync("dialogue", "Hello"),
                coordinator.RequestAsync("menu", "Pick up the phone"),
                coordinator.RequestAsync("menu", "Let it ring"),
            };
            var translations = await Task.WhenAll(requests);

            Assert.Equal(new[] { "你好", "拿起电话", "让它响" }, translations);
        }

        // The producer is concurrent with capture. A loaded test runner may
        // cross the short collection deadline between these three requests.
        Assert.InRange(translator.CallCount, 1, 3);
        var submitted = translator.Requests.SelectMany(batch => batch).ToArray();
        Assert.Equal(
            new[] { "dialogue", "menu", "menu" },
            submitted.Select(item => item.Kind));
        Assert.Contains(
            submitted,
            item => item.Text == "Pick up the phone");

        var reloaded = new TranslationCache(cachePath);
        Assert.True(reloaded.TryGet("en", "zh-CN", "menu", "Let it ring", out var cached));
        Assert.Equal("让它响", cached);
    }

    [Fact]
    public async Task CoordinatorDoesNotMergeTheSameTextFromDifferentContexts()
    {
        using var temporary = new TemporaryDirectory();
        var cachePath = Path.Combine(temporary.Path, "translations.json");
        var translator = new RecordingProvider(items => items.ToDictionary(
            item => item.Id,
            item => item.Context == "route/a" ? "甲路线" : "乙路线",
            StringComparer.Ordinal));
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(cachePath),
            translator,
            settings,
            TimeSpan.Zero);

        var translations = await Task.WhenAll(
            coordinator.RequestAsync("dialogue", "Fine.", context: "route/a"),
            coordinator.RequestAsync("dialogue", "Fine.", context: "route/b"));

        Assert.Equal(new[] { "甲路线", "乙路线" }, translations);
        Assert.Equal(1, translator.CallCount);
        var reloaded = new TranslationCache(cachePath);
        Assert.True(reloaded.TryGet(
            "en", "zh-CN", "dialogue", "route/a", "Fine.", out var routeA));
        Assert.True(reloaded.TryGet(
            "en", "zh-CN", "dialogue", "route/b", "Fine.", out var routeB));
        Assert.Equal("甲路线", routeA);
        Assert.Equal("乙路线", routeB);
    }

    [Fact]
    public async Task CoordinatorSharesOneNameTranslationAcrossContextsAndFutureCacheHits()
    {
        using var temporary = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temporary.Path, "translations.json"));
        var provider = new BlockingRecordingProvider(_ => "安娜");
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            cache,
            provider,
            settings,
            TimeSpan.Zero);

        var first = coordinator.RequestAsync("name", "Anna", context: "scene/a/namebox");
        await provider.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var joined = coordinator.RequestAsync("name", "Anna", context: "scene/b/tooltip");
        provider.Release.TrySetResult();

        Assert.Equal(new[] { "安娜", "安娜" }, await Task.WhenAll(first, joined));
        Assert.Equal(1, provider.CallCount);
        Assert.Equal("安娜", await coordinator.RequestAsync(
            "name", "Anna", context: "scene/c/status"));
        Assert.Equal(1, provider.CallCount);
        Assert.True(cache.TryGet(
            "en", "zh-CN", "name", "any/future/context", "Anna", out var cached));
        Assert.Equal("安娜", cached);
    }

    [Fact]
    public async Task CoordinatorDeduplicatesWhitespaceVariantsBeforeTheProvider()
    {
        using var temporary = new TemporaryDirectory();
        var translator = new RecordingProvider(items => items.ToDictionary(
            item => item.Id,
            _ => "你好",
            StringComparer.Ordinal));
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            translator,
            settings);

        var translations = await Task.WhenAll(
            coordinator.RequestAsync("dialogue", "  Hello\r\n"),
            coordinator.RequestAsync("dialogue", "Hello\n"));

        Assert.Equal(new[] { "你好", "你好" }, translations);
        Assert.Equal(1, translator.CallCount);
        Assert.Equal("Hello", translator.Requests.Single().Single().Text);
    }

    [Fact]
    public async Task CoordinatorRetriesOnlyEntriesMissingFromAPartialProviderBatch()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new RecordingProvider((call, items) => items
            .Where(item => call > 1 || item.Text != "C")
            .ToDictionary(
                item => item.Id,
                item => item.Text switch
                {
                    "A" => "甲",
                    "B" => "乙",
                    "C" => "丙",
                    _ => throw new InvalidOperationException("Unexpected source text."),
                },
                StringComparer.Ordinal));
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            provider,
            settings,
            TimeSpan.Zero);

        var translations = await Task.WhenAll(
            coordinator.RequestAsync("dialogue", "A"),
            coordinator.RequestAsync("dialogue", "B"),
            coordinator.RequestAsync("dialogue", "C"));

        Assert.Equal(new[] { "甲", "乙", "丙" }, translations);
        Assert.Equal(2, provider.CallCount);
        Assert.Equal("C", provider.Requests[1].Single().Text);
    }

    [Fact]
    public async Task CoordinatorRepairsPlaceholderDamageBeforeCachingOrCompleting()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new RecordingProvider((call, items) => items.ToDictionary(
            item => item.Id,
            _ => call == 1 ? "你好。" : "你好，__RPT_0000__。",
            StringComparer.Ordinal));
        var cachePath = Path.Combine(temporary.Path, "cache.json");
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(cachePath),
            provider,
            settings,
            TimeSpan.Zero);

        var translation = await coordinator.RequestAsync("dialogue", "Hello, [player_name].");

        Assert.Equal("你好，[player_name]。", translation);
        Assert.Equal(2, provider.CallCount);
        Assert.Contains("__RPT_0000__", provider.Requests[1].Single().Text, StringComparison.Ordinal);
        var reloaded = new TranslationCache(cachePath);
        Assert.True(reloaded.TryGet(
            "en", "zh-CN", "dialogue", "Hello, [player_name].", out var cached));
        Assert.Equal("你好，[player_name]。", cached);
    }

    [Fact]
    public async Task CoordinatorCapsCatalogMicroBatchesAtTwentyItems()
    {
        // A batch drains currently available work; twenty is a cap, not a
        // requirement to hold an incomplete batch until more requests arrive.
        foreach (var firstWaveCount in new[] { 40, 7 })
        {
            using var temporary = new TemporaryDirectory();
            var provider = new RecordingProvider(items => items.ToDictionary(
                item => item.Id,
                item => "译文" + item.Text["Source ".Length..],
                StringComparer.Ordinal));
            var settings = new AppSettings { PrimaryTranslationEngine = "test", 
                SourceLanguage = "en",
                TargetLanguage = "zh-CN",
                WorkerParallelism = 1,
            };
            await using var coordinator = new TranslationCoordinator(
                new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
                provider,
                settings);

            var sources = Enumerable.Range(0, 40).Select(index => "Source " + index).ToArray();
            var requests = new Task<string?>[sources.Length];
            for (var index = 0; index < firstWaveCount; index++)
            {
                requests[index] = coordinator.RequestAsync("dialogue", sources[index]);
            }
            await Task.WhenAll(requests.Take(firstWaveCount)).WaitAsync(TimeSpan.FromSeconds(5));
            for (var index = firstWaveCount; index < sources.Length; index++)
            {
                requests[index] = coordinator.RequestAsync("dialogue", sources[index]);
            }
            var translations = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));

            var batches = provider.Requests;
            Assert.All(batches, batch => Assert.InRange(batch.Count, 1, 20));
            Assert.All(batches, batch => Assert.Equal(
                batch.Count, batch.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count()));
            var submitted = batches.SelectMany(batch => batch).ToArray();
            Assert.Equal(sources.Length, submitted.Length);
            Assert.Equal(
                sources.OrderBy(text => text, StringComparer.Ordinal),
                submitted.Select(item => item.Text).OrderBy(text => text, StringComparer.Ordinal));
            Assert.Equal(Enumerable.Range(0, 40).Select(index => "译文" + index), translations);
        }
    }

    [Fact]
    public async Task CoordinatorCompletesAValidatedStreamedItemBeforeTheProviderTurnEnds()
    {
        using var temporary = new TemporaryDirectory();
        var cachePath = Path.Combine(temporary.Path, "cache.json");
        var cache = new TranslationCache(cachePath);
        var provider = new BlockingStreamingProvider();
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
        };
        await using var coordinator = new TranslationCoordinator(
            cache,
            provider,
            settings,
            minimumRequestInterval: TimeSpan.Zero);

        var first = coordinator.RequestAsync("dialogue", "First");
        var second = coordinator.RequestAsync("dialogue", "Second");
        await provider.FirstItemEmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("流式-First", await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(provider.TurnCompleted.Task.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "First", out var inMemory));
        Assert.Equal("流式-First", inMemory);

        provider.Release.TrySetResult();
        Assert.Equal("流式-Second", await second.WaitAsync(TimeSpan.FromSeconds(5)));
        await provider.TurnCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => File.Exists(cachePath));
        var reloaded = new TranslationCache(cachePath);
        Assert.True(reloaded.TryGet("en", "zh-CN", "dialogue", "First", out var persisted));
        Assert.Equal("流式-First", persisted);
    }

    [Fact]
    public async Task CoordinatorHonorsProviderCapacityBelowTheStreamingMicroBatchLimit()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new CapacityRecordingProvider(
            maximumBatchItems: 5,
            maximumBatchUtf8Bytes: 192 * 1024);
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            provider,
            settings,
            minimumRequestInterval: TimeSpan.Zero);

        var requests = Enumerable.Range(0, 12)
            .Select(index => coordinator.RequestAsync("dialogue", "Source " + index))
            .ToArray();
        var translations = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(10));

        // Requests arrive while the producer forms batches; a currently visible
        // queue can yield a partially filled batch. Capacity and exact full
        // coverage are the contract, not a particular partition or call order.
        var batchSizes = provider.BatchSizes.ToArray();
        Assert.All(batchSizes, size => Assert.InRange(size, 1, provider.MaximumBatchItems));
        Assert.Equal(requests.Length, batchSizes.Sum());
        Assert.Equal(
            Enumerable.Range(0, requests.Length).Select(index => "译文-Source " + index),
            translations);
    }

    [Fact]
    public async Task CoordinatorStopsAfterFourTransientAttemptsAndDisposesTheProvider()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new AlwaysTransientProvider();
        var statuses = new System.Collections.Concurrent.ConcurrentQueue<string>();
        string? translation;
        await using (var coordinator = new TranslationCoordinator(
                         new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
                         provider,
                         new AppSettings { PrimaryTranslationEngine = "test", 
                              SourceLanguage = "en",
                              TargetLanguage = "zh-CN",
                              WorkerParallelism = 1,
                          },
                         minimumRequestInterval: TimeSpan.Zero,
                         transientRetryBaseDelay: TimeSpan.FromMilliseconds(1)))
        {
            coordinator.StatusChanged += statuses.Enqueue;
            translation = await coordinator.RequestAsync("dialogue", "Never succeeds")
                .WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Null(translation);
        Assert.Equal(4, provider.CallCount);
        Assert.True(provider.Disposed);
        Assert.Contains(statuses, status => status.Contains(
            "已达到最多 4 次自动尝试",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoordinatorRetainsTheSameBatchAcrossHttp429AndRetriesIt()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new RecordingProvider((call, items) =>
        {
            if (call == 1)
            {
                throw new TranslationProviderException(
                    "rate limited",
                    isTransient: true,
                    errorCode: "HTTP 429",
                    retryAfter: TimeSpan.FromMilliseconds(1));
            }

            return items.ToDictionary(
                item => item.Id,
                item => item.Text == "A" ? "甲" : "乙",
                StringComparer.Ordinal);
        });
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            provider,
            settings,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(1));
        var statuses = new System.Collections.Concurrent.ConcurrentQueue<string>();
        coordinator.StatusChanged += statuses.Enqueue;

        var translations = await Task.WhenAll(
            coordinator.RequestAsync("dialogue", "A"),
            coordinator.RequestAsync("dialogue", "B"));

        Assert.Equal(new[] { "甲", "乙" }, translations);
        Assert.Equal(2, provider.CallCount);
        Assert.Equal(
            provider.Requests[0].Select(item => item.Text),
            provider.Requests[1].Select(item => item.Text));
        Assert.Contains(statuses, value => value.Contains("保留当前 2 条", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoordinatorRetainsTheSameBatchAcrossRepeatedHttp503UntilRecovery()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new RecordingProvider((call, items) =>
        {
            if (call <= 3)
            {
                throw new TranslationProviderException(
                    "temporarily unavailable",
                    isTransient: true,
                    errorCode: "HTTP 503",
                    retryAfter: TimeSpan.FromMilliseconds(1));
            }

            return items.ToDictionary(
                item => item.Id,
                item => item.Text == "A" ? "甲" : "乙",
                StringComparer.Ordinal);
        });
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            provider,
            settings,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromMilliseconds(1));
        var statuses = new System.Collections.Concurrent.ConcurrentQueue<string>();
        coordinator.StatusChanged += statuses.Enqueue;

        var translations = await Task.WhenAll(
            coordinator.RequestAsync("dialogue", "A"),
            coordinator.RequestAsync("dialogue", "B"));

        Assert.Equal(new[] { "甲", "乙" }, translations);
        Assert.Equal(4, provider.CallCount);
        Assert.All(
            provider.Requests,
            request => Assert.Equal(new[] { "A", "B" }, request.Select(item => item.Text)));
        Assert.Contains(statuses, value => value.Contains("HTTP 503", StringComparison.Ordinal));
        Assert.Contains(statuses, value => value.Contains("服务已恢复", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoordinatorRetriesTemporaryNetworkFailureUntilRecovery()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new RecordingProvider((call, items) =>
        {
            if (call <= 2)
            {
                throw new TranslationProviderException(
                    "temporary network failure",
                    isTransient: true,
                    errorCode: "NETWORK",
                    retryAfter: TimeSpan.FromMilliseconds(1));
            }

            return items.ToDictionary(
                item => item.Id,
                _ => "恢复成功",
                StringComparer.Ordinal);
        });
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            provider,
            settings,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromMilliseconds(1));

        var translation = await coordinator.RequestAsync("dialogue", "Recover me");

        Assert.Equal("恢复成功", translation);
        Assert.Equal(3, provider.CallCount);
    }

    [Fact]
    public async Task CoordinatorSpacesConsecutiveCatalogBatchesThroughOneRequestGate()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new RecordingProvider(items => items.ToDictionary(
            item => item.Id,
            item => item.Text == "Source 20"
                ? "批二"
                : "批一-" + item.Text["Source ".Length..],
            StringComparer.Ordinal));
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        var interval = TimeSpan.FromMilliseconds(100);
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            provider,
            settings,
            interval);

        var sources = Enumerable.Range(0, 21).Select(index => "Source " + index).ToArray();
        var requests = sources
            .Select(source => coordinator.RequestAsync("dialogue", source))
            .ToArray();
        var translations = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));

        // Twenty is a cap. Concurrent producers can legitimately drain a
        // partial batch, but every actual submission must share the same gate.
        var batches = provider.Requests;
        Assert.All(batches, batch => Assert.InRange(batch.Count, 1, 20));
        Assert.Equal(sources.Order(StringComparer.Ordinal),
            batches.SelectMany(batch => batch).Select(item => item.Text).Order(StringComparer.Ordinal));
        Assert.Equal(Enumerable.Range(0, 21).Select(index => index == 20 ? "批二" : "批一-" + index), translations);
        var callTimes = provider.CallTimes;
        Assert.Equal(batches.Count, callTimes.Count);
        Assert.True(callTimes.Count >= 2, "The catalog exceeds one batch, so the interval assertion must run.");
        for (var index = 1; index < callTimes.Count; index++)
        {
            var elapsed = callTimes[index] - callTimes[index - 1];
            Assert.True(elapsed >= TimeSpan.FromMilliseconds(75),
                $"Requests {index} and {index + 1} were only {elapsed} apart.");
        }
    }

    [Fact]
    public async Task BridgeReadsSeveralLowercaseJsonMessagesBeforeTheProviderBatchCompletes()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new RecordingProvider(items => items.ToDictionary(
            item => item.Id,
            item => item.Text switch
            {
                "A" => "甲",
                "B" => "乙",
                "C" => "丙",
                _ => throw new InvalidOperationException("Unexpected source text."),
            },
            StringComparer.Ordinal));
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            provider,
            settings);
        await using var server = new BridgeServer(coordinator);
        var port = server.Start();

        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        await writer.WriteLineAsync("{\"type\":\"lookup\",\"id\":\"d1\",\"kind\":\"dialogue\",\"text\":\"A\"}");
        await writer.WriteLineAsync("{\"type\":\"lookup\",\"id\":\"m1\",\"kind\":\"menu\",\"text\":\"B\"}");
        await writer.WriteLineAsync("{\"type\":\"lookup\",\"id\":\"m2\",\"kind\":\"menu\",\"text\":\"C\"}");

        var responses = new List<string?>();
        for (var index = 0; index < 3; index++)
        {
            responses.Add(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.All(responses, response => Assert.Contains("\"type\":\"translation\"", response));
        Assert.InRange(provider.CallCount, 1, 3);
        Assert.All(provider.Requests, request => Assert.InRange(request.Count, 1, 4));
    }

    [Fact]
    public async Task BridgeJoinsAVisibleDuplicateToTheAlreadyRunningProviderBatch()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new BlockingRecordingProvider(_ => "同一译文");
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            provider,
            settings,
            TimeSpan.Zero);
        await using var server = new BridgeServer(coordinator);
        var debug = new System.Collections.Concurrent.ConcurrentQueue<string>();
        server.DebugMessage += debug.Enqueue;
        var port = server.Start();

        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };

        await writer.WriteLineAsync(
            "{\"type\":\"lookup\",\"id\":\"catalog\",\"kind\":\"dialogue\",\"text\":\"Same line\"}");
        await provider.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await writer.WriteLineAsync(
            "{\"type\":\"lookup\",\"id\":\"visible\",\"kind\":\"dialogue\",\"text\":\"Same line\"}");
        await WaitUntilAsync(() => debug.Any(
            line => line.Contains("等待已有批次 [dialogue] Same line", StringComparison.Ordinal)));

        provider.Release.TrySetResult();
        var responses = new[]
        {
            await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)),
            await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)),
        };

        Assert.Equal(1, provider.CallCount);
        Assert.All(responses, response =>
        {
            using var document = System.Text.Json.JsonDocument.Parse(response!);
            Assert.Equal(
                "同一译文",
                document.RootElement.GetProperty("translation").GetString());
        });
        Assert.Contains(responses, response => response!.Contains("\"id\":\"catalog\"", StringComparison.Ordinal));
        Assert.Contains(responses, response => response!.Contains("\"id\":\"visible\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BridgeHotfixHandshakeResetsUnfinishedBridgeRequests()
    {
        using var temporary = new TemporaryDirectory();
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            new RecordingProvider(_ => new Dictionary<string, string>()),
            settings);

        using var reservation = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var requestedPort = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        await using var server = new BridgeServer(coordinator, requestedPort);
        var identifiedProcess = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        server.BridgeProcessIdentified += processId =>
            identifiedProcess.TrySetResult(processId);
        Assert.Equal(requestedPort, server.Start());
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, requestedPort);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };

        await writer.WriteLineAsync("{\"type\":\"bridge_hello\",\"pid\":4321}");
        var response = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("{\"type\":\"bridge_reset\"}", response);
        Assert.Equal(
            4321,
            await identifiedProcess.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void RuntimeSessionStoreReopensTheExactStillRunningGameProcess()
    {
        using var temporary = new TemporaryDirectory();
        using var current = Process.GetCurrentProcess();
        var executable = current.MainModule!.FileName;
        var session = RuntimeSessionStore.Create(executable, current.Id, 34567);
        RuntimeSessionStore.Save(temporary.Path, session);

        var opened = RuntimeSessionStore.TryOpenLiveGame(
            temporary.Path,
            executable,
            out var restored,
            out var process);

        using (process)
        {
            Assert.True(opened);
            Assert.Equal(session, restored);
            Assert.Equal(current.Id, process!.Id);
        }

        RuntimeSessionStore.Delete(temporary.Path);
        Assert.False(File.Exists(RuntimeSessionStore.PathFor(temporary.Path)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(21)]
    public void RuntimeSessionStoreRejectsBridgesWithoutHotReload(int legacyVersion)
    {
        using var temporary = new TemporaryDirectory();
        using var current = Process.GetCurrentProcess();
        var executable = current.MainModule!.FileName;
        File.WriteAllText(
            RuntimeSessionStore.PathFor(temporary.Path),
            $$"""
              {
                "version": {{legacyVersion}},
                "gameExecutable": {{System.Text.Json.JsonSerializer.Serialize(executable)}},
                "gameProcessId": {{current.Id}},
                "bridgePort": 34567
              }
              """);

        Assert.False(RuntimeSessionStore.TryOpenLiveGame(
            temporary.Path,
            executable,
            out var restored,
            out var process));
        Assert.Null(restored);
        Assert.Null(process);
    }

    [Fact]
    public void RuntimeSessionStoreAcceptsTheRealRenPyProcessUnderLibWindows()
    {
        var root = Path.Combine(Path.GetTempPath(), "RenPy Game");
        var selected = Path.Combine(root, "Example Game.exe");
        var actual = Path.Combine(root, "lib", "windows-i686", "Example Game.exe");
        var unrelated = Path.Combine(root, "tools", "Example Game.exe");

        Assert.True(RuntimeSessionStore.IsRuntimeExecutable(selected, selected));
        Assert.True(RuntimeSessionStore.IsRuntimeExecutable(selected, actual));
        Assert.False(RuntimeSessionStore.IsRuntimeExecutable(selected, unrelated));
        Assert.False(RuntimeSessionStore.IsRuntimeExecutable(
            selected,
            Path.Combine(root, "lib", "windows-i686", "Other.exe")));
    }

    [Fact]
    public async Task BridgeAcknowledgesAFailedLookupSoBackgroundPrefetchCanAdvance()
    {
        using var temporary = new TemporaryDirectory();
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        var provider = new RecordingProvider((_, _) => throw new TranslationProviderException(
            "bad request",
            isTransient: false,
            errorCode: "HTTP 400"));
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            provider,
            settings,
            TimeSpan.Zero);
        await using var server = new BridgeServer(coordinator);
        var port = server.Start();

        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        await writer.WriteLineAsync(
            "{\"type\":\"lookup\",\"id\":\"d1\",\"kind\":\"dialogue\",\"text\":\"A\",\"context\":\"route/a\"}");

        var response = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var responseDocument = System.Text.Json.JsonDocument.Parse(response!);

        Assert.Equal("translation_failed", responseDocument.RootElement.GetProperty("type").GetString());
        Assert.Equal("d1", responseDocument.RootElement.GetProperty("id").GetString());
        Assert.Equal("route/a", responseDocument.RootElement.GetProperty("context").GetString());
    }

    [Fact]
    public async Task BridgeReportsUnityCaptureBeforeItSubmitsAnyTranslation()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new RecordingProvider(items => items.ToDictionary(
            item => item.Id,
            _ => "打开车门",
            StringComparer.Ordinal));
        var settings = new AppSettings { PrimaryTranslationEngine = "test", 
            SourceLanguage = "en",
            TargetLanguage = "zh-CN",
            WorkerParallelism = 1,
        };
        using var timeline = new TranslationTimeline(
            Path.Combine(temporary.Path, "translation-timeline.jsonl"),
            sessionId: "bridge-capture-test");
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "cache.json")),
            provider,
            settings,
            timeline: timeline);
        await using var server = new BridgeServer(coordinator, timeline: timeline);
        var debug = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var observations = new System.Collections.Concurrent.ConcurrentQueue<BridgeRuntimeTextObservation>();
        server.DebugMessage += debug.Enqueue;
        server.RuntimeTextObserved += observations.Enqueue;
        var port = server.Start();

        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        await writer.WriteLineAsync(
            "{\"type\":\"capture\",\"id\":\"u1\",\"kind\":\"menu\",\"text\":\"Open the car door\"," +
            "\"context\":\"menu/car\",\"node_id\":\"unity:42\",\"branch_path\":\"door/open\"}");
        await WaitUntilAsync(() => debug.Any(line => line.Contains("捕获 [menu]", StringComparison.Ordinal)));
        await WaitUntilAsync(() => !observations.IsEmpty);

        Assert.Equal(0, provider.CallCount);
        var observation = Assert.Single(observations);
        Assert.Equal("u1", observation.MessageId);
        Assert.Equal("menu", observation.Kind);
        Assert.Equal("Open the car door", observation.Text);
        Assert.Equal("menu/car", observation.Context);
        Assert.Equal("unity:42", observation.Location);
        Assert.True(timeline.Flush());
        using var timelineStream = new FileStream(
            timeline.Path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var timelineReader = new StreamReader(timelineStream, Encoding.UTF8);
        var timelineLines = new List<string>();
        while (await timelineReader.ReadLineAsync() is { } timelineLine)
        {
            timelineLines.Add(timelineLine);
        }
        using (var timelineEvent = System.Text.Json.JsonDocument.Parse(
                   timelineLines
                       .Single(line => line.Contains("\"event\":\"capture\"", StringComparison.Ordinal))))
        {
            Assert.Equal(
                "Open the car door",
                timelineEvent.RootElement.GetProperty("text").GetString());
            Assert.Equal("unity:42", timelineEvent.RootElement.GetProperty("location").GetString());
        }

        await writer.WriteLineAsync(
            "{\"type\":\"lookup\",\"id\":\"u1\",\"kind\":\"menu\",\"text\":\"Open the car door\"," +
            "\"context\":\"menu/car\",\"speaker_key\":\"player\",\"speaker_display\":\"Alex\"," +
            "\"node_id\":\"unity:42\",\"branch_path\":\"door/open\"}");
        var response = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));

        using var responseDocument = System.Text.Json.JsonDocument.Parse(response!);
        Assert.Equal("打开车门", responseDocument.RootElement.GetProperty("translation").GetString());
        Assert.Equal("menu/car", responseDocument.RootElement.GetProperty("context").GetString());
        var submitted = provider.Requests.Single().Single();
        Assert.Equal("player", submitted.SpeakerKey);
        Assert.Equal("Alex", submitted.SpeakerDisplay);
        Assert.Equal("unity:42", submitted.NodeId);
        Assert.Equal("door/open", submitted.BranchPath);
        await WaitUntilAsync(() => debug.Any(
            line => line.Contains("返回 [menu]", StringComparison.Ordinal)));
        Assert.Contains(debug, line => line.Contains("加入待翻译批次 [menu]", StringComparison.Ordinal));
        Assert.Contains(debug, line => line.Contains("返回 [menu]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CatalogScannerPrioritizesRuntimeMissesAndRoundTripsTheirExactContext()
    {
        using var temporary = new TemporaryDirectory();
        var telemetryDirectory = Path.Combine(temporary.Path, "LiveTranslatorData");
        Directory.CreateDirectory(telemetryDirectory);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("Dynamic line 42"));
        File.WriteAllText(
            Path.Combine(telemetryDirectory, "runtime-misses.tsv"),
            $"dialogue\t{encoded}\tDialogueBox.ShowDialogue\n" +
            $"dialogue\t{encoded}\tDialogueBox.ShowDialogue\n" +
            "menu\tnot-base64\tChoiceWindow.AddChoice\n" +
            $"ui\t{encoded}\tStatusText.set_text\n");

        var scanner = new GameTextCatalogScanner();
        var entries = scanner.ScanDirectory(temporary.Path, GameEngineKind.RenPy);

        var runtimeMiss = Assert.Single(entries.Where(entry => entry.Node == "line:1"));
        Assert.Equal("dialogue", runtimeMiss.Kind);
        Assert.Equal("Dynamic line 42", runtimeMiss.Text);
        Assert.Equal("DialogueBox.ShowDialogue", runtimeMiss.Context);
        Assert.Equal("LiveTranslatorData/runtime-misses.tsv", runtimeMiss.Source);
        Assert.Equal("line:1", runtimeMiss.Node);
        Assert.DoesNotContain(entries, entry => entry.Kind == "dialogue"
            && entry.Node.StartsWith("runtime-template:", StringComparison.Ordinal));
        var runtimeTemplate = Assert.Single(entries.Where(entry =>
            entry.Node == "runtime-template:line:4"));
        Assert.Equal("ui", runtimeTemplate.Kind);
        Assert.Equal("Dynamic line {0}", runtimeTemplate.Text);
        Assert.Equal("StatusText.set_text", runtimeTemplate.Context);

        var catalogPath = Path.Combine(temporary.Path, "catalog.json");
        await scanner.SaveCatalogAsync(catalogPath, entries);
        var loaded = await scanner.LoadCatalogAsync(catalogPath);

        Assert.Equal(entries, loaded);
        var json = File.ReadAllText(catalogPath);
        Assert.Contains("\"schemaVersion\":1", json, StringComparison.Ordinal);
        Assert.Contains("DialogueBox.ShowDialogue", json, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeMissReaderCanReadWhileUnityBridgeKeepsTelemetryOpen()
    {
        using var temporary = new TemporaryDirectory();
        var telemetryDirectory = Path.Combine(temporary.Path, "LiveTranslatorData");
        Directory.CreateDirectory(telemetryDirectory);
        var path = Path.Combine(telemetryDirectory, "runtime-misses.tsv");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "Old Man takes <color=#E45656>24</color> damage!"));

        using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
        };
        writer.WriteLine($"ui\t{encoded}\tUnity.TMPro.TMP_Text.set_text");

        var entries = GameTextCatalogScanner.ReadRuntimeMisses(temporary.Path);

        var entry = Assert.Single(entries);
        Assert.Equal("Old Man takes <color=#E45656>24</color> damage!", entry.Text);
        writer.WriteLine($"ui\t{encoded}\tUnity.TMPro.TMP_Text.set_text");
    }

    [Fact]
    public void RuntimeMissTrackerAllowsDifferentCandidatesToShareOneCompletedTask()
    {
        var sharedCompletedTask = Task.FromResult(true);
        var tracker = new KeyedInFlightRequests<string>();

        tracker.Add("ui\u001eSpike the Bandit", "name", sharedCompletedTask);
        tracker.Add("ui\u001eSpike the Bandit jams his tongue inside Cibelle's wet mouth!", "line", sharedCompletedTask);

        Assert.Equal(2, tracker.Count);
        Assert.Equal(
            ["name", "line"],
            tracker.Completed.Select(entry => entry.State).ToArray());
        Assert.Single(tracker.DistinctTasks);
        Assert.True(tracker.Remove("ui\u001eSpike the Bandit", out var removed));
        Assert.Equal("name", removed.State);
        Assert.Equal(1, tracker.Count);
    }

    [Theory]
    [InlineData(
        "AddHText.<DialogueKiss>g__narrative|50_0",
        " jams his tongue inside Cibelle's wet mouth!",
        "{0} jams his tongue inside Cibelle's wet mouth!")]
    [InlineData(
        "AddHText.<DialogueHandjob>g__narrative|54_0",
        " ignores Cibelle's pleas, thrusting his shaft into her grasp!",
        "{0} ignores Cibelle's pleas, thrusting his shaft into her grasp!")]
    [InlineData(
        "AddHText.<DialogueBreastGrab>g__narrative|95_0",
        "'s brutal kneading makes Cibelle flinch!",
        "{0}'s brutal kneading makes Cibelle flinch!")]
    public void CibelleScannerRebuildsLongLeadingNarrativeFragments(
        string context,
        string fragment,
        string expected)
    {
        Assert.True(GameTextCatalogScanner.TryCreateCibelleLeadingCaptureTemplate(
            context,
            fragment,
            out var template));
        Assert.Equal(expected, template);
    }

    [Theory]
    [InlineData("AddHText.<DialogueKiss>g__narrative|50_0", " !")]
    [InlineData("AddHText.DialogueKiss", " jams his tongue inside Cibelle's wet mouth!")]
    [InlineData("OtherType.<DialogueKiss>g__narrative|50_0", " jams his tongue inside Cibelle's wet mouth!")]
    [InlineData("AddHText.<DialogueKiss>g__narrative|50_0", "Cibelle kisses the enemy!")]
    public void CibelleScannerRejectsUnsafeLeadingCaptureFragments(string context, string fragment)
    {
        Assert.False(GameTextCatalogScanner.TryCreateCibelleLeadingCaptureTemplate(
            context,
            fragment,
            out _));
    }

    [Theory]
    [InlineData("CAB-0123456789abcdef")]
    [InlineData("CAB-UPPERCASE")]
    [InlineData("sharedassets0.assets")]
    [InlineData("globalgamemanagers")]
    [InlineData("level12")]
    public void UnitySerializedFileFilterIncludesCommonBundleEntryNames(string name)
    {
        Assert.True(GameTextCatalogScanner.IsSerializedUnityFileName(name));
    }

    [Theory]
    [InlineData("archive.resS")]
    [InlineData("CAB-0123456789abcdef.resS")]
    [InlineData("CAB-0123456789abcdef.resource")]
    [InlineData("folder/CAB-UPPERCASE.RESS")]
    [InlineData("random.bin")]
    [InlineData("level-name")]
    public void UnitySerializedFileFilterRejectsNonSerializedCompanions(string name)
    {
        Assert.False(GameTextCatalogScanner.IsSerializedUnityFileName(name));
    }

    [Theory]
    [InlineData("<color=#99FF86>Intact</color>")]
    [InlineData("<color=#DD5F5F>Taken</color>")]
    [InlineData("<color=#FFF7D3>END</color>")]
    [InlineData("<b>Visible</b>")]
    public void RichTextVisibilityDetectsTextWrappedEntirelyInTags(string text)
    {
        Assert.True(GameTextCatalogScanner.HasVisibleTextOutsideRichTextTags(text));
    }

    [Theory]
    [InlineData("<b>")]
    [InlineData("</color>")]
    [InlineData("<sprite name=coin>")]
    [InlineData("")]
    public void RichTextVisibilityRejectsPureControlTags(string text)
    {
        Assert.False(GameTextCatalogScanner.HasVisibleTextOutsideRichTextTags(text));
    }

    [Fact]
    public void CatalogScannerFindsRenPyDialogueMenusScreenTextAndPlainFiles()
    {
        using var temporary = new TemporaryDirectory();
        var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, "script.rpy"), """
            label start:
                e "Welcome, traveler."
                show text "Several hours later."
                show expression Text("The next morning.", size=24) as subtitle
                show expression Text("An incomplete dynamic part " + name) as subtitle
                show painting "image/path.png"
                menu:
                    "Open the door":
                        pass

            screen preferences():
                textbutton _("Settings") action NullAction()
                text _("Health")
                # text "Comment only"
            """);
        File.WriteAllText(
            Path.Combine(game, "credits.txt"),
            "Credits\nAssets/UI/icon.png\n0123456789abcdef0123456789abcdef\n");
        File.WriteAllText(
            Path.Combine(temporary.Path, "log.txt"),
            "Runtime warning that must not be translated.\n");
        CreateRpa3(
            Path.Combine(game, "archive.rpa"),
            "game/archive_script.rpy",
            Encoding.UTF8.GetBytes("""
                label archived:
                    "Dialogue from RPA."
                    menu:
                        "Archived choice":
                            pass
                """));
        File.WriteAllBytes(
            Path.Combine(game, "compiled.rpyc"),
            CompressZlib(BuildPickleString("Compiled RPYC choice")));
        File.WriteAllBytes(
            Path.Combine(game, "compiled-ui.rpyc"),
            CompressZlib(BuildPickleString("\"Messages\"")));
        File.WriteAllBytes(
            Path.Combine(game, "compiled-metadata.rpyc"),
            CompressZlib(BuildPickleString("Screen")));
        File.WriteAllBytes(
            Path.Combine(game, "compiled-expression.rpyc"),
            CompressZlib(BuildPickleString("\"Hello %s\" % name")));
        File.WriteAllBytes(
            Path.Combine(game, "compiled-narration.rpyc"),
            CompressZlib(BuildPickleString("Unfortunately, the light went out.")));
        File.WriteAllBytes(
            Path.Combine(game, "compiled-unicode-expression.rpyc"),
            CompressZlib(BuildPickleString("u\"An incomplete expression %s\" % name")));
        File.WriteAllBytes(
            Path.Combine(game, "compiled-prose.rpyc"),
            CompressZlib(BuildPickleStrings(
                "(Я не заметил, как стемнело...)",
                "Upstairs in the empty room, the radio went quiet.",
                "DNA and other evidence led them to the house.")));
        var compiledCode = """
            phone_add_message(
                thread_id="maya",
                thread_name="Maya",
                text="Read the complete file now.",
                app="sms",
                username="@maya.test",
                creator="Display Person"
            )
            metadata = {"action": "send message", "description": "Cafe wages"}
            """;
        File.WriteAllBytes(
            Path.Combine(game, "compiled-code.rpyc"),
            CompressZlib(BuildPickleString(compiledCode)));
        var compiledCodeWithoutLiterals = """
            @gui.variant
            def touch():
                gui.text_size = 45
                renpy.restart_interaction()
            """;
        File.WriteAllBytes(
            Path.Combine(game, "compiled-code-no-literals.rpyc"),
            CompressZlib(BuildPickleString(compiledCodeWithoutLiterals)));
        var compiledCallWithoutLiterals = """
            Transform(
                crop=tile_crop,
                xysize=tile_size
            )
            """;
        File.WriteAllBytes(
            Path.Combine(game, "compiled-call-no-literals.rpyc"),
            CompressZlib(BuildPickleString(compiledCallWithoutLiterals)));
        const string compiledVisibleMultiline = "First visible line.\nSecond visible line.";
        File.WriteAllBytes(
            Path.Combine(game, "compiled-visible-multiline.rpyc"),
            CompressZlib(BuildPickleString(compiledVisibleMultiline)));
        const string compiledInternalDialogue =
            "call screen internal_dialogue(\"A focused story line.\")";
        File.WriteAllBytes(
            Path.Combine(game, "compiled-internal-dialogue.rpyc"),
            CompressZlib(BuildPickleString(compiledInternalDialogue)));
        const string compiledInternalMenu =
            "call screen internal_dialogue_menu(\"What now?\",[(\"Open the phone\", \"open\"), (\"Wait quietly\", \"wait\")])";
        File.WriteAllBytes(
            Path.Combine(game, "compiled-internal-menu.rpyc"),
            CompressZlib(BuildPickleString(compiledInternalMenu)));
        const string compiledCondition =
            "route_active and route_waiting and route_selected is None";
        File.WriteAllBytes(
            Path.Combine(game, "compiled-condition.rpyc"),
            CompressZlib(BuildPickleString(compiledCondition)));
        const string compiledParentheticalVisible = "(Thinking out loud.)";
        File.WriteAllBytes(
            Path.Combine(game, "compiled-parenthetical-visible.rpyc"),
            CompressZlib(BuildPickleString(compiledParentheticalVisible)));
        var compiledControls = new[]
        {
            "not route_ready",
            "PHONE_SCREEN_W - 80",
            "(row, column) in winning_cells",
            "pause (1.0)",
            "play overlay_audio \"audio/steps.mp3\" volume 1.0 loop",
            "left, right = pair",
            "queue[:] = []",
            "[False, False, False]",
        };
        for (var index = 0; index < compiledControls.Length; index++)
        {
            File.WriteAllBytes(
                Path.Combine(game, $"compiled-control-{index}.rpyc"),
                CompressZlib(BuildPickleString(compiledControls[index])));
        }
        const string compiledDynamicVisible = "(\"Preparing... %ss\" % seconds)";
        File.WriteAllBytes(
            Path.Combine(game, "compiled-dynamic-visible.rpyc"),
            CompressZlib(BuildPickleString(compiledDynamicVisible)));
        var compiledReplyCollection = """
            INSTA_REPLY_BANK = {
                ("maya", "neutral"): [
                    "iconic",
                    "a complete visible reply"
                ]
            }
            """;
        File.WriteAllBytes(
            Path.Combine(game, "compiled-reply-collection.rpyc"),
            CompressZlib(BuildPickleString(compiledReplyCollection)));
        var compiledKeywordCollection = """
            _TOPIC_KEYWORDS = {
                "sad": ["broke up", "can't do this"]
            }
            """;
        File.WriteAllBytes(
            Path.Combine(game, "compiled-keyword-collection.rpyc"),
            CompressZlib(BuildPickleString(compiledKeywordCollection)));

        var entries = new GameTextCatalogScanner().ScanDirectory(
            temporary.Path,
            GameEngineKind.RenPy);

        Assert.Contains(entries, entry =>
            entry.Kind == "dialogue" && entry.Text == "Welcome, traveler.");
        Assert.Contains(entries, entry =>
            entry.Kind == "menu" && entry.Text == "Open the door");
        Assert.Contains(entries, entry =>
            entry.Kind == "menu" && entry.Text == "Settings");
        Assert.Contains(entries, entry =>
            entry.Kind == "ui" && entry.Text == "Health");
        Assert.Contains(entries, entry => entry.Text == "Credits");
        Assert.Contains(entries, entry => entry.Text == "Dialogue from RPA."
            && entry.Source.Contains("archive.rpa!game/archive_script.rpy", StringComparison.Ordinal));
        Assert.Contains(entries, entry => entry.Text == "Archived choice" && entry.Kind == "menu");
        Assert.Contains(entries, entry => entry.Text == "Compiled RPYC choice"
            && entry.Source.EndsWith("compiled.rpyc", StringComparison.Ordinal));
        Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "Messages"
            && entry.Source.EndsWith("compiled-ui.rpyc", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Text == "\"Messages\"");
        Assert.DoesNotContain(entries, entry => entry.Text == "Screen"
            && entry.Source.EndsWith("compiled-metadata.rpyc", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Text == "\"Hello %s\" % name");
        Assert.Contains(entries, entry => entry.Text == "Unfortunately, the light went out.");
        Assert.Contains(entries, entry => entry.Text == "(Я не заметил, как стемнело...)");
        Assert.Contains(entries, entry => entry.Text == "Upstairs in the empty room, the radio went quiet.");
        Assert.Contains(entries, entry => entry.Text == "DNA and other evidence led them to the house.");
        Assert.DoesNotContain(entries, entry => entry.Text.Contains("An incomplete expression", StringComparison.Ordinal));
        Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "Several hours later.");
        Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "The next morning.");
        Assert.DoesNotContain(entries, entry => entry.Text.StartsWith("An incomplete dynamic part", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Text == "image/path.png");
        Assert.Contains(entries, entry => entry.Kind == "ui"
            && entry.Text == "Read the complete file now."
            && entry.Source.EndsWith("compiled-code.rpyc", StringComparison.Ordinal));
        Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "Maya"
            && entry.Source.EndsWith("compiled-code.rpyc", StringComparison.Ordinal));
        Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "Cafe wages"
            && entry.Source.EndsWith("compiled-code.rpyc", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Text == compiledCode);
        Assert.DoesNotContain(entries, entry => entry.Text == compiledCodeWithoutLiterals);
        Assert.DoesNotContain(entries, entry => entry.Text == compiledCallWithoutLiterals);
        Assert.Contains(entries, entry => entry.Text == compiledVisibleMultiline);
        Assert.DoesNotContain(entries, entry => entry.Text == compiledInternalDialogue);
        Assert.Contains(entries, entry => entry.Kind == "ui"
            && entry.Text == "A focused story line.");
        Assert.DoesNotContain(entries, entry => entry.Text == compiledInternalMenu);
        Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "What now?");
        Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "Open the phone");
        Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "Wait quietly");
        Assert.DoesNotContain(entries, entry => entry.Text is "open" or "wait");
        Assert.DoesNotContain(entries, entry => entry.Text == compiledCondition);
        Assert.Contains(entries, entry => entry.Text == compiledParentheticalVisible);
        Assert.DoesNotContain(entries, entry => compiledControls.Contains(entry.Text));
        Assert.DoesNotContain(entries, entry => entry.Text == compiledDynamicVisible);
        Assert.Contains(entries, entry => entry.Kind == "ui"
            && entry.Text == "Preparing... %ss");
        Assert.Contains(entries, entry => entry.Kind == "ui" && entry.Text == "iconic");
        Assert.Contains(entries, entry => entry.Kind == "ui"
            && entry.Text == "a complete visible reply");
        Assert.DoesNotContain(entries, entry => entry.Text is "maya" or "neutral");
        Assert.DoesNotContain(entries, entry => entry.Text is "broke up" or "can't do this");
        Assert.DoesNotContain(entries, entry =>
            (entry.Text is "maya" or "sms" or "send message"
                or "@maya.test" or "Display Person")
            && entry.Source.EndsWith("compiled-code.rpyc", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Text.Contains("Assets/UI", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Text == "Comment only");
        Assert.DoesNotContain(entries, entry =>
            entry.Text == "Runtime warning that must not be translated.");
    }

    [Fact]
    public void CatalogScannerRejectsExecutablePickleOpcodesInRpaIndex()
    {
        using var temporary = new TemporaryDirectory();
        var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(game);
        CreateRpaWithIndex(
            Path.Combine(game, "hostile.rpa"),
            [0x80, 0x02, (byte)'c', ..Encoding.ASCII.GetBytes("builtins\nprint\n"), (byte)'.']);

        var exception = Record.Exception(() => new GameTextCatalogScanner().ScanDirectory(
            temporary.Path,
            GameEngineKind.RenPy));

        Assert.Null(exception);
    }

    [Fact]
    public void CatalogScannerSkipsOversizedBinUnicodeAndReadsLaterStringInSameCompiledPayload()
    {
        using var temporary = new TemporaryDirectory();
        var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(
            Path.Combine(game, "oversized-then-valid.rpyc"),
            CompressZlib(BuildPickleStrings(
                new string('x', 65_537),
                "Normal compiled text after oversized value.")));

        var diagnostics = new List<CatalogScanDiagnostic>();
        var scanner = new GameTextCatalogScanner(diagnostics.Add);
        var entries = scanner.ScanDirectory(
            temporary.Path,
            GameEngineKind.RenPy);

        Assert.Contains(entries, entry =>
            entry.Text == "Normal compiled text after oversized value."
            && entry.Source.EndsWith("oversized-then-valid.rpyc", StringComparison.Ordinal));
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("oversized_pickle_value", diagnostic.Reason);
        Assert.Equal(65_537, diagnostic.SizeBytes);
        Assert.Equal(1, scanner.SkippedItemCount);
    }

    [Fact]
    public void CatalogScannerSkipsTruncatedStandaloneRpycAndContinuesWithSibling()
    {
        using var temporary = new TemporaryDirectory();
        var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(
            Path.Combine(game, "00-truncated.rpyc"),
            CompressZlib(BuildTruncatedBinUnicodePickle()));
        File.WriteAllBytes(
            Path.Combine(game, "01-healthy.rpyc"),
            CompressZlib(BuildPickleString("Healthy sibling compiled dialogue.")));

        var entries = new GameTextCatalogScanner().ScanDirectory(
            temporary.Path,
            GameEngineKind.RenPy);

        Assert.Contains(entries, entry =>
            entry.Text == "Healthy sibling compiled dialogue."
            && entry.Source.EndsWith("01-healthy.rpyc", StringComparison.Ordinal));
    }

    [Fact]
    public void CatalogScannerSkipsMalformedFirstRpc2PayloadAndReadsSecondPayload()
    {
        using var temporary = new TemporaryDirectory();
        var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(
            Path.Combine(game, "mixed-payloads.rpyc"),
            BuildRpc2(
                CompressZlib(BuildTruncatedBinUnicodePickle()),
                CompressZlib(BuildPickleString("Healthy second RPC2 payload."))));

        var entries = new GameTextCatalogScanner().ScanDirectory(
            temporary.Path,
            GameEngineKind.RenPy);

        Assert.Contains(entries, entry =>
            entry.Text == "Healthy second RPC2 payload."
            && entry.Source.EndsWith("mixed-payloads.rpyc", StringComparison.Ordinal));
    }

    [Fact]
    public void CatalogScannerSkipsInvalidRpc2DescriptorAndReadsLaterSlot()
    {
        using var temporary = new TemporaryDirectory();
        var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(
            Path.Combine(game, "invalid-descriptor.rpyc"),
            BuildRpc2WithInvalidFirstDescriptor(
                CompressZlib(BuildPickleString("Healthy payload after invalid descriptor."))));

        var entries = new GameTextCatalogScanner().ScanDirectory(
            temporary.Path,
            GameEngineKind.RenPy);

        Assert.Contains(entries, entry =>
            entry.Text == "Healthy payload after invalid descriptor."
            && entry.Source.EndsWith("invalid-descriptor.rpyc", StringComparison.Ordinal));
    }

    [Fact]
    public void CatalogScannerSkipsMalformedRpaTextIntegerAndContinuesWithSiblingFile()
    {
        using var temporary = new TemporaryDirectory();
        var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(game);
        CreateRpaWithIndex(
            Path.Combine(game, "malformed-index.rpa"),
            [
                0x80,
                0x02,
                (byte)'}',
                (byte)'I',
                ..Encoding.ASCII.GetBytes("not-an-integer\n"),
                (byte)'.',
            ]);
        File.WriteAllText(
            Path.Combine(game, "sibling.rpy"),
            "label start:\n    e \"Sibling dialogue survives malformed RPA index.\"\n");

        var entries = new GameTextCatalogScanner().ScanDirectory(
            temporary.Path,
            GameEngineKind.RenPy);

        Assert.Contains(entries, entry =>
            entry.Text == "Sibling dialogue survives malformed RPA index."
            && entry.Source.EndsWith("sibling.rpy", StringComparison.Ordinal));
    }

    [Fact]
    public void CatalogScannerDoesNotSwallowCancellationAroundMalformedCompiledData()
    {
        using var temporary = new TemporaryDirectory();
        var game = Path.Combine(temporary.Path, "game");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(
            Path.Combine(game, "truncated.rpyc"),
            CompressZlib(BuildTruncatedBinUnicodePickle()));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            new GameTextCatalogScanner().ScanDirectory(
                temporary.Path,
                GameEngineKind.RenPy,
                cancellation.Token));
    }

    [Fact]
    public void CatalogScannerFindsRpgMakerDatabaseEventsChoicesAndPluginText()
    {
        using var temporary = new TemporaryDirectory();
        var webRoot = Path.Combine(temporary.Path, "www");
        var data = Path.Combine(webRoot, "data");
        var plugins = Path.Combine(webRoot, "js", "plugins");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(plugins);
        File.WriteAllText(
            Path.Combine(data, "Actors.json"),
            "[{\"id\":1,\"name\":\"Alice\",\"nickname\":\"Blade\",\"profile\":\"A wandering knight.\"}]");
        File.WriteAllText(Path.Combine(data, "Map001.json"), """
            {
              "displayName": "Moon Village",
              "events": [null, {
                "id": 1,
                "name": "EV001",
                "pages": [{"list": [
                  {"code": 101, "parameters": ["Actor1", 0, 0, 2, "Guide"]},
                  {"code": 401, "parameters": ["Choose your path."]},
                  {"code": 401, "parameters": ["\\C[27]天色已经暗了下来。"]},
                  {"code": 401, "parameters": ["\\C[27]Assets/UI/icon.png"]},
                  {"code": 102, "parameters": [["Fight", "Run"], -1, 0, 2, 0]},
                  {"code": 105, "parameters": [2, false]},
                  {"code": 405, "parameters": ["Long ago, the moon fell."]},
                  {"code": 320, "parameters": [1, "Luna"]}
                ]}]
              }]
            }
            """);
        File.WriteAllText(Path.Combine(webRoot, "js", "plugins.js"), """
            var $plugins = [
              {"name":"VisiblePlugin","status":true,"description":"","parameters":{
                "WindowTitle":"Treasure Room",
                "InternalPath":"Assets/UI/icon.png"
              }}
            ];
            """);
        File.WriteAllText(
            Path.Combine(plugins, "VisiblePlugin.js"),
            "$gameMessage.add(\"Plugin greeting\");\nthis.drawText(\"Inventory\", 0, 0);\n");

        var entries = new GameTextCatalogScanner().ScanDirectory(
            temporary.Path,
            GameEngineKind.RpgMakerMz);

        Assert.Contains(entries, entry => entry.Kind == "name" && entry.Text == "Alice");
        Assert.Contains(entries, entry => entry.Text == "A wandering knight.");
        Assert.Contains(entries, entry => entry.Text == "Moon Village");
        Assert.Contains(entries, entry => entry.Kind == "dialogue" && entry.Text == "Choose your path.");
        Assert.Contains(entries, entry => entry.Kind == "dialogue" && entry.Text == "\\C[27]天色已经暗了下来。");
        Assert.Contains(entries, entry => entry.Kind == "menu" && entry.Text == "Fight");
        Assert.Contains(entries, entry => entry.Kind == "dialogue" && entry.Text == "Long ago, the moon fell.");
        Assert.Contains(entries, entry => entry.Kind == "name" && entry.Text == "Luna");
        Assert.Contains(entries, entry => entry.Text == "Treasure Room");
        Assert.Contains(entries, entry => entry.Text == "Plugin greeting");
        Assert.Contains(entries, entry => entry.Text == "Inventory");
        Assert.DoesNotContain(entries, entry => entry.Text == "EV001");
        Assert.DoesNotContain(entries, entry => entry.Text.Contains("Assets/UI", StringComparison.Ordinal));
    }

    [Fact]
    public void CatalogScannerReadsManagedLdstrAndAlignedUnityObjectStringsWithoutRealGameFiles()
    {
        using var temporary = new TemporaryDirectory();
        Assert.Equal("Catalog scanner Unity dialogue fixture.", UnityLdstrFixture());
        Assert.Equal("<color=#99FF86>Intact</color>", UnityRichTextLdstrFixture());
        Assert.Equal("<b>", UnityPureTagLdstrFixture());
        var managed = Path.Combine(temporary.Path, "Fixture_Data", "Managed");
        Directory.CreateDirectory(managed);
        File.WriteAllBytes(Path.Combine(temporary.Path, "Fixture_Data", "resources.assets"), [1, 2, 3, 4]);
        File.Copy(
            typeof(CoreTests).Assembly.Location,
            Path.Combine(managed, "Assembly-CSharp.dll"));

        var entries = new GameTextCatalogScanner().ScanDirectory(
            temporary.Path,
            GameEngineKind.UnityMono);
        var managedEntry = Assert.Single(entries.Where(entry =>
            entry.Text == "Catalog scanner Unity dialogue fixture."
            && entry.Context.EndsWith(".UnityLdstrFixture", StringComparison.Ordinal)));
        Assert.Contains("CoreTests.UnityLdstrFixture", managedEntry.Context, StringComparison.Ordinal);
        Assert.Contains("@IL_", managedEntry.Node, StringComparison.Ordinal);
        Assert.Equal("Fixture_Data/Managed/Assembly-CSharp.dll", managedEntry.Source);
        Assert.Contains(entries, entry =>
            entry.Text == "<color=#99FF86>Intact</color>"
            && entry.Context.EndsWith(".UnityRichTextLdstrFixture", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry =>
            entry.Text == "<b>"
            && entry.Context.EndsWith(".UnityPureTagLdstrFixture", StringComparison.Ordinal));

        var visible = Encoding.UTF8.GetBytes("Save");
        var technical = Encoding.UTF8.GetBytes("Assets/UI/icon.png");
        var bytes = new byte[32];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0, 4), visible.Length);
        visible.CopyTo(bytes, 4);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8, 4), technical.Length);
        technical.CopyTo(bytes, 12);

        var strings = GameTextCatalogScanner.ExtractAlignedUtf8Strings(bytes);

        var extracted = Assert.Single(strings);
        Assert.Equal(0, extracted.Offset);
        Assert.Equal("Save", extracted.Text);

        var textAssetName = Encoding.UTF8.GetBytes("dialogue.json");
        var textAssetScript = Encoding.UTF8.GetBytes("{\"title\":\"TextAsset story\"}");
        var textAssetBytes = new byte[4 + 16 + 4 + textAssetScript.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
            textAssetBytes.AsSpan(0, 4),
            textAssetName.Length);
        textAssetName.CopyTo(textAssetBytes, 4);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
            textAssetBytes.AsSpan(20, 4),
            textAssetScript.Length);
        textAssetScript.CopyTo(textAssetBytes, 24);

        Assert.True(GameTextCatalogScanner.TryExtractUnityTextAsset(
            textAssetBytes,
            out var extractedName,
            out var extractedScript));
        Assert.Equal("dialogue.json", extractedName);
        Assert.Equal(textAssetScript, extractedScript);

        using var pluginTemporary = new TemporaryDirectory();
        var pluginManaged = Path.Combine(pluginTemporary.Path, "Plugin_Data", "Managed");
        Directory.CreateDirectory(pluginManaged);
        File.Copy(typeof(CoreTests).Assembly.Location, Path.Combine(pluginManaged, "StoryPlugin.dll"));
        var pluginEntries = new GameTextCatalogScanner().ScanDirectory(
            pluginTemporary.Path,
            GameEngineKind.UnityMono);
        Assert.Contains(pluginEntries, entry =>
            entry.Text == "Catalog scanner Unity dialogue fixture."
            && entry.Source.EndsWith("StoryPlugin.dll", StringComparison.Ordinal));
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string UnityLdstrFixture() => "Catalog scanner Unity dialogue fixture.";

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string UnityRichTextLdstrFixture() => "<color=#99FF86>Intact</color>";

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string UnityPureTagLdstrFixture() => "<b>";

    internal static void CreateRpa3(string path, string entryName, byte[] content)
    {
        var headerLength = Encoding.ASCII.GetByteCount("RPA-3.0 0000000000000000 00000000\n");
        var dataOffset = headerLength;
        var indexOffset = dataOffset + content.Length;
        using var pickle = new MemoryStream();
        using (var writer = new BinaryWriter(pickle, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((byte)0x80);
            writer.Write((byte)0x02);
            writer.Write((byte)'}');
            writer.Write((byte)'q');
            writer.Write((byte)0);
            WritePickleUnicode(writer, entryName);
            writer.Write((byte)'q');
            writer.Write((byte)1);
            writer.Write((byte)']');
            writer.Write((byte)'q');
            writer.Write((byte)2);
            writer.Write((byte)'(');
            writer.Write((byte)'J');
            writer.Write(dataOffset);
            writer.Write((byte)'J');
            writer.Write(content.Length);
            writer.Write((byte)'N');
            writer.Write((byte)'t');
            writer.Write((byte)'q');
            writer.Write((byte)3);
            writer.Write((byte)'a');
            writer.Write((byte)'s');
            writer.Write((byte)'.');
        }

        var header = Encoding.ASCII.GetBytes($"RPA-3.0 {indexOffset:X16} 00000000\n");
        using var archive = new MemoryStream();
        archive.Write(header);
        archive.Write(content);
        archive.Write(CompressZlib(pickle.ToArray()));
        File.WriteAllBytes(path, archive.ToArray());
    }

    private static void CreateRpaWithIndex(string path, byte[] pickle)
    {
        var header = Encoding.ASCII.GetBytes("RPA-3.0 0000000000000022 00000000\n");
        Assert.Equal(34, header.Length);
        using var archive = new MemoryStream();
        archive.Write(header);
        archive.Write(CompressZlib(pickle));
        File.WriteAllBytes(path, archive.ToArray());
    }

    private static byte[] BuildPickleString(string value)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write((byte)0x80);
        writer.Write((byte)0x02);
        WritePickleUnicode(writer, value);
        writer.Write((byte)'.');
        return stream.ToArray();
    }

    private static byte[] BuildPickleStrings(params string[] values)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write((byte)0x80);
        writer.Write((byte)0x02);
        foreach (var value in values)
        {
            WritePickleUnicode(writer, value);
        }

        writer.Write((byte)'.');
        return stream.ToArray();
    }

    private static byte[] BuildTruncatedBinUnicodePickle()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write((byte)0x80);
        writer.Write((byte)0x02);
        writer.Write((byte)'X');
        writer.Write(32);
        writer.Write(Encoding.UTF8.GetBytes("short"));
        return stream.ToArray();
    }

    private static byte[] BuildRpc2(params byte[][] payloads)
    {
        const int headerLength = 10;
        const int descriptorLength = 12;
        var payloadOffset = checked(headerLength + (payloads.Length + 1) * descriptorLength);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RENPY RPC2"));
        for (var index = 0; index < payloads.Length; index++)
        {
            writer.Write(checked((uint)(index + 1)));
            writer.Write(checked((uint)payloadOffset));
            writer.Write(checked((uint)payloads[index].Length));
            payloadOffset = checked(payloadOffset + payloads[index].Length);
        }

        writer.Write(0u);
        writer.Write(0u);
        writer.Write(0u);
        foreach (var payload in payloads)
        {
            writer.Write(payload);
        }

        return stream.ToArray();
    }

    private static byte[] BuildRpc2WithInvalidFirstDescriptor(byte[] validPayload)
    {
        const uint payloadOffset = 10 + 3 * 12;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RENPY RPC2"));
        writer.Write(1u);
        writer.Write(uint.MaxValue);
        writer.Write(64u);
        writer.Write(2u);
        writer.Write(payloadOffset);
        writer.Write(checked((uint)validPayload.Length));
        writer.Write(0u);
        writer.Write(0u);
        writer.Write(0u);
        writer.Write(validPayload);
        return stream.ToArray();
    }

    private static void WritePickleUnicode(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((byte)'X');
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] CompressZlib(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(
                   output,
                   System.IO.Compression.CompressionLevel.SmallestSize,
                   leaveOpen: true))
        {
            zlib.Write(bytes);
        }

        return output.ToArray();
    }

    private sealed class BlockingStreamingProvider : IStreamingTranslationProvider
    {
        public string DisplayName => "流式测试供应商";

        public TaskCompletionSource FirstItemEmitted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource TurnCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            Assert.Equal(2, items.Count);
            itemCompleted?.Invoke(new TranslationProviderItem(
                items[0].Id,
                "流式-" + items[0].Text));
            FirstItemEmitted.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            itemCompleted?.Invoke(new TranslationProviderItem(
                items[1].Id,
                "流式-" + items[1].Text));
            TurnCompleted.TrySetResult();
            return new Dictionary<string, string>();
        }
    }

    private sealed class CapacityRecordingProvider(
        int maximumBatchItems,
        long maximumBatchUtf8Bytes) : ITranslationProvider, ITranslationProviderCapacity
    {
        public string DisplayName => "容量测试供应商";

        public int MaximumBatchItems { get; } = maximumBatchItems;

        public long MaximumBatchUtf8Bytes { get; } = maximumBatchUtf8Bytes;

        public System.Collections.Concurrent.ConcurrentQueue<int> BatchSizes { get; } = new();

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken)
        {
            BatchSizes.Enqueue(items.Count);
            IReadOnlyDictionary<string, string> result = items.ToDictionary(
                item => item.Id,
                item => "译文-" + item.Text,
                StringComparer.Ordinal);
            return Task.FromResult(result);
        }
    }

    private sealed class AlwaysTransientProvider : ITranslationProvider, IAsyncDisposable
    {
        public string DisplayName => "瞬态测试供应商";

        public int CallCount { get; private set; }

        public bool Disposed { get; private set; }

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken)
        {
            CallCount++;
            throw new TranslationProviderException(
                "temporary",
                isTransient: true,
                errorCode: "TEST_TRANSIENT",
                retryAfter: TimeSpan.FromMilliseconds(1));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingProvider : ITranslationProvider
    {
        private readonly object _gate = new();
        private readonly Func<
            int,
            IReadOnlyList<TranslationRequestItem>,
            IReadOnlyDictionary<string, string>> _translate;
        private readonly List<IReadOnlyList<TranslationRequestItem>> _requests = [];
        private readonly List<DateTimeOffset> _callTimes = [];

        public RecordingProvider(Func<
            IReadOnlyList<TranslationRequestItem>,
            IReadOnlyDictionary<string, string>> translate)
            : this((_, items) => translate(items))
        {
        }

        public RecordingProvider(Func<
            int,
            IReadOnlyList<TranslationRequestItem>,
            IReadOnlyDictionary<string, string>> translate)
        {
            _translate = translate;
        }

        public string DisplayName => "记录测试供应商";

        public int CallCount
        {
            get
            {
                lock (_gate)
                {
                    return _requests.Count;
                }
            }
        }

        public IReadOnlyList<IReadOnlyList<TranslationRequestItem>> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToArray();
                }
            }
        }

        public IReadOnlyList<DateTimeOffset> CallTimes
        {
            get
            {
                lock (_gate)
                {
                    return _callTimes.ToArray();
                }
            }
        }

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = items.ToArray();
            int call;
            lock (_gate)
            {
                _requests.Add(request);
                _callTimes.Add(DateTimeOffset.UtcNow);
                call = _requests.Count;
            }

            return Task.FromResult(_translate(call, request));
        }
    }

    private sealed class BlockingRecordingProvider(
        Func<TranslationRequestItem, string> translate) : ITranslationProvider
    {
        private int _callCount;

        public string DisplayName => "阻塞测试供应商";

        public int CallCount => Volatile.Read(ref _callCount);

        public TaskCompletionSource RequestStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public async Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            RequestStarted.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return items.ToDictionary(
                item => item.Id,
                translate,
                StringComparer.Ordinal);
        }
    }

    private static void WritePeExecutable(string path, ushort machine)
    {
        var bytes = new byte[256];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(128).CopyTo(bytes, 0x3C);
        bytes[128] = (byte)'P';
        bytes[129] = (byte)'E';
        BitConverter.GetBytes(machine).CopyTo(bytes, 132);
        File.WriteAllBytes(path, bytes);
    }

    private static void CreateUnityPayload(string payload)
    {
        Directory.CreateDirectory(Path.Combine(payload, "BepInEx", "core"));
        Directory.CreateDirectory(Path.Combine(payload, "BepInEx", "plugins"));
        File.WriteAllText(Path.Combine(payload, ".doorstop_version"), "4");
        File.WriteAllText(Path.Combine(payload, "doorstop_config.ini"), "config");
        File.WriteAllText(Path.Combine(payload, "winhttp.dll"), "loader");
        File.WriteAllText(Path.Combine(payload, "BepInEx", "core", "BepInEx.dll"), "core");
        File.WriteAllText(Path.Combine(payload, "BepInEx", "core", "Support.dll"), "support");
        File.WriteAllText(
            Path.Combine(payload, "BepInEx", "plugins", "EnCn.LiveTranslator.UnityPlugin.dll"),
            "plugin");
    }

    private static void CreateRpgMakerLayout(string webRoot, string generation, string version)
    {
        var data = Path.Combine(webRoot, "data");
        var javaScript = Path.Combine(webRoot, "js");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Path.Combine(javaScript, "plugins"));
        File.WriteAllText(Path.Combine(webRoot, "index.html"), "<!doctype html><script src=\"js/main.js\"></script>");
        File.WriteAllText(Path.Combine(webRoot, "package.json"), "{\"main\":\"index.html\"}");
        File.WriteAllText(Path.Combine(data, "System.json"), "{}");
        File.WriteAllText(Path.Combine(javaScript, "plugins.js"), "var $plugins = [];\n");
        if (generation == "mv")
        {
            File.WriteAllText(Path.Combine(javaScript, "rpg_core.js"), $"// rpg_core.js v{version}\n");
            File.WriteAllText(Path.Combine(javaScript, "rpg_objects.js"), "// RPG Maker MV objects\n");
        }
        else
        {
            File.WriteAllText(Path.Combine(javaScript, "rmmz_core.js"), $"// rmmz_core.js v{version}\n");
            File.WriteAllText(Path.Combine(javaScript, "rmmz_objects.js"), "// RPG Maker MZ objects\n");
        }
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        for (var offset = 0; (offset = source.IndexOf(value, offset, StringComparison.Ordinal)) >= 0;)
        {
            count++;
            offset += value.Length;
        }

        return count;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for the bridge debug event.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "en-cn-lt-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
