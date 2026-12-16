using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CacheLanguageRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cache-language-repair-" + Guid.NewGuid().ToString("N"));
    private string CachePath => Path.Combine(_root, "LiveTranslatorData", "translations.json");
    private string GameDirectory => Path.Combine(_root, "game");
    private string BackupDirectory => Path.Combine(Path.GetDirectoryName(CachePath)!, "language-repairs");
    private const string KoreanSentence = "안녕하세요 여행자님.";

    [Fact]
    public async Task QuarantinesOnlyWrongEntriesAndKeepsOtherLanguagesNamesAndCuratedShortTerms()
    {
        var entries = new Dictionary<string, string>
        {
            [Key("Hello")] = KoreanSentence,
            [Key("네")] = "네!",
            [Key("Good")] = "正确中文",
            [Key("Hello", target: "ko")] = KoreanSentence,
            [Key("Hello", target: "fr")] = "Bonjour",
            [Key("Park Jimin", kind: "name")] = "박지민",
            [Key("greeting term")] = "안녕하세요",
        };
        var qualities = entries.Keys.ToDictionary(key => key, _ => TranslationResultQuality.CodexFinal);
        qualities[Key("네")] = TranslationResultQuality.MachineDraft;
        qualities[Key("greeting term")] = TranslationResultQuality.Curated;
        var shared = new Dictionary<string, string>
        {
            [Key("Menu sentence", kind: TranslationCache.NativeUiCacheKind)] = KoreanSentence,
            [Key("Continue", kind: TranslationCache.NativeUiCacheKind)] = "继续",
        };
        var original = await WriteJson(entries, qualities, shared);

        var cache = new TranslationCache(CachePath);
        Assert.Equal(3, cache.RejectedLanguageEntryCount);
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", "Hello", out _));
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", "네", out _));
        AssertValue(cache, "Good", "正确中文");
        AssertValue(cache, "Hello", KoreanSentence, target: "ko");
        AssertValue(cache, "Hello", "Bonjour", target: "fr");
        AssertValue(cache, "Park Jimin", "박지민", kind: "name");
        AssertValue(cache, "greeting term", "안녕하세요");
        Assert.Equal(original, await File.ReadAllBytesAsync(CachePath));
        Assert.Equal(original, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(BackupDirectory))));

        await cache.SavePendingAsync(default);
        using var saved = JsonDocument.Parse(await File.ReadAllBytesAsync(CachePath));
        Assert.False(saved.RootElement.GetProperty("sharedUi").TryGetProperty(Key("Menu sentence", kind: TranslationCache.NativeUiCacheKind), out _));
        Assert.Equal("继续", saved.RootElement.GetProperty("sharedUi").GetProperty(Key("Continue", kind: TranslationCache.NativeUiCacheKind)).GetString());
        var reopened = new TranslationCache(CachePath);
        Assert.Equal(0, reopened.RejectedLanguageEntryCount);
        AssertValue(reopened, "Good", "正确中文");
        Assert.Single(Directory.GetFiles(BackupDirectory));
    }

    [Fact]
    public async Task ExistingMatchingBackupIsReusedAndOriginalBomBytesArePreserved()
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, entries = new Dictionary<string, string> { [Key("Hello")] = KoreanSentence } });
        var bytes = Encoding.UTF8.GetPreamble().Concat(raw).ToArray();
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        await File.WriteAllBytesAsync(CachePath, bytes);
        Assert.Equal(1, new TranslationCache(CachePath).RejectedLanguageEntryCount);
        Assert.Equal(1, new TranslationCache(CachePath).RejectedLanguageEntryCount);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(BackupDirectory))));
        Assert.Empty(Directory.GetFiles(BackupDirectory, "*.tmp"));
    }

    [Fact]
    public async Task ConflictingBackupAbortsWithoutChangingOriginalJsonOrExistingBackup()
    {
        var original = await WriteJson(new() { [Key("Hello")] = KoreanSentence });
        Directory.CreateDirectory(BackupDirectory);
        var backup = Path.Combine(BackupDirectory, "translations-" + Convert.ToHexString(SHA256.HashData(original)) + ".json.backup");
        await File.WriteAllTextAsync(backup, "unrelated existing file");
        Assert.Throws<IOException>(() => new TranslationCache(CachePath));
        Assert.Equal(original, await File.ReadAllBytesAsync(CachePath));
        Assert.Equal("unrelated existing file", await File.ReadAllTextAsync(backup));
        Assert.Single(Directory.GetFiles(BackupDirectory));
    }

    [Fact]
    public async Task UnavailableBackupDirectoryAbortsBeforeAnyEntryCanBeRemoved()
    {
        var original = await WriteJson(new() { [Key("Hello")] = KoreanSentence, [Key("Good")] = "保留" });
        await File.WriteAllTextAsync(BackupDirectory, "blocks directory creation");
        Assert.ThrowsAny<IOException>(() => new TranslationCache(CachePath));
        Assert.Equal(original, await File.ReadAllBytesAsync(CachePath));
        Assert.Equal("blocks directory creation", await File.ReadAllTextAsync(BackupDirectory));
    }

    [Fact]
    public async Task NativeAndJsonAreBothBackedUpBeforeRepairAndReloadNeverReimportsNativePollution()
    {
        var store = Store();
        await store.SaveAsync(new Dictionary<string, string> { [Key("Hello")] = KoreanSentence, [Key("Good")] = "原生中文" },
            new Dictionary<string, TranslationResultQuality> { [Key("Hello")] = TranslationResultQuality.MachineDraft },
            new Dictionary<string, string>(), 8, default);
        var nativePath = Path.Combine(store.ManagedDirectory, "strings.rpy");
        var nativeBytes = await File.ReadAllBytesAsync(nativePath);
        var jsonBytes = await WriteJson(new() { [Key("Hello")] = "JSON旧译文", [Key("Good")] = "JSON旧中文" });

        var cache = new TranslationCache(CachePath, Store());
        Assert.Equal(1, cache.RejectedLanguageEntryCount);
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", "Hello", out _));
        AssertValue(cache, "Good", "原生中文");
        Assert.Equal(jsonBytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(BackupDirectory))));
        Assert.Equal(nativeBytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(Path.Combine(GameDirectory, "LiveTranslatorData", "language-repairs")))));
        Assert.Equal(nativeBytes, await File.ReadAllBytesAsync(nativePath));
        await cache.SavePendingAsync(default);

        var reopened = new TranslationCache(CachePath, Store());
        Assert.Equal(0, reopened.RejectedLanguageEntryCount);
        Assert.False(reopened.TryGet("en", "zh-CN", "dialogue", "Hello", out _));
        AssertValue(reopened, "Good", "原生中文");
        Assert.DoesNotContain(KoreanSentence, await File.ReadAllTextAsync(nativePath));
    }

    [Fact]
    public async Task FailedNativeBackupLeavesBothOriginalFilesUntouchedEvenAfterJsonBackupSucceeded()
    {
        var store = Store();
        await store.SaveAsync(new Dictionary<string, string> { [Key("Hello")] = KoreanSentence },
            new Dictionary<string, TranslationResultQuality>(), new Dictionary<string, string>(), 1, default);
        var nativePath = Path.Combine(store.ManagedDirectory, "strings.rpy");
        var nativeBytes = await File.ReadAllBytesAsync(nativePath);
        var jsonBytes = await WriteJson(new() { [Key("Hello")] = "中文旧视图" });
        var nativeParent = Path.Combine(GameDirectory, "LiveTranslatorData");
        Directory.CreateDirectory(nativeParent);
        await File.WriteAllTextAsync(Path.Combine(nativeParent, "language-repairs"), "blocked");
        Assert.ThrowsAny<IOException>(() => new TranslationCache(CachePath, Store()));
        Assert.Equal(jsonBytes, await File.ReadAllBytesAsync(CachePath));
        Assert.Equal(nativeBytes, await File.ReadAllBytesAsync(nativePath));
        Assert.Equal(jsonBytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(BackupDirectory))));
    }

    [Fact]
    public async Task LegacyMigrationBackupCannotRepopulateRejectedEntriesAfterNativeSaveAndJsonRemoval()
    {
        var legacy = await WriteJson(new() { [Key("Hello")] = KoreanSentence, [Key("Good")] = "保留中文" });
        File.Move(CachePath, CachePath + ".before-native-v1.json");
        var cache = new TranslationCache(CachePath, Store());
        Assert.Equal(1, cache.RejectedLanguageEntryCount);
        Assert.Equal(legacy, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(BackupDirectory))));
        await cache.SavePendingAsync(default);
        File.Delete(CachePath);
        var reopened = new TranslationCache(CachePath, Store());
        Assert.Equal(0, reopened.RejectedLanguageEntryCount);
        Assert.False(reopened.TryGet("en", "zh-CN", "dialogue", "Hello", out _));
        AssertValue(reopened, "Good", "保留中文");
        Assert.Equal(legacy, await File.ReadAllBytesAsync(CachePath + ".before-native-v1.json"));
    }

    [Fact]
    public async Task BackupJunctionIsRejectedWithoutWritingIntoItsTarget()
    {
        var original = await WriteJson(new() { [Key("Hello")] = KoreanSentence });
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", BackupDirectory, outside }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, process.ExitCode);
        try
        {
            Assert.Throws<IOException>(() => new TranslationCache(CachePath));
            Assert.Equal(original, await File.ReadAllBytesAsync(CachePath));
            Assert.Empty(Directory.GetFileSystemEntries(outside));
        }
        finally { Directory.Delete(BackupDirectory); }
    }

    private RenPyNativeTranslationStore Store() => new(GameDirectory, "en", "zh-CN");
    private static string Key(string source, string target = "zh-CN", string kind = "dialogue") =>
        TranslationCache.Key("en", target, kind, source);
    private static void AssertValue(TranslationCache cache, string source, string expected, string target = "zh-CN", string kind = "dialogue")
    {
        Assert.True(cache.TryGet("en", target, kind, source, out var actual));
        Assert.Equal(expected, actual);
    }
    private async Task<byte[]> WriteJson(Dictionary<string, string> entries,
        Dictionary<string, TranslationResultQuality>? qualities = null, Dictionary<string, string>? sharedUi = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, revision = 3, entries,
            qualities = qualities ?? new(), sharedUi = sharedUi ?? new() });
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        await File.WriteAllBytesAsync(CachePath, bytes);
        return bytes;
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}
