using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal enum GameEngineKind
{
    RenPy,
    UnityMono,
    RpgMakerMv,
    RpgMakerMz,
    Godot,
    UnityIl2Cpp,
}

internal enum RenPyBridgeLoadMode
{
    SearchPath,
    LegacyExtension,
}

internal sealed record GameInfo(
    GameEngineKind Engine,
    string ExecutablePath,
    string RootDirectory,
    string DataDirectory,
    string Version,
    RenPyBridgeLoadMode RenPyBridgeMode = RenPyBridgeLoadMode.SearchPath);

/// <summary>A source-level preflight; the injected bridge still verifies the running engine APIs.</summary>
internal sealed record RenPyRenderingCompatibility(bool CanAttempt, string ReasonCode, string EngineVersion);

internal sealed class UnityCrashHandlerException()
    : InvalidOperationException("选中的是 Unity 崩溃报告工具，请选择游戏主程序") { }

internal static partial class GameDetector
{
    internal static RenPyRenderingCompatibility GetRenPyRenderingCompatibility(GameInfo game)
    {
        if (game.Engine != GameEngineKind.RenPy)
            return new(false, "engine_unsupported", "");

        // GameInfo.Version historically also reads a game's script_version.txt. That
        // value must never decide which rendering adapter the engine can execute.
        var engineSource = Path.Combine(game.RootDirectory, "renpy", "__init__.py");
        try
        {
            if (!File.Exists(engineSource)) return new(true, "", "runtime");
            using var reader = File.OpenText(engineSource);
            var buffer = new char[65_536];
            var length = reader.ReadBlock(buffer, 0, buffer.Length);
            var matches = RenPyEngineTupleRegex().Matches(new string(buffer, 0, length));
            var versions = matches.Select(match => new Version(
                int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture),
                int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture)))
                .Distinct().ToArray();
            // Some engine source distributions contain both Python-2 and Python-3
            // branches. The shipped standard library disambiguates the 7/8 family.
            var python2 = Directory.Exists(Path.Combine(game.RootDirectory, "lib", "python2.7"));
            var selected = versions.FirstOrDefault(version => version.Major == (python2 ? 7 : 8));
            selected ??= versions.Length == 1 ? versions[0] : null;
            if (selected is null) return new(true, "", "runtime");
            var supported = selected.Major == 8 || selected.Major == 7 && selected.Minor >= 3;
            return new(supported, supported ? "" : "renpy_version_unsupported", selected.ToString());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            // Missing/read-protected source is not proof of incompatible runtime.
            return new(true, "", "runtime");
        }
    }

    internal static string GetRenPyEnhancementRenderer(GameInfo game)
    {
        // Use the engine tuple, never the game's release number (for example 1.0.45).
        var compatibility = GetRenPyRenderingCompatibility(game);
        return Version.TryParse(compatibility.EngineVersion, out var engine)
            && engine.Major == 7 && engine.Minor == 3 ? "gl" : "gl2";
    }

    public static GameInfo Detect(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new InvalidOperationException("请先选择游戏 EXE。");
        }

        var fullPath = Path.GetFullPath(executablePath.Trim());
        if (!File.Exists(fullPath) || !string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("所选文件不是有效的 EXE。");
        }

        var root = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("无法确定游戏目录。");

        // A Unity helper may sit beside a valid player. Never infer or
        // launch a different executable on behalf of a saved registration.
        var file = Path.GetFileName(fullPath);
        if ((file.Equals("UnityCrashHandler64.exe", StringComparison.OrdinalIgnoreCase)
             || file.Equals("UnityCrashHandler32.exe", StringComparison.OrdinalIgnoreCase)
             || file.Equals("UnityCrashHandler.exe", StringComparison.OrdinalIgnoreCase))
            && File.Exists(Path.Combine(root, "UnityPlayer.dll")))
            throw new UnityCrashHandlerException();

        var renPy = TryDetectRenPy(fullPath, root);
        if (renPy is not null)
        {
            return renPy;
        }

        var modeLife = ModeLifeGameAdapter.TryDetect(fullPath, root);
        if (modeLife is not null) return modeLife;

        if(UnityCaptionSource.Find(fullPath)!=null)
            throw new InvalidOperationException("此 Unity IL2CPP 版本可使用区域字幕。请自行打开游戏，再选择游戏窗口。");

        var unity = TryDetectUnityMono(fullPath, root);
        if (unity is not null)
        {
            return unity;
        }

        var rpgMaker = TryDetectRpgMaker(fullPath, root);
        if (rpgMaker is not null)
        {
            return rpgMaker;
        }

        var godot = GodotGameAdapter.TryDetect(fullPath, root);
        if (godot is not null) return godot;

        throw new InvalidOperationException(
            "没有识别为受支持的 Ren'Py、Unity Mono、RPG Maker MV/MZ 或已适配的 Godot 游戏。目前仅支持已适配的 Unity IL2CPP 游戏版本。");
    }

    private static GameInfo? TryDetectRenPy(string executablePath, string root)
    {
        var gameDirectory = Path.Combine(root, "game");
        var renPyDirectory = Path.Combine(root, "renpy");
        var launcherPath = Path.Combine(root, Path.GetFileNameWithoutExtension(executablePath) + ".py");
        var executableName = Path.GetFileNameWithoutExtension(executablePath);
        if (!File.Exists(launcherPath) && executableName.EndsWith("-32", StringComparison.OrdinalIgnoreCase))
            launcherPath = Path.Combine(root, executableName[..^3] + ".py");
        if (!Directory.Exists(gameDirectory) || !Directory.Exists(renPyDirectory) || !File.Exists(launcherPath))
        {
            return null;
        }

        var bridgeMode = RenPyBridgeLoadMode.SearchPath;
        var mainPath = Path.Combine(renPyDirectory, "main.py");
        if (!ContainsSearchPath(launcherPath) && !ContainsSearchPath(mainPath))
        {
            // Ren'Py 6.99 loads .rpe extensions before indexing archives/scripts.
            // That entry point can add the external bridge without changing the engine.
            if (!SupportsRenPyExtension(mainPath))
                throw new InvalidOperationException("该 Ren'Py 版本既没有外部搜索路径，也没有兼容的扩展加载入口，暂时无法接入文字桥。");
            bridgeMode = RenPyBridgeLoadMode.LegacyExtension;
        }

        return new GameInfo(
            GameEngineKind.RenPy,
            executablePath,
            root,
            gameDirectory,
            ReadRenPyVersion(gameDirectory, renPyDirectory),
            bridgeMode);
    }

    private static bool SupportsRenPyExtension(string path)
    {
        try
        {
            var source = File.ReadAllText(path);
            return source.Contains("def load_rpe(", StringComparison.Ordinal)
                && source.Contains("autorun.py", StringComparison.Ordinal)
                && source.Contains(".rpe", StringComparison.Ordinal)
                && source.Contains("renpy.config.searchpath", StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static GameInfo? TryDetectUnityMono(string executablePath, string root)
    {
        var dataDirectory = Path.Combine(root, Path.GetFileNameWithoutExtension(executablePath) + "_Data");
        var managedDirectory = Path.Combine(dataDirectory, "Managed");
        if (!Directory.Exists(dataDirectory)
            || !File.Exists(Path.Combine(root, "UnityPlayer.dll"))
            || !File.Exists(Path.Combine(managedDirectory, "UnityEngine.CoreModule.dll")))
        {
            return null;
        }

        if (File.Exists(Path.Combine(root, "GameAssembly.dll"))
            || Directory.Exists(Path.Combine(dataDirectory, "il2cpp_data")))
        {
            throw new InvalidOperationException("已识别 Unity IL2CPP；当前实时文字桥只支持 Unity Mono。");
        }

        if (!File.Exists(Path.Combine(managedDirectory, "Assembly-CSharp.dll")))
        {
            throw new InvalidOperationException("已识别 Unity，但缺少 Mono 的 Assembly-CSharp.dll。");
        }

        if (ReadPeMachine(executablePath) != 0x8664)
        {
            throw new InvalidOperationException("已识别 Unity Mono，但当前内置加载器只支持 64 位游戏。");
        }

        var unityPlayerPath = Path.Combine(root, "UnityPlayer.dll");
        var version = FileVersionInfo.GetVersionInfo(unityPlayerPath).FileVersion;
        return new GameInfo(
            GameEngineKind.UnityMono,
            executablePath,
            root,
            dataDirectory,
            string.IsNullOrWhiteSpace(version) ? "未知" : version);
    }

    private static GameInfo? TryDetectRpgMaker(string executablePath, string root)
    {
        foreach (var webRoot in new[] { root, Path.Combine(root, "www") })
        {
            var dataDirectory = Path.Combine(webRoot, "data");
            var javaScriptDirectory = Path.Combine(webRoot, "js");
            if (!Directory.Exists(dataDirectory)
                || !Directory.Exists(javaScriptDirectory)
                || !File.Exists(Path.Combine(webRoot, "index.html"))
                || !HasRpgMakerPackage(webRoot, root))
            {
                continue;
            }

            var mvCore = Path.Combine(javaScriptDirectory, "rpg_core.js");
            var mzCore = Path.Combine(javaScriptDirectory, "rmmz_core.js");
            var plugins = Path.Combine(javaScriptDirectory, "plugins.js");
            var engine = File.Exists(plugins)
                && File.Exists(mvCore)
                && File.Exists(Path.Combine(javaScriptDirectory, "rpg_objects.js"))
                ? GameEngineKind.RpgMakerMv
                : File.Exists(plugins)
                  && File.Exists(mzCore)
                  && File.Exists(Path.Combine(javaScriptDirectory, "rmmz_objects.js"))
                    ? GameEngineKind.RpgMakerMz
                    : (GameEngineKind?)null;
            if (engine is null)
            {
                continue;
            }

            var corePath = engine == GameEngineKind.RpgMakerMv ? mvCore : mzCore;
            return new GameInfo(
                engine.Value,
                executablePath,
                root,
                dataDirectory,
                ReadRpgMakerVersion(corePath));
        }

        return null;
    }

    private static bool HasRpgMakerPackage(string webRoot, string root)
    {
        if (File.Exists(Path.Combine(webRoot, "package.json"))) return true;

        // Some NW.js exports keep package.json beside Game.exe while placing
        // the RPG Maker web assets under www/. Accept that layout only when
        // the package entry point resolves to this www/index.html.
        if (!Path.GetFileName(webRoot).Equals("www", StringComparison.OrdinalIgnoreCase)) return false;
        var packagePath = Path.Combine(root, "package.json");
        if (!File.Exists(packagePath)) return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(packagePath));
            if (!document.RootElement.TryGetProperty("main", out var main)
                || main.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(main.GetString())) return false;

            var mainPath = main.GetString()!;
            if (Path.IsPathRooted(mainPath)) return false;
            var resolvedMain = Path.GetFullPath(Path.Combine(root, mainPath));
            return string.Equals(
                resolvedMain,
                Path.GetFullPath(Path.Combine(webRoot, "index.html")),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                      or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string ReadRpgMakerVersion(string corePath)
    {
        try
        {
            foreach (var line in File.ReadLines(corePath).Take(20))
            {
                var match = RpgMakerVersionRegex().Match(line);
                if (match.Success)
                {
                    return match.Groups[1].Value;
                }
            }
        }
        catch
        {
            // The version is display-only.
        }

        return "未知";
    }

    internal static ushort ReadPeMachine(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt16() != 0x5A4D)
            {
                return 0;
            }

            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset <= 0 || peOffset > stream.Length - 6)
            {
                return 0;
            }

            stream.Position = peOffset;
            if (reader.ReadUInt32() != 0x00004550)
            {
                return 0;
            }

            return reader.ReadUInt16();
        }
        catch
        {
            return 0;
        }
    }

    private static bool ContainsSearchPath(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            return File.ReadAllText(path).Contains("RENPY_SEARCHPATH", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string ReadRenPyVersion(string gameDirectory, string renPyDirectory)
    {
        foreach (var path in new[]
                 {
                     Path.Combine(gameDirectory, "script_version.txt"),
                     Path.Combine(renPyDirectory, "vc_version.py"),
                     Path.Combine(renPyDirectory, "__init__.py"),
                 })
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var match = VersionRegex().Match(File.ReadAllText(path));
                if (match.Success)
                {
                    return $"{match.Groups[1].Value}.{match.Groups[2].Value}.{match.Groups[3].Value}";
                }
            }
            catch
            {
                // The version is display-only.
            }
        }

        return "未知";
    }

    [GeneratedRegex(@"(?<!\d)(\d+)\s*[,\.]\s*(\d+)\s*[,\.]\s*(\d+)(?!\d)")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"(?m)^\s*version_tuple\s*=\s*\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*[,\)]")]
    private static partial Regex RenPyEngineTupleRegex();

    [GeneratedRegex(@"\bv(?:ersion\s*)?(\d+(?:\.\d+){1,3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex RpgMakerVersionRegex();
}
