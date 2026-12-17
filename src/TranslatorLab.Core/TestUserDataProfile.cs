using System.Diagnostics;
using System.Text.Json;

namespace TranslatorLab.App;

/// <summary>
/// A package may opt into a persistent, isolated first-user test profile.
/// Ordinary packages keep their original data locations and account reuse.
/// Initialization reads only the adjacent package marker; it never copies or
/// opens settings, credentials, or a user's existing Codex configuration.
/// </summary>
internal static class TestUserDataProfile
{
    private const int MaximumMarkerBytes = 16 * 1024;
    private sealed record Paths(string? ProfileId, string? ProfileRoot, string SettingsRoot,
        string LocalRoot, string AzureSetupRoot, string? CodexHome);

    private static Paths _paths = ResolvePaths(null, null, null);

    internal static bool IsEnabled => _paths.ProfileId is not null;
    internal static string? ProfileId => _paths.ProfileId;
    internal static string? ProfileRoot => _paths.ProfileRoot;
    internal static string SettingsRoot => _paths.SettingsRoot;
    internal static string LocalRoot => _paths.LocalRoot;
    internal static string AzureSetupRoot => _paths.AzureSetupRoot;
    internal static string? CodexHome => _paths.CodexHome;

    // Keep existing installations on their original files. Never fork a live
    // settings/project store, copy credentials, or create paths in a constructor.
    internal static string DataFile(string kind,string? directory=null)
    {
        if(kind is not ("projects" or "settings"))throw new ArgumentException(nameof(kind));
        var root=directory??SettingsRoot;
        var current=Path.Combine(root,$"TranslatorLAB.{kind}.json");
        var legacy=Path.Combine(root,$"EN-CN-Live-Translator.{kind}.json");
        return !File.Exists(current) && File.Exists(legacy) ? legacy : current;
    }

    // Call before constructing MainWindow and its stores. The optional roots
    // allow tests to verify persistence without touching real user directories.
    internal static void InitializeFromPackage(string? baseDirectory = null,
        string? localApplicationData = null, string? documents = null)
    {
        var profileId = ReadPackageProfileId(baseDirectory ?? AppContext.BaseDirectory);
        _paths = ResolvePaths(profileId, localApplicationData, documents);
    }

    internal static string? ReadPackageProfileId(string baseDirectory)
    {
        var applicationDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        if (!string.Equals(Path.GetFileName(applicationDirectory), "app", StringComparison.OrdinalIgnoreCase))
            return null;
        var parent = Directory.GetParent(applicationDirectory);
        if (parent is null) return null;
        var marker = Path.Combine(parent.FullName, "package-layout.json");
        if (!File.Exists(marker)) return null;
        try
        {
            using var stream = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaximumMarkerBytes) throw new InvalidDataException("软件目录标记超过大小限制。");
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schemaVersion", out var schema)
                || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1
                || !Matches(root, "product", "TranslatorLAB")
                || !Matches(root, "layout", "app-resources"))
                throw new InvalidDataException("软件目录标记与当前程序不匹配。");
            if (!root.TryGetProperty("testProfileId", out var profile)) return null;
            if (root.EnumerateObject().Count(property => property.NameEquals("testProfileId")) != 1
                || profile.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("测试用户配置标识无效。");
            return ValidateProfileId(profile.GetString());
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            // Never silently fall back to personal accounts when an intended
            // isolated package has an invalid profile declaration.
            throw new InvalidDataException("软件测试配置标记无效，请重新完整解压测试包。", exception);
        }
    }

    private static string ValidateProfileId(string? value)
    {
        if (value is null || value.Length is < 1 or > 64 || !IsAsciiLetterOrDigit(value[0])
            || value.Any(character => !IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            throw new InvalidDataException("测试用户配置标识只能包含字母、数字、下划线或连字符。");
        var normalized = value.ToLowerInvariant();
        if (normalized is "con" or "prn" or "aux" or "nul"
            || normalized.Length == 4 && (normalized.StartsWith("com", StringComparison.Ordinal)
                || normalized.StartsWith("lpt", StringComparison.Ordinal)) && normalized[3] is >= '1' and <= '9')
            throw new InvalidDataException("测试用户配置标识不能使用系统保留名称。");
        return normalized;
    }

    private static bool IsAsciiLetterOrDigit(char value) => value is >= 'a' and <= 'z'
        or >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static Paths ResolvePaths(string? profileId, string? localApplicationData, string? documents)
    {
        var local = Path.GetFullPath(localApplicationData
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        static string Root(string parent)
        {
            var preferred=Path.Combine(parent,"TranslatorLAB");
            var legacy=Path.Combine(parent,"EN-CN Live Translator");
            return !Directory.Exists(preferred) && Directory.Exists(legacy) ? legacy : preferred;
        }
        var ordinaryLocalRoot = Root(local);
        if (profileId is null)
            return new Paths(null, null,
                Root(documents ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
                ordinaryLocalRoot,
                Path.Combine(local, "EN-CN-Live-Translator", "azure-setup"),
                null);
        var root = Path.Combine(ordinaryLocalRoot, "test-profiles", profileId);
        return new Paths(profileId, root, Path.Combine(root, "settings"), Path.Combine(root, "local"),
            Path.Combine(root, "azure-setup"), Path.Combine(root, "codex-home"));
    }

    internal static void ApplyCodexProcessIsolation(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        var codexHome = _paths.CodexHome;
        if (codexHome is null) return;
        foreach (var key in startInfo.Environment.Keys.Where(key => key.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase)).ToArray())
            startInfo.Environment.Remove(key);
        startInfo.Environment["CODEX_HOME"] = codexHome;
        // Explicit file storage prevents a system keychain from reusing the
        // desktop app's identity despite the separate CODEX_HOME directory.
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("cli_auth_credentials_store=\"file\"");
        Directory.CreateDirectory(codexHome);
    }

    private static bool Matches(JsonElement root, string name, string expected) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && string.Equals(value.GetString(), expected, StringComparison.Ordinal);
}
