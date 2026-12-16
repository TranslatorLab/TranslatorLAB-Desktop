using System.Text.Json;

namespace EnCn.LiveTranslator.App;

/// <summary>Locates immutable resources without depending on the shortcut's working directory.</summary>
internal static class PackagePaths
{
    private const string MarkerName = "package-layout.json";
    private const int MaximumMarkerBytes = 16 * 1024;

    public static string ResolveResourceFile(string relativePath, string? baseDirectory = null)
    {
        var path = ResolveResourcePath(relativePath, baseDirectory, File.Exists);
        if (!File.Exists(path))
            throw new FileNotFoundException($"软件资源文件缺失：{path}。请完整解压软件包并保留 app 与 resources 目录。", path);
        return path;
    }

    public static string ResolveResourceDirectory(string relativePath, string? baseDirectory = null)
    {
        var path = ResolveResourcePath(relativePath, baseDirectory, Directory.Exists);
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"软件资源目录缺失：{path}。请完整解压软件包并保留 app 与 resources 目录。");
        return path;
    }

    private static string ResolveResourcePath(string relativePath, string? baseDirectory, Func<string, bool> exists)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var components = relativePath.Split(['/', '\\']);
        if (Path.IsPathRooted(relativePath)
            || components.Any(component => component is "" or "." or ".." || component.Contains(':')))
            throw new ArgumentException("资源路径必须位于软件资源目录内。", nameof(relativePath));

        var applicationDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory));
        var relative = Path.Combine(components);
        var parent = Directory.GetParent(applicationDirectory);
        if (string.Equals(Path.GetFileName(applicationDirectory), "app", StringComparison.OrdinalIgnoreCase)
            && parent is not null)
        {
            var marker = Path.Combine(parent.FullName, MarkerName);
            if (File.Exists(marker))
            {
                ValidateMarker(marker);
                // A declared package never falls back to leftover development/legacy payloads.
                return Path.Combine(parent.FullName, "resources", relative);
            }
        }

        var developmentResources = Path.Combine(applicationDirectory, "resources");
        if (Directory.Exists(developmentResources))
            return Path.Combine(developmentResources, relative);

        // Older flat releases used these two directories beside the executable.
        // Do not search parents, the current directory, or other loose file names.
        if (components[0] is "bridge" or "unity-loader")
        {
            var legacy = Path.Combine(applicationDirectory, relative);
            if (exists(legacy)) return legacy;
        }

        return Path.Combine(developmentResources, relative);
    }

    private static void ValidateMarker(string marker)
    {
        try
        {
            using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaximumMarkerBytes)
                throw new InvalidDataException("软件目录标记超过大小限制。");
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schemaVersion", out var schema)
                || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out var version) || version != 1
                || !Matches(root, "product", "EN-CN Live Translator")
                || !Matches(root, "layout", "app-resources"))
                throw new InvalidDataException("软件目录标记与当前程序不匹配。");
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"软件目录标记无效：{marker}。请重新完整解压软件包。", exception);
        }
    }

    private static bool Matches(JsonElement root, string name, string expected) =>
        root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && string.Equals(value.GetString(), expected, StringComparison.Ordinal);
}
