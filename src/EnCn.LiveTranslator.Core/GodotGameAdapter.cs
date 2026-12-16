using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace EnCn.LiveTranslator.App;

/// <summary>Loads an autoload on a private copy of the tested embedded Godot export.</summary>
internal static class GodotGameAdapter
{
    internal const int BridgeRevision = 2;
    private const uint PackMagic = 0x43504447; // GDPC

    internal static GameInfo? TryDetect(string executable, string root)
    {
        if (GameDetector.ReadPeMachine(executable) != 0x8664) return null;
        var version = FileVersionInfo.GetVersionInfo(executable);
        if (version.ProductName != "Asmodeus' Desire" || version.ProductVersion != "0.1.0.1")
            return null;

        using var stream = File.OpenRead(executable);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 124) return null;
        stream.Position = stream.Length - 12;
        var packSize = reader.ReadInt64();
        if (reader.ReadUInt32() != PackMagic || packSize < 112 || packSize > stream.Length - 12)
            return null;

        stream.Position = stream.Length - 12 - packSize;
        if (reader.ReadUInt32() != PackMagic || reader.ReadUInt32() != 3
            || reader.ReadUInt32() != 4 || reader.ReadUInt32() != 6 || reader.ReadUInt32() != 2)
            return null;

        return new GameInfo(GameEngineKind.Godot, executable, root, root, "4.6.2");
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

        Directory.CreateDirectory(directory);
        using (var source = File.OpenRead(game.ExecutablePath))
        {
            var expected = SHA256.HashData(source);
            if (!File.Exists(runtimeExecutable) || !HashFile(runtimeExecutable).SequenceEqual(expected))
            {
                source.Position = 0;
                var temporary = runtimeExecutable + ".tmp";
                try
                {
                    using (var copy = File.Create(temporary)) source.CopyTo(copy);
                    if (!HashFile(temporary).SequenceEqual(expected))
                        throw new IOException("Godot 游戏运行副本校验失败。");
                    File.Move(temporary, runtimeExecutable, overwrite: true);
                }
                finally { File.Delete(temporary); }
            }
        }

        using var resource = typeof(GodotGameAdapter).Assembly.GetManifestResourceStream("Godot.LiveBridge.gd")
            ?? throw new InvalidOperationException("软件包缺少 Godot 文字桥。");
        using var reader = new StreamReader(resource);
        var script = Path.Combine(directory, "live_translator_bridge.gd");
        File.WriteAllText(script, reader.ReadToEnd());
        var path = script.Replace('\\', '/').Replace("\"", "\\\"");
        File.WriteAllText(Path.Combine(directory, "override.cfg"), $"[autoload]\nEnCnLiveTranslator=\"{path}\"\n");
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

    private static byte[] HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }
}
