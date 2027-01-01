using System.Diagnostics;
using System.Text;

namespace TranslatorLab.App;

internal sealed class GameLauncher
{
    public Process Launch(GameInfo game, int port, AppSettings settings, string cachePath, string? nativeLanguage = null,
        string? sourceRenPyLanguage = null, Dlss5LaunchConfiguration? dlss5 = null, GameInfo? original = null, RenPyAutoLanguageInfo? selection = null,
        GodotLaunchText? godotText = null)
    {
        GameLaunchPreflight.Validate(game);
        var startInfo = CreateStartInfo(game, port, settings, cachePath, nativeLanguage, sourceRenPyLanguage, dlss5, selection:selection);
        if (game.Engine == GameEngineKind.Godot && startInfo.Environment.ContainsKey("EN_CN_LT_GODOT_PROFILE"))
        {
            // Always replace the snapshot, even on failed scans or a change of language.
            GameLibrary.Atomic(Path.Combine(startInfo.WorkingDirectory, "live_translator_text.json"),
                godotText ?? new GodotLaunchText(settings.TargetLanguage));
        }
        RenPyDialogueCapture.Configure(startInfo,original ?? game);
        try
        {
            return Process.Start(startInfo) ?? throw new InvalidOperationException("游戏进程没有启动。");
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException(GameLaunchPreflight.DescribeStartError(error.NativeErrorCode), error);
        }
    }

    internal ProcessStartInfo CreateStartInfo(GameInfo game, int port, AppSettings settings, string cachePath,
        string? nativeLanguage = null, string? sourceRenPyLanguage = null, Dlss5LaunchConfiguration? dlss5 = null,
        bool install = true, string? diagnosticBridgeDirectory = null, RenPyAutoLanguageInfo? selection = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = game.ExecutablePath,
            WorkingDirectory = game.RootDirectory,
            UseShellExecute = false,
        };

        startInfo.Environment.Remove(RenPyDialogueCapture.Variable);
        switch (game.Engine)
        {
            case GameEngineKind.RenPy:
                var bridgeDirectory = dlss5?.BridgeDirectory ?? (install ? PrepareRenPyBridgeDirectory(
                    GameLibrary.Inside(GameLibrary.Root, cachePath)
                        ? Path.Combine(Path.GetDirectoryName(cachePath)!, "bridge") : null)
                    : diagnosticBridgeDirectory ?? throw new ArgumentException("诊断模式需要隔离文字桥目录。"));
                if (dlss5 is not null)
                {
                    // 7.3's experimental gl2 predates the modern texture interface.
                    // It uses the legacy GL offscreen adapter; 7.4+/8 use model GL2.
                    // This applies only to this child process, not user preferences.
                    startInfo.Environment["RENPY_RENDERER"] = GameDetector.GetRenPyEnhancementRenderer(game);
                    startInfo.Environment["EN_CN_LT_DLSS5_PORT"] = dlss5.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    startInfo.Environment["EN_CN_LT_DLSS5_TOKEN"] = dlss5.Token;
                    startInfo.Environment["EN_CN_LT_DLSS5_PLAN"] = dlss5.PlanPath;
                    startInfo.Environment["EN_CN_LT_DLSS5_TRANSPORT"] = settings.UseDlss5HardwareAcceleration ? "gpu" : "cpu";
                }
                else
                {
                    // Do not inherit an old session's rendering endpoint.
                    startInfo.Environment.Remove("EN_CN_LT_DLSS5_PORT");
                    startInfo.Environment.Remove("EN_CN_LT_DLSS5_TOKEN");
                    startInfo.Environment.Remove("EN_CN_LT_DLSS5_PLAN");
                    startInfo.Environment.Remove("EN_CN_LT_DLSS5_TRANSPORT");
                }
                var existingSearchPath = Environment.GetEnvironmentVariable("RENPY_SEARCHPATH");
                startInfo.Environment.Remove(RenPyLegacyBridgeInstaller.EnvironmentKey);
                if (game.RenPyBridgeMode == RenPyBridgeLoadMode.LegacyExtension)
                {
                    RenPyLegacyBridgeInstaller.Prepare(game.DataDirectory, install);
                    startInfo.Environment[RenPyLegacyBridgeInstaller.EnvironmentKey] = Path.GetFullPath(bridgeDirectory);
                }
                startInfo.Environment["RENPY_SEARCHPATH"] = string.IsNullOrWhiteSpace(existingSearchPath)
                    ? bridgeDirectory
                    : bridgeDirectory + "::" + existingSearchPath;
                // Python 2 on Windows exposes the inherited environment as ANSI bytes.
                // An ASCII envelope keeps the cache path intact across the native launcher.
                startInfo.Environment["EN_CN_LT_CACHE_PATH_UTF8"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(cachePath));
                startInfo.Environment["EN_CN_LT_UI_LANGUAGE"] = string.IsNullOrWhiteSpace(settings.ResolvedUiLanguage)
                    ? settings.UiLanguage == "system" ? System.Globalization.CultureInfo.CurrentUICulture.Name : settings.UiLanguage
                    : settings.ResolvedUiLanguage;
                if (!string.IsNullOrWhiteSpace(nativeLanguage))
                {
                    startInfo.Environment["RENPY_LANGUAGE"] = nativeLanguage;
                    startInfo.Environment["EN_CN_LT_NATIVE_LANGUAGE"] = nativeLanguage;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(sourceRenPyLanguage))
                        startInfo.Environment["RENPY_LANGUAGE"] = sourceRenPyLanguage;
                    else startInfo.Environment.Remove("RENPY_LANGUAGE");
                    startInfo.Environment.Remove("EN_CN_LT_NATIVE_LANGUAGE");
                }
                break;
            case GameEngineKind.Godot:
                GodotGameAdapter.ConfigureLaunch(game, startInfo, install);
                if (install)
                    startInfo.Environment["EN_CN_LT_GODOT_FONT_FALLBACK"] =
                        PackagePaths.ResolveResourceFile(Path.Combine("fonts", "NotoSansCJKsc-Regular.otf"));
                break;
            case GameEngineKind.UnityIl2Cpp:
                ModeLifeGameAdapter.ConfigureLaunch(game, startInfo, install);
                break;
            case GameEngineKind.UnityMono:
                if (install) new UnityLoaderInstaller().Install(game.RootDirectory);
                break;
            case GameEngineKind.RpgMakerMv:
            case GameEngineKind.RpgMakerMz:
                var webRoot = Path.GetDirectoryName(game.DataDirectory)
                    ?? throw new InvalidOperationException("无法确定 RPG Maker 网页根目录。");
                webRoot = Path.GetFullPath(webRoot);
                if (!Directory.Exists(Path.Combine(webRoot, "data"))
                    || !Directory.Exists(Path.Combine(webRoot, "js")))
                    throw new InvalidOperationException("RPG Maker 网页目录缺少 data 或 js 文件夹。");
                if (install) new RpgMakerBridgeInstaller().Install(webRoot);
                startInfo.Environment["EN_CN_LT_RPGM_WEB_ROOT"] = webRoot;
                startInfo.Environment["EN_CN_LT_RPGM_DIAGNOSTIC_PATH"] = Path.Combine(
                    Path.GetDirectoryName(Path.GetFullPath(cachePath))!, "rpgmaker-bridge-startup-error.log");
                break;
            default:
                throw new InvalidOperationException("无法为未知游戏引擎安装文字桥。");
        }

        WindowsFontResolver.Apply(startInfo, settings.TargetLanguage);
        if (game.Engine == GameEngineKind.RenPy && string.IsNullOrEmpty(startInfo.Environment["EN_CN_LT_FONT"]))
            startInfo.Environment["EN_CN_LT_FONT"] = "fonts/live_translator/NotoSansCJKsc-Regular.otf";
        startInfo.Environment["EN_CN_LT_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        startInfo.Environment["EN_CN_LT_SOURCE_LANGUAGE"] = settings.SourceLanguage;
        startInfo.Environment["EN_CN_LT_TARGET_LANGUAGE"] = settings.TargetLanguage;
        startInfo.Environment["EN_CN_LT_AUTO_SOURCE"] = settings.SourceLanguage=="auto" ? selection?.Source ?? "" : "";
        startInfo.Environment["EN_CN_LT_BUNDLED_TARGET"] = selection?.TargetName ?? "";
        startInfo.Environment["EN_CN_LT_SOURCE_RENPY_LANGUAGE"] = sourceRenPyLanguage ?? string.Empty;
        startInfo.Environment["EN_CN_LT_CACHE_PATH"] = cachePath;
        startInfo.Environment["EN_CN_LT_DISCOVERY_MODE"] = "directory";
        startInfo.Environment["EN_CN_LT_TRANSLATION_MODE"] = LocalTranslationScheduling.IsLocal(settings) ? "offline" : "online";

        return startInfo;
    }

    internal static string PrepareRenPyBridgeDirectory(string? outputDirectory = null)
    {
        var sourcePath = PackagePaths.ResolveResourceFile(Path.Combine("bridge", "bridge.rpy"));

        var bridgeDirectory = outputDirectory ?? Path.Combine(
            TestUserDataProfile.LocalRoot,
            "bridge");
        Directory.CreateDirectory(bridgeDirectory);

        var targetPath = Path.Combine(bridgeDirectory, "bridge.rpy");
        // Also used by the DLSS5 session. Keep generated files outside the game.
        var fonts = Path.Combine(bridgeDirectory, "fonts", "live_translator");
        Directory.CreateDirectory(fonts);
        foreach (var name in new[] { "NotoSansCJKsc-Regular.otf", "NotoSans-Regular.ttf", "OFL.txt", "NotoSans-OFL.txt" })
            CopyIfDifferent(PackagePaths.ResolveResourceFile(Path.Combine("fonts", name)), Path.Combine(fonts, name));
        var script = RenPyLanguageSupport.LiveFontScript() + "\n" + File.ReadAllText(sourcePath);
        if (!File.Exists(targetPath) || File.ReadAllText(targetPath) != script)
            File.WriteAllText(targetPath, script, new UTF8Encoding(false));
        var compiledPath = targetPath + "c";
        if (File.Exists(compiledPath))
        {
            File.Delete(compiledPath);
        }

        return bridgeDirectory;
    }

    private static void CopyIfDifferent(string sourcePath, string targetPath)
    {
        var sourceBytes = File.ReadAllBytes(sourcePath);
        if (!File.Exists(targetPath) || !File.ReadAllBytes(targetPath).SequenceEqual(sourceBytes))
        {
            File.WriteAllBytes(targetPath, sourceBytes);
        }
    }

}
