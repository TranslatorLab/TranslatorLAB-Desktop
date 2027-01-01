using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed record RenPyNativePackageExportResult(
    string Path, int TranslatedStrings, int ConflictingSources, int FileCount)
{
    public int SkippedEntries { get; init; }
}

/// <summary>Installs generated support files and exports a standalone, strict-allowlist language ZIP.</summary>
internal sealed class RenPyNativePackageService
{
    private const string Owner = "en-cn-live-translator.native-language-support";
    private const string FontName = "NotoSansCJKsc-Regular.otf";
    private const string LicenseName = "OFL.txt";
    private const int MaximumManifestBytes = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private static readonly Regex LanguageNamePattern = new(@"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex HashPattern = new(@"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant);
    private readonly string? _supportResourcesDirectory;

    // A pending hash makes cancellation/crash recovery safe between replacing a
    // generated file and committing its manifest. Both hashes authorize only exact bytes.
    private sealed record FileHashes(string Sha256, string? PendingSha256 = null);
    private sealed record SupportManifest(int SchemaVersion, string Owner, SortedDictionary<string, FileHashes> Files);
    private sealed record PlannedFile(string RelativePath, string FullPath, byte[] Contents, string Hash, string? PreviousHash);

    public RenPyNativePackageService(string? supportResourcesDirectory = null) =>
        _supportResourcesDirectory = supportResourcesDirectory;

    public async Task PrepareSupportAsync(
        RenPyNativeTranslationStore store,
        string targetLanguage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ValidateTarget(store, targetLanguage);
        var generated = await GetSupportFilesAsync(store, targetLanguage, cancellationToken).ConfigureAwait(false);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(store.GameDirectory));
        ValidatePath(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("游戏的 game 目录不存在。");
        var metadata = ResolveGamePath(root, "game/LiveTranslatorData");
        EnsureDirectory(metadata);
        var manifestPath = ResolveGamePath(root, "game/LiveTranslatorData/renpy-native-support.json");
        var lockPath = ResolveGamePath(root, "game/LiveTranslatorData/.renpy-native-support.lock");
        await using var writer = await AcquireWriterAsync(lockPath, cancellationToken).ConfigureAwait(false);
        var (manifest, manifestHash) = await ReadManifestAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        // Clear only a previously owned fallback when the selected source layer
        // disappeared; leaving its old compiled dialogue would shadow the game.
        var fallbackPath = RenPySourceLanguageFallback.RelativePath(store.LanguageName);
        if (manifest.Files.ContainsKey(fallbackPath) && !generated.ContainsKey(fallbackPath))
            generated.Add(fallbackPath, RenPySourceLanguageFallback.Render(store.LanguageName, null));
        var planned = new List<PlannedFile>();

        // Complete collision checks before changing any language/font/menu file.
        foreach (var pair in generated.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = ResolveGamePath(root, pair.Key);
            var currentHash = await ReadHashAsync(path, cancellationToken).ConfigureAwait(false);
            var newHash = Hash(pair.Value);
            if (currentHash is not null && currentHash != newHash
                && (!manifest.Files.TryGetValue(pair.Key, out var recorded)
                    || (currentHash != recorded.Sha256 && currentHash != recorded.PendingSha256)))
                throw new IOException($"语言支持文件已被其他程序或人工修改，未覆盖：{pair.Key}");
            planned.Add(new(pair.Key, path, pair.Value, newHash, currentHash));
        }

        var pending = new SortedDictionary<string, FileHashes>(manifest.Files, StringComparer.Ordinal);
        foreach (var file in planned)
            pending[file.RelativePath] = file.PreviousHash is not null && file.PreviousHash != file.Hash
                ? new(file.PreviousHash, file.Hash) : new(file.Hash);
        var pendingBytes = SerializeManifest(pending);
        await WriteAtomicallyAsync(manifestPath, pendingBytes, manifestHash, cancellationToken).ConfigureAwait(false);
        var pendingHash = Hash(pendingBytes);

        foreach (var file in planned)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ResolveGamePath(root, file.RelativePath);
            if (file.PreviousHash == file.Hash) continue;
            await WriteAtomicallyAsync(file.FullPath, file.Contents, file.PreviousHash, cancellationToken).ConfigureAwait(false);
        }

        foreach (var file in planned) pending[file.RelativePath] = new(file.Hash);
        // Every committed file is already authorized by the pending manifest.
        // If cancellation interrupts this final cleanup, a later run can safely finish it.
        await WriteAtomicallyAsync(manifestPath, SerializeManifest(pending), pendingHash, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RenPyNativePackageExportResult> ExportAsync(
        TranslationCache cache,
        string targetLanguage,
        string destination,
        bool overwrite = false,
        CancellationToken cancellationToken = default,
        string? creatorReport = null,
        string? gameExecutable = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        cancellationToken.ThrowIfCancellationRequested();
        var configured = cache.NativeStore ?? throw new InvalidOperationException("当前项目没有启用 Ren'Py 原生语言包。");
        return await ExportCoreAsync(configured,cache,null,targetLanguage,destination,overwrite,cancellationToken,creatorReport,gameExecutable).ConfigureAwait(false);
    }

    internal Task<RenPyNativePackageExportResult> ExportCreatorAsync(RenPyNativeTranslationStore store,
        IReadOnlyDictionary<string,string> exact,string destination,string report,CancellationToken token) =>
        ExportCoreAsync(store,null,exact,store.TargetLanguage,destination,false,token,report,null);

    private async Task<RenPyNativePackageExportResult> ExportCoreAsync(RenPyNativeTranslationStore configured,
        TranslationCache? cache,IReadOnlyDictionary<string,string>? exact,string targetLanguage,string destination,
        bool overwrite,CancellationToken cancellationToken,string? creatorReport,string? gameExecutable)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateTarget(configured, targetLanguage);
        var outputPath = Path.GetFullPath(destination);
        if (!string.Equals(Path.GetExtension(outputPath), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("独立语言包的目标文件必须为 ZIP。", nameof(destination));
        ValidatePath(outputPath);
        var outputDirectory = Path.GetDirectoryName(outputPath)!;
        if (!Directory.Exists(outputDirectory)) throw new DirectoryNotFoundException("请先选择存在的语言包保存目录。");
        var previousHash = await ReadHashAsync(outputPath, cancellationToken).ConfigureAwait(false);
        if (previousHash is not null && !overwrite) throw new IOException("目标 ZIP 已存在，请选择其他名称或明确确认替换。");

        var support = await GetSupportFilesAsync(configured, targetLanguage, cancellationToken).ConfigureAwait(false);
        var legalFiles = await GetLegalFilesAsync(cancellationToken).ConfigureAwait(false);
        var store = cache==null ? configured : await cache.SaveNativePackageAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("当前项目没有启用 Ren'Py 原生语言包。");
        ValidateTarget(store, targetLanguage);
        var snapshot = exact==null ? await store.GetStandaloneSnapshotAsync(cancellationToken).ConfigureAwait(false)
            : store.CreatorSnapshot(exact,cancellationToken);
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var nativePath = $"game/tl/{store.LanguageName}/live_translator/strings.rpy";
        if (snapshot.Files.Count > 1) throw new InvalidDataException("原生语言包包含未列入白名单的译文文件。");
        foreach (var file in snapshot.Files)
        {
            if (file.RelativePath != nativePath || file.Contents is null)
                throw new InvalidDataException("原生语言包包含未列入白名单的译文文件。");
            files.Add(file.RelativePath, file.Contents.ToArray());
        }
        foreach (var pair in support) files.Add(pair.Key, pair.Value);
        foreach (var pair in legalFiles) files.Add(pair.Key, pair.Value);
        var diagnostics = snapshot.Diagnostics;
        // Bind a library export to the original launcher without exporting any
        // machine path. Source-project and review exports need not have an EXE.
        string exe = "", digest = "";
        if (!string.IsNullOrEmpty(gameExecutable) && gameExecutable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            exe = Path.GetFileName(gameExecutable);
            if (exe.Any(char.IsControl) || exe.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("Invalid game executable name.");
            digest = await ReadHashAsync(gameExecutable, cancellationToken).ConfigureAwait(false)
                ?? throw new FileNotFoundException("Game executable missing.");
        }
        files.Add("TranslatorLAB-pack.txt", Utf8.GetBytes(FormattableString.Invariant(
            $"schema=1\nlanguage={store.LanguageName}\ntarget={targetLanguage}\ncount={diagnostics.RenderedStringCount}\nexe={exe}\nexeSha256={digest}\n")));
        var words = TranslatorLab.LanguagePackSetup.SetupText.For(targetLanguage);
        var readme = $"{DisplayName(targetLanguage)}   ·   {words[1]}\r\n\r\n" +
            $"1. {words[7]}\r\n2. {words[8]}\r\n3. {words[9]}\r\n{words[14]}\r\n{words[10]}\r\n\r\n" +
            BuildReadme(store.LanguageName, targetLanguage, diagnostics, exe);
        if (creatorReport != null)
            files.Add("TranslatorLAB-report.txt",Utf8.GetBytes(creatorReport));
        files.Add("game/zz_translatorlab_switch.rpy",Utf8.GetBytes(StandaloneSwitch));
        files.Add("game/zz_translatorlab_preferences.rpy",Utf8.GetBytes(RenPyStandalonePreferences.Script));
        files.Add("game/zz_translatorlab_interpolation.rpy", Utf8.GetBytes(RenPyStandaloneInterpolation.Script));
        if (snapshot.ScreenChoicesScript is { } choices)
            files.Add($"game/tl/{store.LanguageName}/live_translator/zz_translatorlab_supplement.rpy", Utf8.GetBytes(choices));
        files.Add("README.txt", Utf8.GetBytes(readme));
        files.Add("SHA256SUMS.txt", Utf8.GetBytes(string.Concat(files.Select(pair => Hash(pair.Value) + "  " + pair.Key + "\n"))));

        var temporary = Path.Combine(outputDirectory, ".en-cn-language-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            ValidatePath(temporary);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             81920, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8))
                {
                    foreach (var pair in files)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var entry = archive.CreateEntry(pair.Key, CompressionLevel.Optimal);
                        await using var entryStream = entry.Open();
                        await entryStream.WriteAsync(pair.Value, cancellationToken).ConfigureAwait(false);
                    }
                }
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            ValidatePath(temporary);
            ValidatePath(outputPath);
            if (await ReadHashAsync(outputPath, cancellationToken).ConfigureAwait(false) != previousHash)
                throw new IOException("目标 ZIP 在导出期间被其他程序修改，未覆盖。");
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, outputPath, overwrite: previousHash is not null && overwrite);
        }
        finally { DeleteTemporary(temporary); }
        return new(outputPath, diagnostics.RenderedStringCount, diagnostics.ConflictingSourceCount, files.Count)
            { SkippedEntries = diagnostics.SkippedEntryCount };
    }

    private async Task<Dictionary<string, byte[]>> GetSupportFilesAsync(
        RenPyNativeTranslationStore store, string targetLanguage, CancellationToken cancellationToken)
    {
        var languageName = store.LanguageName;
        cancellationToken.ThrowIfCancellationRequested();
        var directory = _supportResourcesDirectory is null
            ? PackagePaths.ResolveResourceDirectory("fonts") : Path.GetFullPath(_supportResourcesDirectory);
        ValidatePath(directory);
        var font = await ReadResourceAsync(Path.Combine(directory, FontName), 64 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        var license = await ReadResourceAsync(Path.Combine(directory, LicenseName), 256 * 1024, cancellationToken).ConfigureAwait(false);
        byte[]? latinFont = null;
        byte[]? latinLicense = null;
        if (File.Exists(Path.Combine(directory, "NotoSans-Regular.ttf")))
        {
            latinFont = await ReadResourceAsync(Path.Combine(directory, "NotoSans-Regular.ttf"), 8 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
            latinLicense = await ReadResourceAsync(Path.Combine(directory, "NotoSans-OFL.txt"), 128 * 1024, cancellationToken).ConfigureAwait(false);
        }
        var label = NativeDisplayName(targetLanguage);
        if (languageName.Contains("_from_", StringComparison.Ordinal))
            label += " · " + (store.SourceLanguage == "auto" ? "Auto" : DisplayName(store.SourceLanguage));
        var generated = RenPyLanguageSupport.GetFiles(languageName, label, font, license,
            store.ResolveSourceLayer()?.LanguageName, latinFont, latinLicense);
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "game/zz_live_translator_languages.rpy",
            $"game/zz_live_translator_language_{languageName}.rpy",
            $"game/tl/{languageName}/zz_live_translator_font.rpy",
            $"game/fonts/live_translator/{FontName}",
            $"game/fonts/live_translator/{LicenseName}",
        };
        if (latinFont is not null)
        {
            allowed.Add("game/fonts/live_translator/NotoSans-Regular.ttf");
            allowed.Add("game/fonts/live_translator/NotoSans-OFL.txt");
        }
        if (generated.Count != allowed.Count || !allowed.SetEquals(generated.Keys)
            || generated.Any(pair => pair.Value is null || pair.Value.Length == 0))
            throw new InvalidDataException("语言支持生成器返回了未列入白名单的文件。");
        var result = generated.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (store.ResolveSourceLayer() is { } layer)
            result.Add(RenPySourceLanguageFallback.RelativePath(languageName), RenPySourceLanguageFallback.Render(languageName, layer));
        return result;
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> GetLegalFilesAsync(CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (resource, path) in new[]
                 {
                     ("NativeLanguage.GPL-3.0.txt", "LANGUAGE-PACK-LICENSE.txt"),
                     ("NativeLanguage.NOTICE.txt", "LANGUAGE-PACK-NOTICE.txt"),
                     ("NativeLanguage.Setup.Install.exe", "Install.exe"),
                     ("NativeLanguage.Setup.PackInstaller.cs", "Installer-source/PackInstaller.cs"),
                     ("NativeLanguage.Setup.Program.cs", "Installer-source/Program.cs"),
                     ("NativeLanguage.Setup.SetupText.cs", "Installer-source/SetupText.cs"),
                     ("NativeLanguage.Setup.Build.proj", "Installer-source/Build.proj"),
                     ("NativeLanguage.Setup.app.manifest", "Installer-source/app.manifest"),
                 })
        {
            await using var stream = typeof(RenPyNativePackageService).Assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidDataException("独立语言包的源码许可证资源缺失，请重新安装完整软件包。");
            if (stream.Length <= 0 || stream.Length > 1024 * 1024)
                throw new InvalidDataException("独立语言包的源码许可证资源无效。");
            var contents = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(contents, cancellationToken).ConfigureAwait(false);
            files.Add(path, contents);
        }
        return files;
    }

    private static async Task<byte[]> ReadResourceAsync(string path, int maximumBytes, CancellationToken cancellationToken)
    {
        ValidatePath(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        if (stream.Length <= 0 || stream.Length > maximumBytes) throw new InvalidDataException("语言包字体或许可文件大小无效。");
        var contents = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(contents, cancellationToken).ConfigureAwait(false);
        return contents;
    }

    private static async Task<(SupportManifest Manifest, string? Hash)> ReadManifestAsync(string path, CancellationToken cancellationToken)
    {
        ValidatePath(path);
        var attributes = Attributes(path);
        if (attributes is null) return (new(1, Owner, new(StringComparer.Ordinal)), null);
        if ((attributes & FileAttributes.Directory) != 0) throw new IOException("语言包管理信息被同名目录占用。");
        var bytes = await ReadResourceAsync(path, MaximumManifestBytes, cancellationToken).ConfigureAwait(false);
        SupportManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<SupportManifest>(bytes, JsonOptions); }
        catch (JsonException error) { throw new InvalidDataException("语言包支持文件的管理信息无效，未覆盖现有文件。", error); }
        if (manifest is null || manifest.SchemaVersion != 1 || manifest.Owner != Owner || manifest.Files is null || manifest.Files.Count > 256
            || manifest.Files.Any(pair => !IsManagedSupportPath(pair.Key) || pair.Value is null
                || !IsHash(pair.Value.Sha256) || (pair.Value.PendingSha256 is not null && !IsHash(pair.Value.PendingSha256))))
            throw new InvalidDataException("语言包支持文件的管理信息无效，未覆盖现有文件。");
        return (manifest, Hash(bytes));
    }

    private static byte[] SerializeManifest(SortedDictionary<string, FileHashes> files) =>
        JsonSerializer.SerializeToUtf8Bytes(new SupportManifest(1, Owner, files), JsonOptions);

    private static bool IsManagedSupportPath(string path)
    {
        if (path is "game/zz_live_translator_languages.rpy"
            or "game/fonts/live_translator/NotoSansCJKsc-Regular.otf"
            or "game/fonts/live_translator/OFL.txt"
            or "game/fonts/live_translator/NotoSans-Regular.ttf"
            or "game/fonts/live_translator/NotoSans-OFL.txt") return true;
        const string registration = "game/zz_live_translator_language_";
        if (path.StartsWith(registration, StringComparison.Ordinal) && path.EndsWith(".rpy", StringComparison.Ordinal))
            return LanguageNamePattern.IsMatch(path[registration.Length..^4]);
        var parts = path.Split('/');
        return parts.Length == 4 && parts[0] == "game" && parts[1] == "tl"
            && LanguageNamePattern.IsMatch(parts[2]) && parts[3] is "zz_live_translator_font.rpy" or "zz_live_translator_source_fallback.rpy";
    }

    private static async Task WriteAtomicallyAsync(string path, byte[] contents, string? expectedHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePath(path);
        EnsureDirectory(Path.GetDirectoryName(path)!);
        if (await ReadHashAsync(path, cancellationToken).ConfigureAwait(false) != expectedHash)
            throw new IOException("语言支持文件在准备期间发生变化，未覆盖。");
        if (expectedHash == Hash(contents)) return;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ValidatePath(temporary);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             81920, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(contents, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            ValidatePath(path);
            ValidatePath(temporary);
            if (await ReadHashAsync(path, cancellationToken).ConfigureAwait(false) != expectedHash)
                throw new IOException("语言支持文件在准备期间发生变化，未覆盖。");
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: expectedHash is not null);
        }
        finally { DeleteTemporary(temporary); }
    }

    private static async Task<FileStream> AcquireWriterAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidatePath(path);
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 50) { await Task.Delay(100, cancellationToken).ConfigureAwait(false); }
        }
    }

    private static async Task<string?> ReadHashAsync(string path, CancellationToken cancellationToken)
    {
        ValidatePath(path);
        var attributes = Attributes(path);
        if (attributes is null) return null;
        if ((attributes & FileAttributes.Directory) != 0) throw new IOException("文件位置被同名目录占用。");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
    }

    private static string ResolveGamePath(string root, string relative)
    {
        if (!relative.StartsWith("game/", StringComparison.Ordinal)) throw new InvalidDataException("语言包路径缺少 game 前缀。");
        var parts = relative[5..].Split('/');
        if (parts.Length == 0 || parts.Any(part => part is "" or "." or ".." || part.IndexOfAny(['\\', ':']) >= 0
                || part.EndsWith(' ') || part.EndsWith('.')))
            throw new InvalidDataException("语言包路径超出允许的游戏目录。");
        var full = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("语言包路径超出允许的游戏目录。");
        ValidatePath(full);
        return full;
    }

    private static void EnsureDirectory(string path)
    {
        ValidatePath(path);
        if (Directory.Exists(path)) return;
        var parent = Path.GetDirectoryName(path);
        if (parent is not null) EnsureDirectory(parent);
        ValidatePath(path);
        Directory.CreateDirectory(path);
        ValidatePath(path);
    }

    private static void ValidatePath(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            var attributes = Attributes(current);
            if (attributes is not null && (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("语言包路径不能经过符号链接或重解析点。");
        }
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void DeleteTemporary(string path)
    {
        // Never follow a replaced parent junction while cleaning an interrupted write.
        ValidatePath(path);
        if (File.Exists(path)) File.Delete(path);
    }

    private static string Hash(byte[] contents) => Convert.ToHexString(SHA256.HashData(contents)).ToLowerInvariant();
    private static bool IsHash(string? value) => value is not null && HashPattern.IsMatch(value);

    private static void ValidateTarget(RenPyNativeTranslationStore store, string targetLanguage)
    {
        if (!string.Equals(store.TargetLanguage, targetLanguage, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("所选目标语言与当前原生语言包不一致。", nameof(targetLanguage));
    }

    private static string DisplayName(string language)
    {
        var code=HyLanguageCatalog.Normalize(language);
        if (code is null) return language;
        return UiPacks.Choices.FirstOrDefault(choice=>HyLanguageCatalog.Normalize(choice.Tag)==code).Label
            ?? HyLanguageCatalog.Find(code)?.EnglishName ?? code;
    }

    private static string NativeDisplayName(string language) => DisplayName(language) + (language.ToLowerInvariant() switch
    {
        "zh" or "zh-cn" or "zh-hans" => "（翻译器）",
        "zh-tw" or "zh-hk" or "zh-hant" => "（翻譯器）",
        _ => " (Live Translator)",
    });

    // Standalone exports only. Do not install an extra key binding into
    // the live translation session or change a game's default language.
    internal const string StandaloneSwitch = """
        # TranslatorLAB contributors. GPL-3.0-only. No game data is embedded.
        init 980 python in _lt_native_languages:
            def _translatorlab_cycle_language():
                installed = available()
                if not installed:
                    return
                current = _r.game.preferences.language
                if current not in installed:
                    _translatorlab_cycle_language.previous = current
                    target = installed[0]
                else:
                    index = installed.index(current) + 1
                    if index < _b.len(installed):
                        target = installed[index]
                    else:
                        target = _b.getattr(_translatorlab_cycle_language, "previous", None)
                        if target in managed_languages or target not in _api.known_languages():
                            target = None
                _api.run(_s.Language(target))

            def _translatorlab_bind_shortcut():
                keymap = _b.getattr(_api, "Keymap", None)
                underlay = _b.getattr(_r.config, "underlay", None)
                if keymap is None:
                    keymap = _b.getattr(_r.display.behavior, "Keymap", None)
                if not _b.callable(keymap) or not _b.hasattr(underlay, "append"):
                    return
                for existing in underlay:
                    keys = _b.getattr(existing, "keymap", None)
                    if _b.isinstance(keys, _b.dict) and "ctrl_shift_K_l" in keys:
                        return
                underlay.append(keymap(ctrl_shift_K_l=_translatorlab_cycle_language))

            try:
                _translatorlab_bind_shortcut()
            except (NameError, AttributeError, TypeError):
                # An incomplete installation or an older engine can still use its native menu.
                pass
        """;

    private static string BuildReadme(string languageName, string targetLanguage, RenPyNativeSaveDiagnostics diagnostics, string exe) => $"""
        TranslatorLAB · {DisplayName(targetLanguage)} · {exe}
        独立 Ren'Py 语言包 / Standalone Ren'Py language pack

        Windows 安装（仅安装可信来源的语言包，无需 TranslatorLAB 或联网）
        1. 完全退出游戏。右键 ZIP 选「全部解压」。请不要在压缩包内直接运行安装器。
        2. 在解压后的文件夹里双击 Install.exe。选择平时打开同版本游戏的 EXE。
        3. 核对游戏目录并点「安装语言包」。若提示文件冲突，请换用干净的游戏副本。
        4. 启动游戏，在「设置 → 语言」中选择「{DisplayName(targetLanguage)}」。找不到选项时，在主菜单按 Ctrl + Shift + L。
        在同一菜单选择原文，或重复按快捷键切换。图片按钮可能保留原文，请在设置页或对白中核对。
        未译、冲突或游戏未开放翻译的内容可能保留原文。请把整个 ZIP 发给收件人。

        Windows setup (trusted packs only, no TranslatorLAB or network needed)
        1. Exit the game. Right-click the ZIP and choose Extract All. Keep the extracted files together.
        2. Open Install.exe and select the EXE used to launch the same version of the game.
        3. Confirm the game folder and click Install. If files conflict, use a clean copy of the game.
        4. Launch the game and select {DisplayName(targetLanguage)} in Settings → Language. If unavailable, press Ctrl + Shift + L at the main menu.
        Use the same menu or repeat the shortcut to switch back. Check settings or dialogue as image buttons may stay unchanged.
        Missing translations may stay in the original language. Share the entire ZIP.

        手动安装 / Manual setup
        选中解压后的 game 文件夹里的内容，合并到原游戏的 game 目录。正确位置示例
        Merge the contents of the extracted game folder into the original game's game folder. Example
          <Game>/game/zz_translatorlab_switch.rpy
          <Game>/game/zz_translatorlab_preferences.rpy
          <Game>/game/zz_translatorlab_interpolation.rpy
          <Game>/game/tl/{languageName}/live_translator/strings.rpy
        不应出现 game/game。遇到同名文件请停止，不要替换现有文件。
        Avoid a nested game/game directory. Stop if asked to replace existing files.
        游戏作者可合并到同版本工程副本，检查翻译与字体无误后再构建。安装器本身无需放进 game。
        Developers can merge into a matching project copy, test language switching and fonts, then build.
        Installer source (GPL-3.0-only) is in Installer-source. Rebuild on Windows with dotnet msbuild Build.proj.

        Ctrl + Shift + L  ·  切换语言 / Switch language
        依次切换已安装的 TranslatorLAB 语言包，再返回本次切换前的游戏语言。若先前的语言已不可用，则返回游戏原文。
        Cycle through installed TranslatorLAB packs, then return to your previous game language or the original if unavailable.

        目标语言 / Target language: {DisplayName(targetLanguage)} ({targetLanguage})
        Ren'Py language identifier: {languageName}
        已导出译文 / Exported translated strings: {diagnostics.RenderedStringCount.ToString(CultureInfo.InvariantCulture)}
        同原文冲突未导出 / Conflicting sources left untranslated: {diagnostics.ConflictingSourceCount.ToString(CultureInfo.InvariantCulture)}
        其他不可导出记录 / Other omitted records: {diagnostics.SkippedEntryCount.ToString(CultureInfo.InvariantCulture)}

        只包含本次已发现且可安全导出的译文，不代表整个游戏已全部翻译。尚未翻译、存在冲突或未被游戏标记为可翻译的文本可能继续显示原文。
        如游戏采用单独的来源语言层，包内包含保留其对白的回退翻译块。未译内容沿用该来源语言。不会打包完整游戏、媒体资源、存档、账号、设置、日志、缓存 JSON 或 rpyc。字体及其 OFL 许可放在 game/fonts/live_translator 下。
        附带的语言支持源码使用 GPL-3.0-only；完整许可与声明见 LANGUAGE-PACK-LICENSE.txt 和 LANGUAGE-PACK-NOTICE.txt。该许可不改变原游戏或字体的许可。
        SHA256SUMS.txt 列出除校验文件自身外每个包内文件的 SHA256。

        This exports only discovered strings with safe, unambiguous translations. It is not a claim of full-game coverage. Missing, conflicting or non-translatable game text can remain in the original language.
        If the game uses a separate source-language layer, the package includes fallback translation blocks retaining its dialogue. Untranslated text uses that source language. No complete game, media assets, saves, accounts, settings, logs, cache JSON or compiled rpyc are included. The bundled font and its OFL license are under game/fonts/live_translator.
        Included language-support source uses GPL-3.0-only; see LANGUAGE-PACK-LICENSE.txt and LANGUAGE-PACK-NOTICE.txt. This does not change the original game's or font's license.
        SHA256SUMS.txt covers every entry except itself.
        """;
}
