using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App;

internal sealed class RpgMakerBridgeInstaller
{
    private const string PluginName = "TranslatorLab_RPGMaker";
    private const string BeginMarker = "// TRANSLATORLAB BEGIN";
    private const string EndMarker = "// TRANSLATORLAB END";
    private const string Owner = "en-cn-live-translator.rpgmaker-bridge";
    // Verified v1.4.51 release payload, before ownership manifests existed.
    private const string LegacyPayloadSha256 = "6E20B52A8CC50D2B67560257865A833C4F1B044E14CB5ADF7291511CAE982B27";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Manifest(int SchemaVersion, string Owner, string Sha256, string? PendingSha256 = null);

    public void Install(string webRoot, string? payloadPath = null)
    {
        webRoot = Path.GetFullPath(webRoot);
        var pluginListPath = Path.Combine(webRoot, "js", "plugins.js");
        var pluginDirectory = Path.Combine(webRoot, "js", "plugins");
        var installedName = originalName(pluginDirectory);
        var pluginPath = Path.Combine(pluginDirectory, installedName + ".js");
        static string originalName(string directory) =>
            File.Exists(Path.Combine(directory,"EN_CN_LiveTranslator_RPGMaker.js")) ? "EN_CN_LiveTranslator_RPGMaker" : PluginName;
        var manifestPath = pluginPath + ".en-cn-live-translator.json";
        var sourcePath = payloadPath ?? PackagePaths.ResolveResourceFile(Path.Combine("bridge", "rpgmaker", PluginName + ".js"));
        var originalList = ReadSafeFile(pluginListPath, 8 * 1024 * 1024)
            ?? throw new FileNotFoundException("RPG Maker 游戏缺少 js\\plugins.js。", pluginListPath);
        var payload = File.ReadAllBytes(sourcePath);
        if (payload.Length is 0 or > 4 * 1024 * 1024) throw new InvalidDataException("RPG Maker 文字桥大小无效。");
        var original = Utf8.GetString(originalList).TrimStart('\uFEFF');
        if (!original.Contains("$plugins", StringComparison.Ordinal))
            throw new InvalidOperationException("js\\plugins.js 结构无法识别，未修改游戏文件。");
        var newLine = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var block = string.Join(newLine, BeginMarker,
            "$plugins.push({name:\"" + installedName + "\",status:true,description:\"TranslatorLAB translation bridge\",parameters:{}});", EndMarker);
        var updatedText = ReplaceOrAppendBlock(original, block, newLine);
        var updatedList = updatedText == original ? originalList : Utf8.GetBytes(updatedText);
        ValidatePath(pluginDirectory);
        var originalPlugin = ReadSafeFile(pluginPath, 4 * 1024 * 1024);
        var originalManifest = ReadSafeFile(manifestPath, 4096);
        var manifest = ReadManifest(originalManifest);
        var oldHash = originalPlugin is null ? null : Hash(originalPlugin);
        var newHash = Hash(payload);
        if (manifest is not null && originalPlugin is null)
            throw new IOException("RPG Maker 已管理文字桥缺失，未重新覆盖部署。");
        if (oldHash is not null && oldHash != newHash && oldHash != LegacyPayloadSha256
            && (manifest is null || oldHash != manifest.Sha256 && oldHash != manifest.PendingSha256))
            throw new IOException("RPG Maker 同名文字桥已被人工或其他程序修改，未覆盖：" + pluginPath);
        if (manifest is not null && oldHash != manifest.Sha256 && oldHash != manifest.PendingSha256)
            throw new IOException("RPG Maker 文字桥与管理记录不一致，未覆盖：" + pluginPath);

        var listChanged = !originalList.AsSpan().SequenceEqual(updatedList);
        var pluginChanged = originalPlugin is null || !originalPlugin.AsSpan().SequenceEqual(payload);
        var listBackup = pluginListPath + ".en-cn-live-translator.bak";
        var payloadBackup = oldHash is not null && pluginChanged
            ? pluginPath + ".en-cn-live-translator." + oldHash.ToLowerInvariant() + ".bak" : null;
        var existingListBackup = ReadSafeFile(listBackup, 8 * 1024 * 1024);
        if (payloadBackup is not null)
        {
            var backup = ReadSafeFile(payloadBackup, 4 * 1024 * 1024);
            if (backup is not null && !backup.AsSpan().SequenceEqual(originalPlugin))
                throw new IOException("RPG Maker 文字桥备份已被修改，未覆盖。");
        }
        Directory.CreateDirectory(pluginDirectory);
        ValidatePath(pluginDirectory);
        if (listChanged && existingListBackup is null) WriteAtomic(listBackup, originalList, null);
        if (payloadBackup is not null && !Path.Exists(payloadBackup)) WriteAtomic(payloadBackup, originalPlugin!, null);

        var finalManifest = JsonSerializer.SerializeToUtf8Bytes(new Manifest(1, Owner, newHash));
        var pendingManifest = JsonSerializer.SerializeToUtf8Bytes(new Manifest(1, Owner, oldHash ?? newHash, pluginChanged ? newHash : null));
        var manifestWritten = false;
        var pluginWritten = false;
        var listWritten = false;
        try
        {
            // A pending manifest authorizes exact old/new bytes only, enabling
            // interrupted upgrades without adopting manual edits.
            WriteAtomic(manifestPath, pendingManifest, originalManifest);
            manifestWritten = true;
            if (pluginChanged) { WriteAtomic(pluginPath, payload, originalPlugin); pluginWritten = true; }
            if (listChanged) { WriteAtomic(pluginListPath, updatedList, originalList); listWritten = true; }
            WriteAtomic(manifestPath, finalManifest, pendingManifest);
        }
        catch (Exception installError) when (installError is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (listWritten) Restore(pluginListPath, originalList, updatedList);
                if (pluginWritten) Restore(pluginPath, originalPlugin, payload);
                if (manifestWritten) Restore(manifestPath, originalManifest, pendingManifest);
            }
            catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
            { throw new IOException("RPG Maker 部署失败；自动恢复未完成，原字节备份已保留。", new AggregateException(installError, restoreError)); }
            throw;
        }
    }

    private static Manifest? ReadManifest(byte[]? contents)
    {
        if (contents is null) return null;
        Manifest? manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(contents); }
        catch (JsonException error) { throw new InvalidDataException("RPG Maker 文字桥管理记录无效，未覆盖。", error); }
        if (manifest is null || manifest.SchemaVersion != 1 || manifest.Owner != Owner
            || !IsHash(manifest.Sha256) || manifest.PendingSha256 is not null && !IsHash(manifest.PendingSha256))
            throw new InvalidDataException("RPG Maker 文字桥管理记录无效，未覆盖。");
        return manifest;
    }

    private static bool IsHash(string? value) => value is { Length: 64 }
        && value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string ReplaceOrAppendBlock(string source, string block, string newLine)
    {
        source=source.Replace("// EN-CN LIVE TRANSLATOR BEGIN", BeginMarker, StringComparison.Ordinal)
            .Replace("// EN-CN LIVE TRANSLATOR END", EndMarker, StringComparison.Ordinal);
        var begin = source.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = source.IndexOf(EndMarker, StringComparison.Ordinal);
        if ((begin >= 0) != (end >= 0) || begin >= 0 && (end < begin
            || source.IndexOf(BeginMarker, begin + BeginMarker.Length, StringComparison.Ordinal) >= 0
            || source.IndexOf(EndMarker, end + EndMarker.Length, StringComparison.Ordinal) >= 0))
            throw new InvalidOperationException("RPG Maker 翻译桥标记不完整，未修改 plugins.js。");
        return begin >= 0 ? source[..begin] + block + source[(end + EndMarker.Length)..]
            : source.TrimEnd() + newLine + block + newLine;
    }

    private static void ValidatePath(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current is not null; current = current.Parent)
            if (Path.Exists(current.FullName) && (File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("RPG Maker 部署路径不能经过符号链接或重解析点：" + current.FullName);
    }

    private static byte[]? ReadSafeFile(string path, int maximumBytes)
    {
        ValidatePath(path);
        if (!Path.Exists(path)) return null;
        if (Directory.Exists(path)) throw new IOException("RPG Maker 部署文件名被目录占用：" + path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maximumBytes) throw new InvalidDataException("RPG Maker 部署文件超出大小限制。");
        var contents = new byte[checked((int)stream.Length)];
        stream.ReadExactly(contents);
        return contents;
    }

    private static void WriteAtomic(string path, byte[] contents, byte[]? expected)
    {
        ValidatePath(path);
        var current = ReadSafeFile(path, 8 * 1024 * 1024);
        if ((current is null) != (expected is null) || current is not null && !current.AsSpan().SequenceEqual(expected))
            throw new IOException("RPG Maker 部署期间文件被其他程序修改，未覆盖：" + path);
        if (current is not null && current.AsSpan().SequenceEqual(contents)) return;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(contents);
            ValidatePath(path);
            File.Move(temporary, path, overwrite: expected is not null);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void Restore(string path, byte[]? original, byte[] installed)
    {
        if (original is not null) WriteAtomic(path, original, installed);
        else
        {
            var current = ReadSafeFile(path, 8 * 1024 * 1024);
            if (current is null) return;
            if (!current.AsSpan().SequenceEqual(installed)) throw new IOException("RPG Maker 文件已再次修改，未覆盖恢复：" + path);
            File.Delete(path);
        }
    }
}
