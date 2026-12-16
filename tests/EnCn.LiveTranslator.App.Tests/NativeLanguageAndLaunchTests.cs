using System.ComponentModel;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class NativeLanguageAndLaunchTests
{
    [Fact]
    public void SelectingTheNwCompilerIsRejectedBeforeLaunch()
    {
        WithDirectory(root =>
        {
            var exe = Path.Combine(root, "nwjc.exe");
            File.WriteAllText(exe, "fixture");
            var game = new GameInfo(GameEngineKind.RpgMakerMv, exe, root, root, "1.6");
            Assert.Contains("辅助工具", Assert.Throws<InvalidOperationException>(() => GameLaunchPreflight.Validate(game)).Message);
        });
    }

    [Fact]
    public async Task MissingNativeEntryReportsConfigurationInsteadOfPretendingToTranslate()
    {
        var provider = new NativeLanguageOnlyProvider("尚未配置密钥");
        var error = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            provider.TranslateAsync([], new AppSettings { PrimaryTranslationEngine = "test" }, null, CancellationToken.None));
        Assert.Contains("缺少译文", error.Message);
    }

    [Theory]
    [InlineData("游戏已经提供的中文译文。", true)]
    [InlineData("你好，[player]。", true)]
    [InlineData("李 Please translate the remaining English sentence.", false)]
    [InlineData("明日、学校へ行きます。", false)]
    [InlineData("Translate this line.", false)]
    public void ChineseIsCheckedPerEntryInsteadOfDisablingTheWholeGame(string text, bool expected) =>
        Assert.Equal(expected, NativeTextPolicy.IsAlreadyChinese(text, "zh-CN"));

    [Fact]
    public void SourceLayerWithStylesUsesItsNativeRuntimeInsteadOfBlockingLaunch()
    {
        WithDirectory(root =>
        {
            var language = Path.Combine(root, "tl", "english");
            Directory.CreateDirectory(language);
            File.WriteAllText(Path.Combine(language, "style.rpy"), "translate english python:\n    gui.text_font = 'font.ttf'\n");
            var plan = RenPyLaunchLanguagePlan.Inspect(root, "en");
            Assert.True(plan.RuntimeOnly);
            Assert.Equal("english", plan.RuntimeSourceLanguage);
            var store = new RenPyNativeTranslationStore(root, "en", "zh-CN", sourceLayerResolved: true);
            Assert.Null(store.ResolveSourceLayer());
        });
    }

    [Fact]
    public void ManagedChineseFilesDoNotMasqueradeAsBundledChinese()
    {
        WithDirectory(root =>
        {
            var managed = Path.Combine(root, "tl", "live_translator_schinese", "live_translator");
            Directory.CreateDirectory(managed);
            File.WriteAllText(Path.Combine(managed, "strings.rpy"), "# EN-CN Live Translator native strings v1\ntranslate live_translator_schinese strings:\n    old \"Start\"\n    new \"开始\"\n");
            var native = Path.Combine(root, "tl", "schinese");
            Directory.CreateDirectory(native);
            File.WriteAllText(Path.Combine(native, "story.rpy"), "translate schinese start_a:\n    \"游戏原生译文。\"\n");
            var evidence = RenPyLanguageInventory.Read(root);
            Assert.True(evidence.Single(item => item.Name == "live_translator_schinese").Managed);
            Assert.Equal(1, evidence.Single(item => item.Name == "schinese").ChineseSourceFiles);
        });
    }

    [Fact]
    public void ThirtyTwoBitLauncherCanShareTheNormalPythonBootstrap()
    {
        WithDirectory(root =>
        {
            Directory.CreateDirectory(Path.Combine(root, "game"));
            Directory.CreateDirectory(Path.Combine(root, "renpy"));
            File.WriteAllText(Path.Combine(root, "Demo.py"), "# RENPY_SEARCHPATH\n");
            var exe = Path.Combine(root, "Demo-32.exe");
            File.WriteAllText(exe, "fixture");
            Assert.Equal(GameEngineKind.RenPy, GameDetector.Detect(exe).Engine);
        });
    }

    [Fact]
    public void LaunchPreparationIsReadOnlyAndClearsStaleRendererEnvironment()
    {
        WithDirectory(root =>
        {
            var game = new GameInfo(GameEngineKind.RenPy, Path.Combine(root, "Demo.exe"), root, Path.Combine(root, "game"), "8.5");
            var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            var cachePath = Path.Combine(root, "Example🍀", "cache.json");
            var info = new GameLauncher().CreateStartInfo(game, 12345, new AppSettings { PrimaryTranslationEngine = "test" }, cachePath,
                "schinese", install: false, diagnosticBridgeDirectory: Path.Combine(root, "bridge"));
            Assert.False(info.UseShellExecute);
            Assert.Equal(root, info.WorkingDirectory);
            Assert.Equal("schinese", info.Environment["RENPY_LANGUAGE"]);
            Assert.Equal(cachePath, info.Environment["EN_CN_LT_CACHE_PATH"]);
            Assert.Equal(cachePath, System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(info.Environment["EN_CN_LT_CACHE_PATH_UTF8"]!)));
            Assert.False(info.Environment.ContainsKey("EN_CN_LT_DLSS5_PORT"));
            Assert.Equal(before, Directory.GetFiles(root, "*", SearchOption.AllDirectories));
            Assert.False(Directory.Exists(Path.Combine(root, "bridge")));
        });
    }

    [Theory]
    [InlineData("7.4.4", true)]
    [InlineData("7.4.4", false)]
    [InlineData("8.5.2", true)]
    [InlineData("8.5.2", false)]
    public void DlssLaunchSelectsGl2ForBothTransfersWithoutLeakingIntoOtherLaunches(string version, bool gpu)
    {
        WithDirectory(root =>
        {
            var originalRenderer = Environment.GetEnvironmentVariable("RENPY_RENDERER");
            var game = new GameInfo(GameEngineKind.RenPy, Path.Combine(root, "Demo.exe"), root, Path.Combine(root, "game"), version);
            var bridge = Path.Combine(root, "bridge");
            var cache = Path.Combine(root, "cache.json");
            var settings = new AppSettings { PrimaryTranslationEngine = "test",  EnableDlss5 = true, UseDlss5HardwareAcceleration = gpu };
            var launcher = new GameLauncher();
            var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            var enhanced = launcher.CreateStartInfo(game, 12345, settings, cache,
                dlss5: new Dlss5LaunchConfiguration(12346, "fixture-token", bridge, Path.Combine(root, "plan.json")), install: false);
            Assert.Equal("gl2", enhanced.Environment["RENPY_RENDERER"]);
            Assert.Equal(gpu ? "gpu" : "cpu", enhanced.Environment["EN_CN_LT_DLSS5_TRANSPORT"]);
            Assert.Equal(originalRenderer, Environment.GetEnvironmentVariable("RENPY_RENDERER"));

            // No session (including failed capability checks) must preserve the
            // original renderer even if the saved DLSS preference remains enabled.
            var plain = launcher.CreateStartInfo(game, 12345, settings, cache,
                install: false, diagnosticBridgeDirectory: bridge);
            Assert.Equal(originalRenderer, plain.Environment.TryGetValue("RENPY_RENDERER", out var value) ? value : null);
            Assert.False(plain.Environment.ContainsKey("EN_CN_LT_DLSS5_PORT"));
            Assert.Equal(before, Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        });
    }

    [Theory]
    [InlineData(2, "不存在")]
    [InlineData(5, "拒绝访问")]
    [InlineData(193, "损坏")]
    [InlineData(740, "管理员")]
    public void OperatingSystemStartFailuresHaveUsefulChineseReasons(int code, string expected) =>
        Assert.Contains(expected, GameLaunchPreflight.DescribeStartError(code));

    [Theory]
    [InlineData(7, 3, 2, "gl", true)]
    [InlineData(7, 4, 5, "gl2", true)]
    [InlineData(8, 5, 2, "gl2", true)]
    [InlineData(7, 2, 2, "gl2", false)]
    public void RendererAdapterUsesEngineVersionInsteadOfGameVersion(int major, int minor, int patch,
        string renderer, bool supported)
    {
        WithDirectory(root =>
        {
            Directory.CreateDirectory(Path.Combine(root, "renpy"));
            File.WriteAllText(Path.Combine(root, "renpy", "__init__.py"),
                $"version_tuple = ({major}, {minor}, {patch}, 320)");
            var game = new GameInfo(GameEngineKind.RenPy, Path.Combine(root, "VoidCalling.exe"), root,
                Path.Combine(root, "game"), "1.0.45");
            var capability = GameDetector.GetRenPyRenderingCompatibility(game);
            Assert.Equal(supported, capability.CanAttempt);
            Assert.Equal($"{major}.{minor}.{patch}", capability.EngineVersion);
            Assert.Equal(renderer, GameDetector.GetRenPyEnhancementRenderer(game));
            if (!supported) return;
            var originalRenderer = Environment.GetEnvironmentVariable("RENPY_RENDERER");
            var info = new GameLauncher().CreateStartInfo(game, 12345, new AppSettings { PrimaryTranslationEngine = "test" }, "cache.json",
                dlss5: new Dlss5LaunchConfiguration(12346, "fixture-token", Path.Combine(root, "bridge"), "plan.json"),
                install: false);
            Assert.Equal(renderer, info.Environment["RENPY_RENDERER"]);
            Assert.Equal(originalRenderer, Environment.GetEnvironmentVariable("RENPY_RENDERER"));
        });
    }

    [Fact]
    public void RenPyEightAndThirtyTwoBitChildProcessesAreRecognizedWithinTheirOwnGameOnly()
    {
        WithDirectory(root =>
        {
            Directory.CreateDirectory(Path.Combine(root, "game"));
            Directory.CreateDirectory(Path.Combine(root, "renpy"));
            File.WriteAllText(Path.Combine(root, "Demo.py"), "bootstrap");
            var selected = Path.Combine(root, "Demo-32.exe");
            Assert.True(RuntimeSessionStore.IsRuntimeExecutable(selected, Path.Combine(root, "lib", "windows-i686", "Demo.exe")));
            Assert.True(RuntimeSessionStore.IsRuntimeExecutable(selected, Path.Combine(root, "lib", "py3-windows-x86_64", "pythonw.exe")));
            Assert.False(RuntimeSessionStore.IsRuntimeExecutable(selected, Path.Combine(root, "lib", "py3-windows-x86_64", "other.exe")));
            Assert.False(RuntimeSessionStore.IsRuntimeExecutable(selected, Path.Combine(root, "other", "pythonw.exe")));
        });
    }

    [Fact]
    public void StartupReadsOnlyNewRenPyErrorsAndIgnoresHistoricalTracebacks()
    {
        WithDirectory(root =>
        {
            var path = Path.Combine(root, "traceback.txt");
            File.WriteAllText(path, "I'm sorry, but an uncaught exception occurred.");
            Assert.Null(BridgeStartupMonitor.ReadRenPyStartupError(root, DateTime.UtcNow.AddMinutes(1)));
            Assert.Contains("脚本错误", BridgeStartupMonitor.ReadRenPyStartupError(root, DateTime.UtcNow.AddMinutes(-1)));
        });
    }

    private static void WithDirectory(Action<string> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "translator-native-launch-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { action(root); }
        finally { Directory.Delete(root, true); }
    }
}
