using System.Security.Cryptography;
using System.Text;

namespace EnCn.LiveTranslator.App;

internal static class GameReplica
{
    internal static GameInfo Map(GameInfo game, string data)
    {
        // These adapters already prepare their own game-specific isolated executable.
        if (game.Engine is GameEngineKind.Godot or GameEngineKind.UnityIl2Cpp) return game;
        var root = Path.Combine(data, "runtime");
        return game with
        {
            RootDirectory = root, ExecutablePath = Path.Combine(root, Path.GetFileName(game.ExecutablePath)),
            DataDirectory = Path.Combine(root, Path.GetRelativePath(game.RootDirectory, game.DataDirectory))
        };
    }

    static bool Skip(string name, GameEngineKind engine)
    {
        if (name is "livetranslatordata" or "game/livetranslatordata" or "log.txt" or "traceback.txt" or "errors.txt") return true;
        if (engine != GameEngineKind.RenPy) return false;
        if (name is "game/cache" or "game/fonts/live_translator" or "game/zz_en_cn_live_translator_bridge.rpe") return true;
        if (name.StartsWith("game/tl/live_translator_", StringComparison.Ordinal)) return true;
        var managed = name.StartsWith("game/zz_live_translator_", StringComparison.Ordinal)
            || name.StartsWith("game/tl/", StringComparison.Ordinal) && name.Contains("/zz_live_translator_", StringComparison.Ordinal);
        return managed && (name.EndsWith(".rpy", StringComparison.Ordinal) || name.EndsWith(".rpyc", StringComparison.Ordinal));
    }

    static bool IsSave(string rel) => rel is "game/saves" or "save" or "www/save" or "saves";
    static IEnumerable<(FileInfo File, string Rel)> Files(GameInfo game, bool includeSaves, CancellationToken token)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(game.RootDirectory));
        while (stack.TryPop(out var dir))
        {
            foreach (var entry in dir.EnumerateFileSystemInfos().OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(game.RootDirectory, entry.FullName);
                var key = rel.Replace('\\', '/').ToLowerInvariant();
                if (Skip(key, game.Engine) || !includeSaves && IsSave(key)) continue;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("运行副本不跟随游戏中的链接：" + rel);
                if (entry is DirectoryInfo child) stack.Push(child);
                else yield return ((FileInfo)entry, rel);
            }
        }
    }

    // Fingerprint the installation independently from its title. Hash scripts and
    // database files even if the distributor preserved their size and timestamps.
    internal static string Fingerprint(GameInfo game, CancellationToken token)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string text) => digest.AppendData(Encoding.UTF8.GetBytes(text + "\0"));
        Add(game.Engine.ToString());
        foreach (var (file, rel) in Files(game, false, token))
        {
            Add(rel);
            digest.AppendData(BitConverter.GetBytes(file.Length));
            if ((game.Engine==GameEngineKind.Godot && file.Extension.Equals(".pck",StringComparison.OrdinalIgnoreCase)) || file.Extension.ToLowerInvariant() is ".rpy" or ".rpyc" or ".json" or ".js" or ".py" or ".exe" or ".dll")
            {
                using var stream = file.OpenRead();
                digest.AppendData(SHA256.HashData(stream));
            }
            else digest.AppendData(BitConverter.GetBytes(file.LastWriteTimeUtc.Ticks));
        }
        return Convert.ToHexString(digest.GetHashAndReset())[..20].ToLowerInvariant();
    }

    internal static void Prepare(GameLibrary library, CancellationToken token, IProgress<string>? progress)
    {
        var original = library.Source;
        var launch = library.Launch;
        if (launch == original) return;
        var destination = launch.RootDirectory;
        GameLibrary.Guard(destination);
        if (Directory.Exists(destination))
        {
            if (!File.Exists(launch.ExecutablePath)) throw new IOException("运行副本不完整，请检查资料库：" + destination);
            ValidateTree(destination);
            return;
        }
        progress?.Report("正在建立独立运行副本，首次复制可能需要一些时间。原游戏保持不变。");
        if (!Path.GetFileName(library.Data).EndsWith("-" + Fingerprint(original, token), StringComparison.Ordinal))
            throw new IOException("游戏已更新，请重新打开翻译会话。");
        var temp = Path.Combine(library.Data, "copy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var list = Files(original, true, token).ToArray();
            var required = list.Sum(x => x.File.Length);
            var volume = new DriveInfo(Path.GetPathRoot(temp)!);
            if (volume.AvailableFreeSpace < required)
                throw new IOException($"独立运行副本需要约 {required / 1048576 + 1} MB 空间。未修改原游戏。");
            byte[] buffer = new byte[1024 * 1024];
            foreach (var (file, rel) in list)
            {
                token.ThrowIfCancellationRequested();
                var target = Path.Combine(temp, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = file.OpenRead();
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                int count;
                while ((count = input.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, count);
                }
                if (input.Length != output.Length) throw new IOException("游戏文件复制不完整：" + rel);
            }
            if (!File.Exists(Path.Combine(temp, Path.GetFileName(launch.ExecutablePath))))
                throw new IOException("副本中没有游戏程序。");
            if (!Path.GetFileName(library.Data).EndsWith("-" + Fingerprint(original, token), StringComparison.Ordinal))
                throw new IOException("游戏文件已变更，请重新启动翻译。");
            // Never overwrite an existing save. For a linked build with no local
            // saves, seed only known data files from its predecessor, not scripts.
            if (library.Prior is { } prior)
            {
                foreach (var relative in original.Engine switch
                {
                    GameEngineKind.RenPy => new[] { "game/saves" },
                    GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz => new[] { "save", "www/save" },
                    _ => Array.Empty<string>()
                })
                {
                    var from = Path.Combine(prior, "runtime", relative);
                    var to = Path.Combine(temp, relative);
                    GameLibrary.Guard(from);
                    if (!Directory.Exists(from) || Directory.Exists(to)) continue;
                    foreach (var file in new DirectoryInfo(from).EnumerateFiles())
                    {
                        token.ThrowIfCancellationRequested();
                        if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (original.Engine == GameEngineKind.RenPy
                            ? file.Name != "persistent" && file.Extension != ".save"
                            : file.Extension is not (".rpgsave" or ".rmmzsave")) continue;
                        Directory.CreateDirectory(to);
                        file.CopyTo(Path.Combine(to, file.Name), false);
                    }
                }
            }
            Directory.Move(temp, destination);
        }
        finally
        {
            // Only this invocation's unlaunched, private staging tree is disposable.
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    static void ValidateTree(string root)
    {
        foreach (var item in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("运行副本中存在链接，已停止加载：" + item.Name);
            if (item is DirectoryInfo dir) ValidateTree(dir.FullName);
        }
    }
}
