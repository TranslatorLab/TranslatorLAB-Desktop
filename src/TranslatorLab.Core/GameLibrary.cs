using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// A binding identifies a selected installation. A version owns its own live view,
// writer lease and telemetry. Inheritance is a snapshot, never a shared live file.
internal sealed record LibraryBinding(string Executable, string Id, string Engine, string? Parent,
    string? Current, string? SaveId, string? Previous = null);

internal sealed partial class GameLibrary
{
    // Async-local scope keeps isolated tests and migration tools off the installed library.
    internal static readonly AsyncLocal<string?> IsolatedRoot = new();
    internal static string Root
    {
        get
        {
            if (IsolatedRoot.Value is { } isolated) return Path.GetFullPath(isolated);
            if (TestUserDataProfile.IsEnabled) return Path.Combine(TestUserDataProfile.LocalRoot, "Library");
            var app = new DirectoryInfo(AppContext.BaseDirectory);
            return Path.Combine(app.Name.Equals("app", StringComparison.OrdinalIgnoreCase)
                && app.Parent != null && File.Exists(Path.Combine(app.Parent.FullName, "package-layout.json"))
                ? app.Parent.FullName : app.FullName, "Library");
        }
    }

    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..20].ToLowerInvariant();
    static string Key(string exe) => Hash(Path.GetFullPath(exe).ToUpperInvariant());
    static string Index(string exe) => Path.Combine(Root, "Index", Key(exe) + ".json");
    static string VersionPath(string id, string version) => Path.Combine(Root, "Games", id, "Versions", version);
    internal static bool Inside(string root, string path)
    {
        var rel = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static void Guard(string path)
    {
        if (!Inside(Root, path)) throw new IOException("资料库路径越界。");
        for (string? p = Path.GetFullPath(path); p != null; p = Path.GetDirectoryName(p))
        {
            try
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("资料库路径不能经过链接：" + p);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static void Atomic<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        Guard(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(f, value, options);
                f.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static LibraryBinding? Lookup(string exe)
    {
        var path = Index(exe);
        Guard(path);
        if (!File.Exists(path))
        {
            var archived = LegacyArchive.Find(exe);
            return archived == null ? null : new LibraryBinding(exe, Key(exe), archived.Engine.ToString(), null, null, archived.SaveId);
        }
        var b = JsonSerializer.Deserialize<LibraryBinding>(File.ReadAllBytes(path));
        if (b == null || !string.Equals(Path.GetFullPath(exe), b.Executable, StringComparison.OrdinalIgnoreCase)
            || !Regex.IsMatch(b.Id ?? "", @"\A[a-f0-9]{20}\z")
            || b.Previous != null && !Regex.IsMatch(b.Previous, @"\A[a-f0-9]{20}-[a-f0-9]{20}\z")
            || b.Current != null && !Regex.IsMatch(b.Current, @"\A[a-f0-9]{20}-[a-f0-9]{20}\z"))
            throw new InvalidDataException("游戏资料库索引损坏，原记录已保留。");
        return b;
    }

    internal static void CheckGame(GameInfo game)
    {
        if (Inside(game.RootDirectory, Root) || Inside(Root, game.RootDirectory))
            throw new IOException("原游戏目录不能包含翻译器资料库，也不能选择资料库中的运行副本。");
        Guard(Root);
        if ((File.GetAttributes(game.RootDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("请选择游戏的实际目录。");
    }

    internal static string? SaveId(GameInfo game)
    {
        if (game.Engine != GameEngineKind.RenPy) return null;
        var file = new FileInfo(Path.Combine(game.DataDirectory, "options.rpy"));
        if (!file.Exists || file.Length > 1024 * 1024 || (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        var match = Regex.Match(File.ReadAllText(file.FullName),
            """(?m)^[ \t]*(?:define[ \t]+)?config\.save_directory\s*=\s*['"]([^'"\r\n]{5,200})['"][ \t]*(?:#.*)?\r?$""",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        return match.Success ? Hash(match.Groups[1].Value) : null;
    }

    internal static string? Candidate(GameInfo game, IEnumerable<string> known)
    {
        if (File.Exists(Index(game.ExecutablePath)) || IsFreshInstallation(game.ExecutablePath)) return null;
        var id = SaveId(game);
        var name = Path.GetFileNameWithoutExtension(game.ExecutablePath);
        var paths = new List<string>();
        foreach (var path in known)
        {
            if (path.Equals(game.ExecutablePath, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var prior = Lookup(path);
                if (prior != null && prior.Engine != game.Engine.ToString()) continue;
                if (id != null && (prior?.SaveId ?? (File.Exists(path) ? SaveId(GameDetector.Detect(path)) : null)) == id)
                    return path;
                if (name.Length >= 4 && !Regex.IsMatch(name, "^(game|start|launcher|main|nw|python|renpy)$", RegexOptions.IgnoreCase)
                    && name.Equals(Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase)
                    && (prior != null || File.Exists(path) && GameDetector.Detect(path).Engine == game.Engine))
                    paths.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or JsonException) { }
        }
        return paths.Count == 1 ? paths[0] : null;
    }

    internal static FileStream LockIndex(string exe)
    {
        var origin = Path.GetDirectoryName(Path.GetFullPath(exe))!;
        if (Inside(origin, Root) || Inside(Root, origin))
            throw new IOException("请选择资料库以外的独立游戏目录。");
        var path = Index(exe) + ".lock";
        Guard(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal static void Associate(GameInfo game, string previous)
    {
        CheckGame(game);
        previous = Path.GetFullPath(previous);
        if (Key(previous) == Key(game.ExecutablePath)) throw new InvalidOperationException("请选择不同版本的游戏程序。");
        using var lease = LockIndex(game.ExecutablePath);
        if (File.Exists(Index(game.ExecutablePath)) || IsFreshInstallation(game.ExecutablePath))
            throw new InvalidOperationException("此安装已有独立资料库，请选择尚未开始翻译的新版本。");
        var parent = Lookup(previous);
        if ((parent?.Engine ?? GameDetector.Detect(previous).Engine.ToString()) != game.Engine.ToString())
            throw new InvalidOperationException("两个项目的游戏引擎不一致。");
        if (parent?.Parent?.Equals(game.ExecutablePath, StringComparison.OrdinalIgnoreCase) == true)
            throw new InvalidOperationException("不能循环关联两个安装。");
        Atomic(Index(game.ExecutablePath), new LibraryBinding(game.ExecutablePath, parent?.Id ?? Key(previous),
            game.Engine.ToString(), previous, null, SaveId(game), parent?.Current));
    }

    internal static string? Current(string executable)
    {
        var b = Lookup(executable);
        if (b?.Current == null) return null;
        var path = VersionPath(b.Id, b.Current);
        Guard(path);
        return path;
    }

    internal static string ArchivePath(string exe) => Path.Combine(Root, "Imports", Key(exe));

    internal static string Legacy(GameInfo game) => game.Engine switch
    {
        GameEngineKind.Godot or GameEngineKind.UnityIl2Cpp => Path.Combine(TestUserDataProfile.LocalRoot,
            game.Engine == GameEngineKind.Godot ? "godot" : "unity-il2cpp",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(game.ExecutablePath.ToUpperInvariant()))).ToLowerInvariant()),
        _ => Path.Combine(game.RootDirectory, "LiveTranslatorData")
    };

    internal string Data { get; }
    internal string? Prior { get; }
    internal GameInfo Source { get; }
    internal GameInfo Launch { get; }
    readonly LibraryBinding binding;
    internal GameLibrary(GameInfo game, CancellationToken token)
    {
        CheckGame(game);
        Source = game;
        var old = Lookup(game.ExecutablePath);
        var save = SaveId(game);
        if (old != null && (old.Engine != game.Engine.ToString() || old.SaveId != null && save != null && old.SaveId != save))
            throw new InvalidOperationException("同一路径的游戏身份发生变化。请将新游戏放到独立目录后添加，以免混用译库。");
        var key = Key(game.ExecutablePath);
        var version = key + "-" + GameReplica.Fingerprint(game, token);
        var previous = old?.Current != null && old.Current != version ? old.Current : old?.Previous;
        if (previous == null && old?.Parent != null && Lookup(old.Parent) is { } parent && parent.Id == old.Id)
            previous = parent.Current;
        binding = new(game.ExecutablePath, old?.Id ?? key, game.Engine.ToString(), old?.Parent, version, save ?? old?.SaveId, previous);
        Data = VersionPath(binding.Id, version);
        Guard(Data);
        Prior = previous == null ? null : VersionPath(binding.Id, previous);
        Launch = GameReplica.Map(game, Data);
    }

    internal void Commit()
    {
        Atomic(Path.Combine(Data, "installation.json"), binding);
        Atomic(Index(Source.ExecutablePath), binding);
    }

    internal IEnumerable<(string? Directory, GameInfo? Original)> Sources()
    {
        // A reset is per executable, including future language pairs. A fresh snapshot
        // may still follow a later upgrade of this installation, never an older parent.
        if (IsFreshInstallation(Source.ExecutablePath))
        {
            if (Prior != null && Path.GetFileName(Prior).StartsWith(Key(Source.ExecutablePath) + "-", StringComparison.Ordinal))
                yield return (Prior, null);
            yield break;
        }
        if (Prior != null) yield return (Prior, null);
        if (binding.Parent != null && Source.Engine is GameEngineKind.Godot or GameEngineKind.UnityIl2Cpp)
            yield return (Path.Combine(ArchivePath(binding.Parent), "LiveTranslatorData"), null);
        if (binding.Parent != null && Prior == null && File.Exists(binding.Parent) && LegacyArchive.Find(binding.Parent) == null)
        {
            var parent = GameDetector.Detect(binding.Parent);
            if (parent.Engine == Source.Engine) yield return (Legacy(parent), parent);
        }
        if (binding.Parent != null)
        {
            var parentArchive = LegacyArchive.Resolve(binding.Parent, Source.Engine);
            if (parentArchive != null) yield return (Legacy(parentArchive), parentArchive);
        }
        yield return (Legacy(Source), Source);
        if (Source.Engine is GameEngineKind.Godot or GameEngineKind.UnityIl2Cpp)
            yield return (Path.Combine(ArchivePath(Source.ExecutablePath), "LiveTranslatorData"), null);
        var archive = LegacyArchive.Resolve(Source.ExecutablePath, Source.Engine);
        if (archive != null) yield return (Legacy(archive), archive);
    }
}
