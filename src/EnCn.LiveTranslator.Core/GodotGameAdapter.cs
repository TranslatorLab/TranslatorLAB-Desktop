using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace EnCn.LiveTranslator.App;

/// <summary>Loads an autoload on a private copy of a self-contained Godot export.</summary>
internal static class GodotGameAdapter
{
    internal const int BridgeRevision = 3;
    private const uint PackMagic = 0x43504447; // GDPC

    internal static bool HasCustomParagraph(string executable)
    {
        var version=FileVersionInfo.GetVersionInfo(executable);
        return version.ProductName=="Asmodeus' Desire" && version.ProductVersion=="0.1.0.1";
    }

    internal static string? PackPath(string executable)
    {
        using var stream=File.OpenRead(executable);
        if(stream.Length<124)return null;
        stream.Position=stream.Length-4;
        using var reader=new BinaryReader(stream);
        if(reader.ReadUInt32()==PackMagic)return executable;
        var sibling=Path.ChangeExtension(executable,".pck");
        if(File.Exists(sibling))return sibling;
        return File.Exists(executable+".pck") ? executable+".pck" : null;
    }

    internal static GameInfo? TryDetect(string executable, string root)
    {
        if(GameDetector.ReadPeMachine(executable)!=0x8664)return null;
        try
        {
            var pack=PackPath(executable);
            if(pack==null || Path.Exists(Path.Combine(root,"override.cfg")) ||
               File.GetAttributes(executable).HasFlag(FileAttributes.ReparsePoint) ||
               File.GetAttributes(pack).HasFlag(FileAttributes.ReparsePoint))return null;

            // A matching filename alone cannot establish that this is a Godot player.
            using var stream=File.OpenRead(executable);
            using var pe=new System.Reflection.PortableExecutable.PEReader(stream);
            if(!pe.PEHeaders.SectionHeaders.Any(s=>s.Name=="pck") &&
                FileVersionInfo.GetVersionInfo(executable).ProductName!="Godot Engine")return null;
            var version=GodotLocalizationPack.LiveVersion(pack);
            return version==null ? null : new GameInfo(GameEngineKind.Godot,executable,root,root,version);
        }
        catch(Exception e) when(e is IOException or InvalidDataException or OverflowException or
            UnauthorizedAccessException or BadImageFormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    internal static string DataDirectory(string selectedExecutable)
    {
        var identity = Path.GetFullPath(selectedExecutable).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        return GameLibrary.Current(selectedExecutable) ?? Path.Combine(GameLibrary.Root, "Runtime", "godot", key);
    }

    internal static string RuntimeExecutable(string selectedExecutable) =>
        Path.Combine(DataDirectory(selectedExecutable), "game", Path.GetFileName(selectedExecutable));

    internal static void ConfigureLaunch(GameInfo game, ProcessStartInfo info, bool install)
    {
        var runtimeExecutable = RuntimeExecutable(game.ExecutablePath);
        var directory = Path.GetDirectoryName(runtimeExecutable)!;
        info.FileName = runtimeExecutable;
        info.WorkingDirectory = directory;
        if (!install) return;

        // The original game and the bridge-enabled copy share the game's normal save root.
        // Do not launch a second process against those saves if a session was not resumed.
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(game.ExecutablePath)))
        {
            using (process)
            {
                string? running;
                try { running = process.MainModule?.FileName; }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                { continue; }

                if (string.Equals(running, game.ExecutablePath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(running, runtimeExecutable, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("游戏已经在运行。请正常关闭该游戏，再点击开始游戏翻译。");
            }
        }

        GameLibrary.CheckGame(game);
        GameLibrary.Guard(directory);
        if(TryDetect(game.ExecutablePath,game.RootDirectory)?.Version!=game.Version ||
           PackPath(game.ExecutablePath) is not {} pack)
            throw new InvalidDataException("Godot 游戏资源或配置已更改，请重新选择。");
        Directory.CreateDirectory(directory);
        if(pack!=game.ExecutablePath)CopyVerified(pack,Path.Combine(directory,Path.GetFileName(pack)));
        CopyVerified(game.ExecutablePath,runtimeExecutable);
        info.Environment.Remove("EN_CN_LT_GODOT_PROFILE");
        if(HasCustomParagraph(game.ExecutablePath))info.Environment["EN_CN_LT_GODOT_PROFILE"]="event-paragraph-v1";

        using var resource = typeof(GodotGameAdapter).Assembly.GetManifestResourceStream("Godot.LiveBridge.gd")
            ?? throw new InvalidOperationException("软件包缺少 Godot 文字桥。");
        using var reader = new StreamReader(resource);
        var script = Path.Combine(directory, "live_translator_bridge.gd");
        WriteBridge(script, reader.ReadToEnd());
        var path = script.Replace('\\', '/').Replace("\"", "\\\"");
        WriteBridge(Path.Combine(directory, "override.cfg"), $"[autoload]\nEnCnLiveTranslator=\"{path}\"\n");
    }

    internal static void InstallReviewedText(TranslationCache cache, AppSettings settings)
    {
        var sourceLanguage = settings.SourceLanguage;
        if (sourceLanguage is not ("en" or "auto") || settings.TargetLanguage != "zh-CN") return;

        const string context = "godot:res://scenes/run/event.tscn";
        const string title = "Wagon Tracks";
        if (cache.TryGetEntry(sourceLanguage, settings.TargetLanguage, "ui", context, title, out var existing)
            && (existing.Quality != TranslationResultQuality.MachineDraft
                || !string.Equals(existing.Text.Trim(), title, StringComparison.OrdinalIgnoreCase))) return;

        cache.Publish(sourceLanguage, settings.TargetLanguage, "ui", context, title, "马车辙印",
            TranslationResultQuality.Curated, replaceEqualQuality: false);
    }

    private static void CopyVerified(string sourcePath,string destination)
    {
        GameLibrary.Guard(destination);
        using var source=File.OpenRead(sourcePath);
        var expected=SHA256.HashData(source);
        if(File.Exists(destination) && HashFile(destination).SequenceEqual(expected))return;
        source.Position=0;
        var temporary=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))source.CopyTo(output);
            if(!HashFile(temporary).SequenceEqual(expected))throw new IOException("Godot 运行副本校验失败。");
            File.Move(temporary,destination,true);
        }
        finally{File.Delete(temporary);}
    }

    private static void WriteBridge(string path,string text)
    {
        GameLibrary.Guard(path);
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var output=new StreamWriter(new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)))
                output.Write(text);
            File.Move(temporary,path,true);
        }
        finally{File.Delete(temporary);}
    }

    private static byte[] HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }
}
