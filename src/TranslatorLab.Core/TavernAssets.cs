using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App;

// Local GET responses only. The host rejects non-GET requests and handles ordinary
// files separately. No game process, Node server, media generation or disk writes.
internal sealed class TavernAssets(string root)
{
    private readonly DirectoryInfo _root = new(root);
    private static readonly string[] Folders = ["", "patrons", "characters", "jobs"];
    private const int MaxMedia = 100_000;
    private const int MaxScripts = 1024;
    private const int MaxScriptBytes = 32 * 1024 * 1024;
    private static readonly StringComparer FileOrder = StringComparer.Create(CultureInfo.GetCultureInfo("en-US"), false);

    internal (byte[] Data, string ContentType)? Resolve(string path, string query)
    {
        if (path is not ("/events.js" or "/api/dev" or "/api/packs" or "/api/pack" or "/api/images")) return null;
        try
        {
            // Check every ancestor, including the selected game root itself.
            for (DirectoryInfo? folder = _root; folder != null; folder = folder.Parent)
                if (!Plain(folder)) return null;
            if (path == "/api/dev") return Json(new { on = false });
            if (path == "/events.js") return (Bundle(), "text/javascript; charset=utf-8");
            var images = new DirectoryInfo(Path.Combine(_root.FullName, "images"));
            if (path == "/api/packs")
            {
                var names = Children(images).OfType<DirectoryInfo>().Select(x => x.Name)
                    .Where(PackName).OrderBy(n => n == "default" ? 0 : 1).ThenBy(n => n, FileOrder).ToList();
                // The native server normally creates this directory at startup.
                if (!names.Contains("default", StringComparer.OrdinalIgnoreCase)) names.Insert(0, "default");
                return Json(names);
            }
            var value = Parameter(query, "pack");
            var pack = string.IsNullOrEmpty(value) ? "default" : value.ToLowerInvariant();
            if (!PackName(pack) || !Plain(images)) return null;
            var dir = new DirectoryInfo(Path.Combine(images.FullName, pack));
            if (path == "/api/pack") return Manifest(dir);
            var media = Media(dir).Take(MaxMedia + 1).ToList();
            if (media.Count > MaxMedia) return null;
            return !string.IsNullOrEmpty(Parameter(query, "times"))
                ? Json(media.Select(m => new object[] { m.Name, (m.File.LastWriteTimeUtc - DateTime.UnixEpoch).TotalMilliseconds }))
                : Json(media.Select(m => m.Name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static (byte[] Data, string ContentType) Json<T>(T value) =>
        (JsonSerializer.SerializeToUtf8Bytes(value), "application/json; charset=utf-8");

    private static string? Parameter(string query, string name)
    {
        foreach (var part in query.TrimStart('?').Split('&'))
        {
            int separator = part.IndexOf('=');
            if (WebUtility.UrlDecode(separator < 0 ? part : part[..separator]) == name)
                return separator < 0 ? "" : WebUtility.UrlDecode(part[(separator + 1)..]);
        }
        return null;
    }

    private static bool PackName(string value) =>
        value.Length is > 0 and <= 40 && !value.Equals("trash", StringComparison.OrdinalIgnoreCase) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool Plain(FileSystemInfo item)
    {
        item.Refresh();
        return item.Exists && (item.Attributes & FileAttributes.ReparsePoint) == 0;
    }

    private static IEnumerable<FileSystemInfo> Children(DirectoryInfo dir) =>
        Plain(dir) ? dir.EnumerateFileSystemInfos().Where(Plain) : Enumerable.Empty<FileSystemInfo>();

    private static IEnumerable<(string Name, FileInfo File)> Media(DirectoryInfo dir)
    {
        static bool Supported(FileInfo f) =>
            f.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".mp4" or ".webm";
        foreach (var entry in Children(dir).OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            if (entry is FileInfo file && Supported(file)) yield return (file.Name, file);
            else if (entry is DirectoryInfo sub && PackName(sub.Name))
                foreach (var nested in Children(sub).OfType<FileInfo>().Where(Supported).OrderBy(f => f.Name, StringComparer.Ordinal))
                    yield return (sub.Name + "/" + nested.Name, nested);
        }
    }

    private static byte[] Read(FileInfo file, int budget)
    {
        if (!Plain(file)) throw new IOException();
        using var stream = file.OpenRead();
        long length = stream.Length;
        if (length > budget) throw new InvalidDataException();
        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static (byte[] Data, string ContentType) Manifest(DirectoryInfo dir)
    {
        var file = new FileInfo(Path.Combine(dir.FullName, "pack.json"));
        if (Plain(dir) && Plain(file))
        {
            try
            {
                using var doc = JsonDocument.Parse(Read(file, 1024 * 1024));
                return Json(doc.RootElement);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        return Json(new { });
    }

    private byte[] Bundle()
    {
        var events = new DirectoryInfo(Path.Combine(_root.FullName, "events"));
        if (!Plain(events)) return [];
        var buffer = new StringBuilder();
        int first = 1, files = 0, budget = MaxScriptBytes;
        foreach (var folder in Folders)
        {
            var dir = folder.Length == 0 ? events : new DirectoryInfo(Path.Combine(events.FullName, folder));
            var scripts = Children(dir).OfType<FileInfo>()
                .Where(f => f.Name.EndsWith(".js", StringComparison.Ordinal) && !f.Name.StartsWith('_'))
                .Take(MaxScripts + 1)
                .OrderBy(f => folder.Length == 0 && f.Name == "core.js" ? 0 : 1)
                .ThenBy(f => f.Name, folder.Length == 0 ? FileOrder : StringComparer.Ordinal);
            foreach (var file in scripts)
            {
                if (++files > MaxScripts) throw new InvalidDataException();
                string name = JsonSerializer.Serialize(folder.Length == 0 ? file.Name : folder + "/" + file.Name);
                var bytes = Read(file, Math.Min(8 * 1024 * 1024, budget));
                budget -= bytes.Length;
                string code = Encoding.UTF8.GetString(bytes);
                // Match server.js line numbering and runtime error isolation. Never
                // compile, evaluate, or spawn a JavaScript engine while reading packs.
                buffer.Append("PACK_FILE = ").Append(name).Append(";\ntry {\n");
                first += 2;
                buffer.Append(code).Append("\n} catch (e) { PACK_ERRORS.push({ file: ").Append(name)
                    .Append(", error: String(e.message || e), stack: String(e.stack || \"\"), first: ")
                    .Append(first.ToString(CultureInfo.InvariantCulture)).Append(" }); }\n");
                first += code.AsSpan().Count('\n') + 2;
            }
        }
        return Encoding.UTF8.GetBytes(buffer.ToString());
    }
}
