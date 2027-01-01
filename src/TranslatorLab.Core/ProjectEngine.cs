using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App;

internal enum ProjectEngine { Unknown, RenPy, Unity, RpgMaker, Godot, Unreal, Html }

// A family is a presentation and queue filter, never permission to open a game.
// Session startup still uses GameDetector's full version and compatibility checks.
internal static class ProjectEngineClassifier
{
    internal static ProjectEngine FromKind(GameEngineKind kind) => kind switch
    {
        GameEngineKind.RenPy => ProjectEngine.RenPy,
        GameEngineKind.UnityMono or GameEngineKind.UnityIl2Cpp => ProjectEngine.Unity,
        GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz => ProjectEngine.RpgMaker,
        GameEngineKind.Godot => ProjectEngine.Godot,
        _ => ProjectEngine.Unknown
    };

    // Background work only. Do not hash executable images, parse game scripts,
    // open translation caches or follow saved network paths during list loading.
    internal static ProjectEngine Detect(string executablePath)
    {
        try
        {
            if (DrivePath(executablePath) && WebGameFiles.IsPage(executablePath)) return ProjectEngine.Html;
            if (!DrivePath(executablePath) ||
                !string.Equals(Path.GetExtension(executablePath), ".exe", StringComparison.OrdinalIgnoreCase))
                return ProjectEngine.Unknown;
            var exe = Path.GetFullPath(executablePath);
            var root = Path.GetDirectoryName(exe);
            var stem = Path.GetFileNameWithoutExtension(exe);
            if (root == null || string.IsNullOrWhiteSpace(stem) || stem.TrimEnd(' ', '.').Length == 0 ||
                stem.Equals("UnityCrashHandler", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("UnityCrashHandler32", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("UnityCrashHandler64", StringComparison.OrdinalIgnoreCase))
                return ProjectEngine.Unknown;

            if (!LocalDirectoryTree(root) || !LocalFile(exe)) return RegisteredEngine(exe);

            if (Folder(root, "game") && Folder(root, "renpy") &&
                (Has(root, stem + ".py") || stem.EndsWith("-32", StringComparison.OrdinalIgnoreCase) &&
                    Has(root, stem[..^3] + ".py")))
                return ProjectEngine.RenPy;

            if (Has(root, "UnityPlayer.dll") && Folder(root, stem + "_Data"))
            {
                var data = Path.Combine(root, stem + "_Data");
                if (Folder(data, "Managed") && Has(Path.Combine(data, "Managed"), "UnityEngine.CoreModule.dll") ||
                    Folder(data, "il2cpp_data") || Has(root, "GameAssembly.dll"))
                    return ProjectEngine.Unity;
            }

            if (RpgMaker(root) || Folder(root, "www") && RpgMaker(Path.Combine(root, "www")))
                return ProjectEngine.RpgMaker;

            if (HasPack(exe, embedded: true) || HasPack(Path.ChangeExtension(exe, ".pck"), embedded: false)
                || HasPack(exe + ".pck", embedded: false))
                return ProjectEngine.Godot;
            if (Unreal(root, stem)) return ProjectEngine.Unreal;
            if (Html(root)) return ProjectEngine.Html;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException or JsonException
            or InvalidOperationException) { }
        return ProjectEngine.Unknown;
    }

    private static bool RpgMaker(string root)
    {
        if (!Folder(root, "js") || !Folder(root, "data") || !Has(root, "index.html")) return false;
        var js = Path.Combine(root, "js");
        return Has(js, "rpg_core.js") && Has(js, "rpg_objects.js")
            || Has(js, "rmmz_core.js") && Has(js, "rmmz_objects.js");
    }

    private static bool Unreal(string root, string stem)
    {
        // Support both the root bootstrapper and the actual Win64 player.
        // Never infer the engine from a "-Shipping" suffix or a .pak alone.
        var current = new DirectoryInfo(root);
        string project;
        if (current.Name.Equals("Win64", StringComparison.OrdinalIgnoreCase)
            && current.Parent is { Parent: { Parent: { } install } game } binaries
            && binaries.Name.Equals("Binaries", StringComparison.OrdinalIgnoreCase))
        {
            if (!stem.Equals(game.Name, StringComparison.OrdinalIgnoreCase) &&
                !stem.Equals(game.Name + "-Win64-Shipping", StringComparison.OrdinalIgnoreCase)) return false;
            root = install.FullName;
            project = game.FullName;
        }
        else
        {
            if (!Folder(root, stem)) return false;
            project = Path.Combine(root, stem);
            var bin = Path.Combine(project, "Binaries");
            var win64 = Path.Combine(bin, "Win64");
            if (!Folder(project, "Binaries") || !Folder(bin, "Win64") ||
                !Has(win64, stem + "-Win64-Shipping.exe") && !Has(win64, stem + ".exe")) return false;
        }
        var content = Path.Combine(project, "Content");
        if (!Folder(root, "Engine") || !Folder(project, "Content") || !Folder(content, "Paks")) return false;
        return new DirectoryInfo(Path.Combine(content, "Paks")).EnumerateFiles().Take(64)
            .Any(f => (f.Attributes & Skip) == 0 && (f.Extension.Equals(".pak", StringComparison.OrdinalIgnoreCase)
                || f.Extension.Equals(".utoc", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool Html(string root)
    {
        // A manual or launcher readme next to a game is not its entry page.
        if (!Has(root, "nw.dll")) return false;
        var web = Path.Combine(root, "www");
        bool nested = Folder(root, "www");
        foreach (string dir in nested ? new[] { root, web } : new[] { root })
        {
            var js = Path.Combine(dir, "js");
            if (Folder(dir, "js") && (Has(js, "rpg_core.js") || Has(js, "rmmz_core.js"))) return false;
        }

        var home = Has(root, "package.json") ? root : nested && Has(web, "package.json") ? web : null;
        if (home == null) return false;
        using var json = ReadMetadata(Path.Combine(home, "package.json"));
        if (json == null || !json.RootElement.TryGetProperty("main", out var main)
            || main.GetString() is not { } entry) return false;
        entry = entry.Replace('\\', '/');
        if (entry.StartsWith("./", StringComparison.Ordinal)) entry = entry[2..];
        if (entry.StartsWith("www/", StringComparison.OrdinalIgnoreCase) && nested && home == root)
        {
            entry = entry[4..];
            home = web;
        }
        return entry.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
            entry.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Has(home, entry);
    }

    // A .pck filename by itself is ambiguous. Check the GDPC header and, for
    // embedded exports, the matching footer and offset using fixed-size reads.
    private static bool HasPack(string path, bool embedded)
    {
        if (!embedded && !LocalFile(path)) return false;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
        long length = file.Length;
        if (length < 20) return false;
        Span<byte> header = stackalloc byte[12];
        if (embedded)
        {
            file.Position = length - header.Length;
            file.ReadExactly(header);
            if (!header[8..].SequenceEqual("GDPC"u8)) return false;
            long size = BinaryPrimitives.ReadInt64LittleEndian(header);
            if (size < 20 || size > length - header.Length) return false;
            file.Position = length - header.Length - size;
        }
        file.ReadExactly(header);
        return header[..4].SequenceEqual("GDPC"u8)
            && BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) is >= 1 and <= 4
            && BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) is >= 2 and <= 4;
    }

    private static bool DrivePath(string path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
        char.IsAsciiLetter(path[0]) && path[1] == ':' && !path.AsSpan(2).Contains(':');

    // Check parents before children so a junction cannot redirect a descendant
    // stat or content read. Cloud placeholders are never opened on this path.
    private const FileAttributes Skip = FileAttributes.ReparsePoint | FileAttributes.Offline;
    private static bool LocalDirectoryTree(string path)
    {
        if (!DrivePath(path)) return false;
        var root = Path.GetPathRoot(path)!;
        if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            return false;
        var current = root;
        foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Folder(current, part)) return false;
            current = Path.Combine(current, part);
        }
        return true;
    }

    private static bool Folder(string root, string name)
    {
        var info = new DirectoryInfo(Path.Combine(root, name));
        return info.Exists && (info.Attributes & Skip) == 0;
    }

    private static bool Has(string root, string name) => LocalFile(Path.Combine(root, name));
    private static bool LocalFile(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && (info.Attributes & Skip) == 0;
    }

    // Missing installations may have a binding or a legacy import. Match the
    // full path inside the record as well as its index key, never a basename.
    private static ProjectEngine RegisteredEngine(string exe)
    {
        var root = GameLibrary.Root;
        if (!LocalDirectoryTree(root)) return ProjectEngine.Unknown;
        var key = GameLibrary.Hash(exe.ToUpperInvariant());
        var path = Path.Combine(root, "Index", key + ".json");
        bool legacy = !Folder(root, "Index") || !LocalFile(path);
        if (legacy)
        {
            path = Path.Combine(GameLibrary.ArchivePath(exe), "import.json");
            if (!LocalDirectoryTree(Path.GetDirectoryName(path)!) || !LocalFile(path))
                return ProjectEngine.Unknown;
        }

        using var json = ReadMetadata(path);
        if (json == null) return ProjectEngine.Unknown;
        var record = json.RootElement;
        if (!record.TryGetProperty(legacy ? "ExecutablePath" : "Executable", out var registered)
            || !string.Equals(registered.GetString(), exe, StringComparison.OrdinalIgnoreCase)
            || !record.TryGetProperty("Engine", out var engine)) return ProjectEngine.Unknown;
        if (engine.ValueKind == JsonValueKind.Number && engine.TryGetInt32(out var value))
            return FromKind((GameEngineKind)value);
        if (engine.ValueKind == JsonValueKind.String &&
            Enum.TryParse<GameEngineKind>(engine.GetString(), out var kind) && kind.ToString() == engine.GetString())
            return FromKind(kind);
        return ProjectEngine.Unknown;
    }

    private static JsonDocument? ReadMetadata(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long size = stream.Length;
        if (size is <= 0 or > 65536) return null;
        var bytes = new byte[(int)size];
        stream.ReadExactly(bytes);
        return JsonDocument.Parse(bytes.AsMemory(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0));
    }
}
