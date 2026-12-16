using System.Security.Cryptography;
using System.Text.Json;
using static System.IO.Path;

namespace EnCn.LiveTranslator.App;

// Import is append-only. Raw copies preserve author edits, unknown language
// pairs and provenance without ever executing a game or modifying the source.
internal static class LegacyArchive
{
    internal sealed record Record(string ExecutablePath, GameEngineKind Engine,
        Dictionary<string,string> Hashes, string? SaveId);
    internal static Record? Find(string exe)
    {
        var file = Combine(GameLibrary.ArchivePath(exe), "import.json");
        GameLibrary.Guard(file);
        return File.Exists(file) ? JsonSerializer.Deserialize<Record>(File.ReadAllBytes(file)) : null;
    }

    internal static GameInfo? Resolve(string exe, GameEngineKind engine)
    {
        var root = GameLibrary.ArchivePath(exe);
        GameLibrary.Guard(root);
        if (Find(exe)?.Engine != engine) return null;
        if (engine is GameEngineKind.Godot or GameEngineKind.UnityIl2Cpp) return null;
        return new GameInfo(engine, exe, root, Path.Combine(root, "game"), "");
    }

    internal static int Import(GameInfo game, CancellationToken token)
    {
        GameLibrary.CheckGame(game);

        var final = GameLibrary.ArchivePath(game.ExecutablePath);
        GameLibrary.Guard(final);
        if (Directory.Exists(final)) return 0;
        var sources = new List<(string path, string relative)>();
        void Collect(string path, string relative)
        {
            if (!File.Exists(path)) return;
            for (string? current = path; current != null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("旧译库不能通过链接导入。");
            sources.Add((path, relative));
        }
        foreach (var name in new[] { "translations.json", "translations.json.before-native-v1.json" })
            Collect(Path.Combine(GameLibrary.Legacy(game), name), Path.Combine("LiveTranslatorData", name));
        var tl = Path.Combine(game.DataDirectory, "tl");
        if (game.Engine == GameEngineKind.RenPy && Directory.Exists(tl)
            && (File.GetAttributes(tl) & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var language in new DirectoryInfo(tl).EnumerateDirectories("live_translator_*"))
            {
                if ((language.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var relative = Path.Combine("game", "tl", language.Name, "live_translator");
                var manifest = Path.Combine(game.RootDirectory, relative, "manifest.json");
                if (!File.Exists(manifest) || new FileInfo(manifest).Length > 16384) continue;
                Collect(manifest, Path.Combine(relative, "manifest.json"));
                Collect(Path.Combine(game.RootDirectory, relative, "strings.rpy"), Path.Combine(relative, "strings.rpy"));
            }
        }
        if (sources.Count == 0) return 0;
        var temp = final + "-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(temp);
        try
        {
            var hashes = new Dictionary<string, string>();
            foreach (var (file, rel) in sources)
            {
                token.ThrowIfCancellationRequested();
                var dest = Path.Combine(temp, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using var input = File.OpenRead(file);
                using (var output = File.Open(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    input.CopyTo(output);
                input.Position = 0;
                using var copy = File.OpenRead(dest);
                var sum = SHA256.HashData(input);
                if (!sum.SequenceEqual(SHA256.HashData(copy))) throw new IOException("旧译库复制校验失败。");
                hashes.Add(rel, Convert.ToHexString(sum));
            }
            GameLibrary.Atomic(Path.Combine(temp, "import.json"), new Record(game.ExecutablePath, game.Engine, hashes, GameLibrary.SaveId(game)));
            token.ThrowIfCancellationRequested();
            Directory.Move(temp, final);
            return sources.Count;
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }
}
