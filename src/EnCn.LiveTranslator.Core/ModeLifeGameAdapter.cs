using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace EnCn.LiveTranslator.App;

internal static class ModeLifeGameAdapter
{
    internal const int BridgeRevision = 1;
    internal const string StartupLog = "unity-il2cpp-bridge-startup-error.log";
    private const string EngineVersion = "6000.6.11f1";
    private const string GameAssemblyHash = "90D031776707B33B89ABEC718585A5CB5412131703B1EF77C0D9B597A6EDAD69";
    private static readonly string[] RootFiles =
        ["Mode [LIFE].exe", "UnityPlayer.dll", "GameAssembly.dll", "baselib.dll",
            "dstorage.dll", "dstoragecore.dll", "UnityCrashHandler64.exe"];

    internal static GameInfo? TryDetect(string executable, string root)
    {
        if (!Path.GetFileName(executable).Equals(RootFiles[0], StringComparison.OrdinalIgnoreCase)
            || GameDetector.ReadPeMachine(executable) != 0x8664) return null;
        var data = Path.Combine(root, "Mode [LIFE]_Data");
        var metadata = Path.Combine(data, "il2cpp_data", "Metadata", "global-metadata.dat");
        var assembly = Path.Combine(root, "GameAssembly.dll");
        if (!File.Exists(metadata) || !File.Exists(assembly) || !File.Exists(Path.Combine(root, "UnityPlayer.dll"))
            || !File.Exists(Path.Combine(data, "data.unity3d"))
            || FileVersionInfo.GetVersionInfo(executable).ProductVersion?.StartsWith(EngineVersion + " ", StringComparison.Ordinal) != true)
            return null;

        using var stream = File.OpenRead(metadata);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 8 || reader.ReadUInt32() != 0xFAB11BAF || reader.ReadUInt32() != 108)
            return null;
        using var code = File.OpenRead(assembly);
        if (Convert.ToHexString(SHA256.HashData(code)) != GameAssemblyHash) return null;
        return new(GameEngineKind.UnityIl2Cpp, executable, root, data, EngineVersion);
    }

    internal static string DataDirectory(string selectedExecutable)
    {
        var identity = Path.GetFullPath(selectedExecutable).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        return GameLibrary.Current(selectedExecutable) ?? Path.Combine(GameLibrary.Root, "Runtime", "unity-il2cpp", key);
    }

    internal static string RuntimeExecutable(string selectedExecutable) =>
        Path.Combine(DataDirectory(selectedExecutable), "game", RootFiles[0]);

    internal static void ConfigureLaunch(GameInfo game, ProcessStartInfo info, bool install)
    {
        var dataDirectory = DataDirectory(game.ExecutablePath);
        info.FileName = RuntimeExecutable(game.ExecutablePath);
        info.WorkingDirectory = Path.GetDirectoryName(info.FileName)!;
        if (!install) return;

        // Unity uses the title's existing PlayerPrefs and save locations. A second
        // instance can write them even if its executable lives in another folder.
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(game.ExecutablePath)))
        {
            using (process)
            {
                if (process.HasExited) continue;
                throw new InvalidOperationException("《Mode [LIFE]》已在运行。请正常关闭游戏，再点击开始游戏翻译。");
            }
        }

        var bridge = PackagePaths.ResolveResourceFile("unity-il2cpp/EnCn.LiveTranslator.UnityIl2Cpp.dll");
        var loader = PackagePaths.ResolveResourceFile("unity-il2cpp/winhttp.dll");
        var corlib = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var coreclr = Path.Combine(corlib, "coreclr.dll");
        if (!File.Exists(coreclr)) throw new FileNotFoundException("软件包缺少 Unity IL2CPP 文字桥运行库。", coreclr);

        foreach (var name in RootFiles)
            CopyVerified(Path.Combine(game.RootDirectory, name), Path.Combine(info.WorkingDirectory, name));
        CopyGameTree(game.DataDirectory, Path.Combine(info.WorkingDirectory, Path.GetFileName(game.DataDirectory)));
        CopyGameTree(Path.Combine(game.RootDirectory, "D3D12"), Path.Combine(info.WorkingDirectory, "D3D12"));
        CopyVerified(loader, Path.Combine(info.WorkingDirectory, "winhttp.dll"));

        foreach (var arg in new[] { "--doorstop-enabled", "true", "--doorstop-target-assembly", bridge,
            "--doorstop-clr-corlib-dir", corlib, "--doorstop-clr-runtime-coreclr-path", coreclr })
            info.ArgumentList.Add(arg);
        info.Environment["EN_CN_LT_IL2CPP_MODE_LIFE"] = BridgeRevision.ToString(System.Globalization.CultureInfo.InvariantCulture);
        info.Environment["EN_CN_LT_IL2CPP_DIAGNOSTIC"] = Path.Combine(dataDirectory, StartupLog);
        info.Environment["EN_CN_LT_IL2CPP_FONT_FALLBACK"] =
            PackagePaths.ResolveResourceFile("fonts/NotoSansCJKsc-Regular.otf");
    }

    private static void CopyGameTree(string source, string destination)
    {
        if (!Directory.Exists(source)) return;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
            CopyVerified(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
    }

    private static void CopyVerified(string source, string destination)
    {
        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("无法从链接复制 Unity 游戏运行文件：" + source);
        using var input = File.OpenRead(source);
        var expected = SHA256.HashData(input);
        if (File.Exists(destination) && Hash(destination).SequenceEqual(expected)) return;
        input.Position = 0;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Create(temporary)) input.CopyTo(output);
            if (!Hash(temporary).SequenceEqual(expected)) throw new IOException("Unity 游戏运行副本校验失败：" + destination);
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static byte[] Hash(string path)
    {
        using var input = File.OpenRead(path);
        return SHA256.HashData(input);
    }
}
