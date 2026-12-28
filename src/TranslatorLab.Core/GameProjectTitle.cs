using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// A title is a presentation property only. Never derive installation IDs,
// version relationships, cache directories or process ownership from it.
internal static class GameProjectTitle
{
    private static readonly string[] GenericNames =
    [
        "Game", "Game.exe", "nw", "nw.exe", "nwjs", "NW.js", "NW.js.exe",
        "RPG Maker MV", "RPG Maker MZ", "RPGMV", "RPGMZ", "RPG Maker", "Untitled",
        "index.html", "Loading", "Loading...", "Loading…", "about:blank", "chrome-error://chromewebdata/"
    ];

    internal static bool NeedsTitle(GameProject project)
    {
        var stem = Path.GetFileNameWithoutExtension(project.ExecutablePath);
        return GenericNames.Contains(stem, StringComparer.OrdinalIgnoreCase)
            && (project.DisplayName.Equals(stem, StringComparison.OrdinalIgnoreCase)
                || project.DisplayName.Equals(stem + ".exe", StringComparison.OrdinalIgnoreCase)
                || project.DisplayName.Equals("Game", StringComparison.OrdinalIgnoreCase));
    }

    // A disconnected or moved game may not have any readable metadata. The
    // directory is just a hint and must never become its stored title.
    internal static string ForDisplay(GameProject project)
    {
        if (!NeedsTitle(project)) return project.DisplayName;
        var folder = Path.GetFileName(Path.GetDirectoryName(project.ExecutablePath));
        return FromWindow(folder) ?? project.DisplayName;
    }

    internal static bool TryApply(GameProject latest, GameProject snapshot, string? title, out GameProject updated)
    {
        updated = latest;
        if (latest.Id != snapshot.Id
            || !string.Equals(latest.ExecutablePath, snapshot.ExecutablePath, StringComparison.OrdinalIgnoreCase)
            || latest.DisplayName != snapshot.DisplayName || !NeedsTitle(latest)
            || FromWindow(title) is not { } clean) return false;
        updated = latest with { DisplayName = clean };
        return true;
    }

    internal static string? FromWindow(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var name = title.Trim();
        if (name.Length is 0 or > 256 || name.Any(char.IsControl)
            || name.Any(c => c is '\uFFFD' or '\u2028' or '\u2029' or >= '\u202a' and <= '\u202e')
            || !name.Any(char.IsLetterOrDigit)
            || GenericNames.Contains(name, StringComparer.OrdinalIgnoreCase)
            || name.Contains("://", StringComparison.Ordinal) || name.StartsWith(@"\\", StringComparison.Ordinal)
            || name.StartsWith("DevTools - ", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(" (Not Responding)", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(" (未响应)", StringComparison.Ordinal)
            || Path.IsPathFullyQualified(name)) return null;
        return name;
    }

    // Background probing must not start an executable, load a script or
    // connect to a saved network share. Missing metadata is non-fatal.
    internal static string? FromFiles(string executable)
    {
        if (!Path.IsPathFullyQualified(executable) || executable.StartsWith(@"\\", StringComparison.Ordinal)
            || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || !GenericNames.Contains(Path.GetFileNameWithoutExtension(executable), StringComparer.OrdinalIgnoreCase))
            return null;
        try
        {
            var root = Path.GetDirectoryName(executable);
            if (root == null || new DriveInfo(Path.GetPathRoot(executable)!).DriveType == DriveType.Network) return null;
            for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
                if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            if (!File.Exists(executable)) return null;
            var nested = Path.Combine(root, "www");
            var package = Path.Combine(root, "package.json");
            var candidates = new List<string>(2);
            foreach (var web in new[] { root, nested })
            {
                if (!LocalDirectory(web)) continue;
                var js = Path.Combine(web, "js");
                if (!LocalDirectory(js) || !(File.Exists(Path.Combine(js, "rpg_core.js"))
                    || File.Exists(Path.Combine(js, "rmmz_core.js")))) continue;
                candidates.Add(web);
            }
            if (candidates.Count == 0) return null;
            // A repacked game can leave stale scripts or a launcher page at
            // the root. Check all game databases before falling back to a
            // launcher title, respecting the NW.js entry point on ties.
            if (candidates.Count == 2 && JsonTitle(package, "main") is { } entry
                && entry.Replace('\\', '/').TrimStart('.', '/').Equals("www/index.html", StringComparison.OrdinalIgnoreCase))
                candidates.Reverse();
            foreach (var web in candidates)
            {
                var data = Path.Combine(web, "data");
                if (LocalDirectory(data) && JsonTitle(Path.Combine(data, "System.json"), "gameTitle") is { } db)
                    return db;
            }
            foreach (var web in candidates)
                if (HtmlTitle(Path.Combine(web, "index.html")) is { } page) return page;
            foreach (var web in candidates)
                if (JsonTitle(Path.Combine(web, "package.json"), "window", "title") is { } title) return title;
            if (!candidates.Contains(root)) return JsonTitle(package, "window", "title");
        }
        catch (Exception error) when (Unreadable(error)) { }
        return null;
    }

    private static bool LocalDirectory(string path) =>
        Directory.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private static bool Unreadable(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException
        or JsonException or InvalidOperationException or RegexMatchTimeoutException;

    private static string? Read(string path, int limit)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || info.Length == 0 || info.Length > limit) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var size = stream.Length;
        if (size <= 0 || size > limit) return null;
        var bytes = new byte[(int)size];
        stream.ReadExactly(bytes);
        return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
    }

    private static string? JsonTitle(string path, params string[] fields)
    {
        try
        {
            if (Read(path, fields[0] == "gameTitle" ? 4 * 1024 * 1024 : 128 * 1024) is not { } text) return null;
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true });
            var value = doc.RootElement;
            foreach (var key in fields)
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value)) return null;
            return value.ValueKind == JsonValueKind.String ? FromWindow(value.GetString()) : null;
        }
        catch (Exception error) when (Unreadable(error)) { return null; }
    }

    private static string? HtmlTitle(string path)
    {
        try
        {
            if (Read(path, 256 * 1024) is not { } html) return null;
            const RegexOptions flags = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline;
            var budget = TimeSpan.FromMilliseconds(100);
            // Ignore examples in comments, JavaScript and styles. Read the
            // actual title element only, never assignments to document.title.
            html = Regex.Replace(html, @"<!--.*?-->|<(script|style)\b[^>]*>.*?</\1\s*>", "", flags, budget);
            var title = Regex.Match(html, @"<title\b[^>]*>([^<]{1,2048})</title\s*>", flags, budget);
            if (!title.Success) return null;
            return FromWindow(Regex.Replace(WebUtility.HtmlDecode(title.Groups[1].Value), @"\s+", " "));
        }
        catch (Exception error) when (Unreadable(error)) { return null; }
    }
}
