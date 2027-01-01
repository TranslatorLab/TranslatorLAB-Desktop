using System.Text;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// WebView2 reads a small, local, GET-only resource surface. No listener,
// directory listings, child processes, file: URLs or writes to the source.
internal sealed class WebGameFiles
{
    private readonly string root;
    private readonly string page;
    private readonly TavernAssets? tavern;
    internal string Origin { get; }
    internal Uri Entry { get; }

    internal static bool IsPage(string? path) => Path.GetExtension(path)?.ToLowerInvariant() is ".html" or ".htm";

    internal WebGameFiles(string file, bool isTavern)
    {
        if (!IsPage(file) || !Path.IsPathFullyQualified(file) || Path.GetFullPath(file).StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("Choose a local HTML game.");
        file = Path.GetFullPath(file);
        root = Path.GetDirectoryName(file)!;
        page = Path.GetFileName(file);
        if (!Local(file) || new FileInfo(file).Length is <=0 or >64 * 1024 * 1024 ||
            root.Equals(Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose the HTML entry in an extracted game folder.");
        Origin = "https://g-" + GameLibrary.Hash(file.ToUpperInvariant())[..16] + ".translatorlab.invalid";
        Entry = new Uri(Origin + "/" + Uri.EscapeDataString(page));
        if (isTavern) tavern = new TavernAssets(root);
    }

    private static bool Local(string file)
    {
        for (string? part = file; part != null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    private static (Stream Data,string ContentType,int Status) Empty(int status) =>
        (new MemoryStream(Array.Empty<byte>(), false), "text/plain", status);

    internal (Stream Data,string ContentType,int Status) Open(Uri url,string method)
    {
        if (!url.IsAbsoluteUri || method != "GET" || url.UserInfo.Length != 0 ||
            url.GetLeftPart(UriPartial.Authority) != Origin) return Empty(403);
        try
        {
            var path = Uri.UnescapeDataString(url.AbsolutePath);
            if (path.Length < 2 || path.Length > 2048 || !path.StartsWith('/') || path.Contains('\\'))
                return Empty(403);
            var parts = path[1..].Split('/');
            if (parts.Length > 24 || parts.Any(p => p.Length is 0 or >255 || p[0] == '.' || p[^1] is '.' or ' '
                || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.Contains('%')
                || Regex.IsMatch(p, @"^(?:con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                return Empty(403);
            if (tavern?.Resolve(path, url.Query) is { } response)
                return (new MemoryStream(response.Data,false), response.ContentType,200);
            var relative = string.Join(Path.DirectorySeparatorChar,parts);
            if (relative.Equals(page,StringComparison.Ordinal))
            {
                var entry = Path.Combine(root,page);
                if (!Local(entry) || new FileInfo(entry).Length > 64*1024*1024) return Empty(403);
                var html = File.ReadAllText(entry, Encoding.UTF8);
                if (tavern != null)
                {
                    // Retain the active version and its local extensions. The
                    // translation bridge owns rendering, including source mode.
                    html = Regex.Replace(html, @"<script\s+src\s*=\s*[""'](?:\./)?zh-(?:data|render)\.js[""']\s*>\s*</script\s*>",
                        "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));
                    html = Regex.Replace(html, @"(<html\s+lang\s*=\s*[""'])zh-CN([""'])","$1en$2",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,TimeSpan.FromSeconds(2));
                }
                return (new MemoryStream(Encoding.UTF8.GetBytes(html),false),"text/html; charset=utf-8",200);
            }
            if (parts[0].Equals("api",StringComparison.OrdinalIgnoreCase) ||
                parts[0].ToLowerInvariant() is "node_modules" or "saves" or "library" or "userdata" or "wayward-imagegen" ||
                parts[^1].ToLowerInvariant() is "server.js" or "zh-render.js" or "zh-data.js") return Empty(403);
            string? mime = Path.GetExtension(relative).ToLowerInvariant() switch
            {
                ".png"=>"image/png", ".webp"=>"image/webp", ".jpg" or ".jpeg"=>"image/jpeg", ".gif"=>"image/gif",
                ".avif"=>"image/avif", ".ico"=>"image/x-icon", ".svg"=>"image/svg+xml",
                ".js" or ".mjs"=>"text/javascript; charset=utf-8", ".css"=>"text/css; charset=utf-8",
                ".woff"=>"font/woff", ".woff2"=>"font/woff2", ".ttf"=>"font/ttf", ".otf"=>"font/otf",
                ".wav"=>"audio/wav", ".ogg"=>"audio/ogg", ".mp3"=>"audio/mpeg", ".m4a"=>"audio/mp4",
                ".mp4"=>"video/mp4", ".webm"=>"video/webm",
                ".json" when parts[0] is "mods" or "images" or "assets" or "data" => "application/json",
                _=>null
            };
            if (mime == null) return Empty(404);
            var file = Path.GetFullPath(Path.Combine(root,relative));
            if (!GameLibrary.Inside(root,file) || !Local(file)) return Empty(403);
            return (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan), mime,200);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or RegexMatchTimeoutException) { return Empty(404); }
    }
}
