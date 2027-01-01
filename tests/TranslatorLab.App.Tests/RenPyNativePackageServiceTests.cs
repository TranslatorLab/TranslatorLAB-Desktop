using System.IO.Compression;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RenPyNativePackageServiceTests
{
    private const string FontPath = "fonts/live_translator/NotoSansCJKsc-Regular.otf";
    private const string MenuPath = "zz_live_translator_languages.rpy";
    private const string ManifestPath = "LiveTranslatorData/renpy-native-support.json";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrepareInstallsOnlyGeneratedSupportAndReusesIdenticalFiles(bool includeLatin)
    {
        using var fixture = new Fixture();
        if (includeLatin) fixture.AddLatinResources();
        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");
        var names = fixture.SupportFiles().ToArray();
        Assert.Equal(includeLatin ? 7 : 5, names.Length);
        var oldTime = new DateTime(2012, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        foreach (var name in names.Append(fixture.GameFile(ManifestPath))) File.SetLastWriteTimeUtc(name, oldTime);

        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");

        Assert.All(names.Append(fixture.GameFile(ManifestPath)), path => Assert.Equal(oldTime, File.GetLastWriteTimeUtc(path)));
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(fixture.GameFile(ManifestPath)));
        Assert.Equal(includeLatin ? 7 : 5, manifest.RootElement.GetProperty("files").EnumerateObject().Count());
        Assert.DoesNotContain(fixture.Root, File.ReadAllText(fixture.GameFile(ManifestPath)), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("NotoSans-Regular.ttf")]
    [InlineData("NotoSans-OFL.txt")]
    public async Task UnknownLatinFilePreventsPartialSupportInstallation(string name)
    {
        using var fixture = new Fixture();
        fixture.AddLatinResources();
        var relative = "fonts/live_translator/" + name;
        fixture.WriteGame(relative, "third party bytes");

        await Assert.ThrowsAsync<IOException>(() => fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN"));

        Assert.Equal("third party bytes", File.ReadAllText(fixture.GameFile(relative)));
        Assert.False(File.Exists(fixture.GameFile(MenuPath)));
        Assert.False(File.Exists(fixture.GameFile(FontPath)));
        Assert.False(File.Exists(fixture.GameFile(ManifestPath)));
    }

    [Fact]
    public async Task EveryTargetRegistersItsNativeLabelAndSharesOneShortcut()
    {
        using var fixture = new Fixture();
        var languages = new HashSet<string>();
        var tables = new HashSet<string>();
        foreach(var target in HyLanguageCatalog.Languages)
        {
            var source=target.Code=="en" ? "zh-CN" : "en";
            var store=new RenPyNativeTranslationStore(fixture.Game,source,target.Code,sourceLayerResolved:true);
            Assert.True(languages.Add(store.LanguageName));
            var output=Path.Combine(fixture.Root,target.Code+".zip");
            await fixture.Service.ExportCreatorAsync(store,new Dictionary<string,string>{
                ["Welcome, [name]!"]="Test "+target.Code+" [name]!"
            },output,"synthetic",default);
            var review=CreatorReview.Load(output,default);
            Assert.Equal(target.Code,review.Target);
            Assert.Equal("Test "+target.Code+" [name]!",Assert.Single(review.Rows).Value);
            using var archive=ZipFile.OpenRead(output);
            var targetName=UiPacks.Choices.Single(pair=>HyLanguageCatalog.Normalize(pair.Tag)==target.Code).Label;
            var instructions = Read(archive, "README.txt");
            Assert.Contains(targetName, instructions);
            var languageText = TranslatorLab.LanguagePackSetup.SetupText.For(target.Code);
            Assert.Equal(target.Code, languageText[0]);
            Assert.Equal(23, languageText.Length);
            Assert.All(languageText, word => Assert.False(string.IsNullOrWhiteSpace(word)));
            Assert.Contains("ZIP", languageText[7]);
            Assert.Contains("Install.exe", languageText[8]);
            Assert.Contains("Ctrl + Shift + L", languageText[9]);
            Assert.StartsWith(targetName + "   ·   " + languageText[1], instructions);
            Assert.Contains(languageText[9], instructions);
            Assert.NotNull(archive.GetEntry("Installer-source/SetupText.cs"));
            var script=Read(archive,"game/zz_live_translator_language_"+store.LanguageName+".rpy");
            Assert.Contains("managed_languages.add(\""+store.LanguageName+"\")",script);
            Assert.Contains(System.Text.Json.JsonSerializer.Serialize(targetName)[1..^1],script);
            Assert.Equal(RenPyNativePackageService.StandaloneSwitch,Read(archive,"game/zz_translatorlab_switch.rpy"));
            Assert.True(tables.Add(archive.Entries.Single(e=>e.Name=="strings.rpy").FullName));
        }
        Assert.Equal(38,languages.Count);
    }

    [Fact]
    public async Task OwnedLatinPendingUpgradeRecoversAndHumanEditsRemainProtected()
    {
        using var fixture = new Fixture();
        fixture.AddLatinResources();
        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");
        const string relative = "fonts/live_translator/NotoSans-Regular.ttf";
        var original = File.ReadAllBytes(fixture.GameFile(relative));
        var manifest = JsonNode.Parse(File.ReadAllText(fixture.GameFile(ManifestPath)))!;
        var record = manifest["files"]!["game/" + relative]!;
        record["sha256"] = new string('a', 64);
        record["pendingSha256"] = Hash(original);
        File.WriteAllText(fixture.GameFile(ManifestPath), manifest.ToJsonString());
        var updated = original.Concat(new byte[] { 1, 2, 3 }).ToArray();
        File.WriteAllBytes(Path.Combine(fixture.Resources, "NotoSans-Regular.ttf"), updated);

        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");

        Assert.Equal(updated, File.ReadAllBytes(fixture.GameFile(relative)));
        var recovered = JsonNode.Parse(File.ReadAllText(fixture.GameFile(ManifestPath)))!;
        Assert.Equal(Hash(updated), recovered["files"]!["game/" + relative]!["sha256"]!.GetValue<string>());
        Assert.Null(recovered["files"]!["game/" + relative]!["pendingSha256"]);
        fixture.WriteGame(relative, "human customized font");
        var before = File.ReadAllBytes(fixture.GameFile(ManifestPath));
        await Assert.ThrowsAsync<IOException>(() => fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN"));
        Assert.Equal("human customized font", File.ReadAllText(fixture.GameFile(relative)));
        Assert.Equal(before, File.ReadAllBytes(fixture.GameFile(ManifestPath)));
    }

    [Fact]
    public async Task UnknownSameNamedFileIsPreservedAndPreflightPreventsPartialSupportInstall()
    {
        using var fixture = new Fixture();
        fixture.WriteGame(MenuPath, "# third party menu\n");

        await Assert.ThrowsAsync<IOException>(() => fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN"));

        Assert.Equal("# third party menu\n", File.ReadAllText(fixture.GameFile(MenuPath)));
        Assert.False(File.Exists(fixture.GameFile(FontPath)));
        Assert.False(File.Exists(fixture.GameFile("zz_live_translator_language_live_translator_schinese.rpy")));
        Assert.False(File.Exists(fixture.GameFile(ManifestPath)));
    }

    [Fact]
    public async Task ByteIdenticalPreviouslyUnmanagedSupportIsAdoptedWithoutWritingIt()
    {
        using var fixture = new Fixture();
        var files = RenPyLanguageSupport.GetFiles(fixture.Store.LanguageName, "简体中文", fixture.Font, fixture.License);
        fixture.WriteGame(MenuPath, files["game/" + MenuPath]);
        var time = new DateTime(2014, 4, 4, 4, 4, 4, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(fixture.GameFile(MenuPath), time);

        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");

        Assert.Equal(time, File.GetLastWriteTimeUtc(fixture.GameFile(MenuPath)));
        Assert.True(File.Exists(fixture.GameFile(ManifestPath)));
    }

    [Fact]
    public async Task OwnedFontCanUpgradeWhileUntouchedMenuKeepsItsTimestamp()
    {
        using var fixture = new Fixture();
        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");
        var time = new DateTime(2013, 3, 3, 3, 3, 3, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(fixture.GameFile(MenuPath), time);
        var nextFont = fixture.Font.Concat(new byte[] { 12, 34, 56 }).ToArray();
        File.WriteAllBytes(Path.Combine(fixture.Resources, "NotoSansCJKsc-Regular.otf"), nextFont);

        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");

        Assert.Equal(nextFont, File.ReadAllBytes(fixture.GameFile(FontPath)));
        Assert.Equal(time, File.GetLastWriteTimeUtc(fixture.GameFile(MenuPath)));
        var manifest = JsonNode.Parse(File.ReadAllText(fixture.GameFile(ManifestPath)))!;
        Assert.Equal(Hash(nextFont), manifest["files"]!["game/" + FontPath]!["sha256"]!.GetValue<string>());
        Assert.Null(manifest["files"]!["game/" + FontPath]!["pendingSha256"]);
    }

    [Theory]
    [InlineData("1.4.11")]
    [InlineData("1.4.12")]
    public async Task OwnedReleasedMenuUpgradesAndCommitsNewOwnershipHash(string releasedVersion)
    {
        using var fixture = new Fixture();
        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");
        var legacyMenu = ReadLegacyMenu(releasedVersion);
        fixture.WriteOwnedMenu(legacyMenu);
        fixture.WriteProtectedOriginalFiles();
        fixture.WriteGame("tl/live_translator_schinese/live_translator/strings.rpy", "# existing native translations\n");
        var legacyCache = new TranslationCache(fixture.CachePath);
        legacyCache.Set("en", "zh-CN", "ui", "MONDAY", "星期一");
        await legacyCache.SaveAsync(CancellationToken.None);
        var unaffected = fixture.SupportFiles().Where(path => path != fixture.GameFile(MenuPath))
            .Append(fixture.CachePath)
            .ToDictionary(path => path, File.ReadAllBytes);
        var time = new DateTime(2015, 5, 5, 5, 5, 5, DateTimeKind.Utc);
        foreach (var path in unaffected.Keys) File.SetLastWriteTimeUtc(path, time);
        var expectedMenu = RenPyLanguageSupport.GetFiles(fixture.Store.LanguageName, "简体中文", fixture.Font, fixture.License)["game/" + MenuPath];
        // Fixed, complete released templates catch a generator regression even
        // when the installer's ownership machinery still functions normally.
        Assert.NotEqual(Hash(legacyMenu), Hash(expectedMenu));

        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");

        Assert.Equal(expectedMenu, File.ReadAllBytes(fixture.GameFile(MenuPath)));
        var manifest = JsonNode.Parse(File.ReadAllText(fixture.GameFile(ManifestPath)))!;
        Assert.Equal(Hash(expectedMenu), manifest["files"]!["game/" + MenuPath]!["sha256"]!.GetValue<string>());
        Assert.Null(manifest["files"]!["game/" + MenuPath]!["pendingSha256"]);
        foreach (var (path, bytes) in unaffected)
        {
            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Equal(time, File.GetLastWriteTimeUtc(path));
        }
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("1.4.11", false)]
    [InlineData("1.4.11", true)]
    [InlineData("1.4.12", false)]
    [InlineData("1.4.12", true)]
    public async Task OldMenuHeaderDoesNotAuthorizeAnUnmanagedOrHumanEditedFile(string releasedVersion, bool ownedBeforeHumanEdit)
    {
        using var fixture = new Fixture();
        var legacyMenu = ReadLegacyMenu(releasedVersion);
        if (ownedBeforeHumanEdit)
        {
            await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");
            fixture.WriteOwnedMenu(legacyMenu);
            fixture.WriteGame(MenuPath, Encoding.UTF8.GetString(legacyMenu) + "\n# local menu customization\n");
        }
        else fixture.WriteGame(MenuPath, legacyMenu);
        var before = Directory.GetFiles(fixture.Game, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes);
        // A pending font upgrade must not be applied before discovering the menu conflict.
        File.WriteAllBytes(Path.Combine(fixture.Resources, "NotoSansCJKsc-Regular.otf"),
            fixture.Font.Concat(new byte[] { 9, 8, 7 }).ToArray());

        await Assert.ThrowsAsync<IOException>(() => fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN"));

        foreach (var (path, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(path));
        if (!ownedBeforeHumanEdit)
        {
            Assert.False(File.Exists(fixture.GameFile(FontPath)));
            Assert.False(File.Exists(fixture.GameFile(ManifestPath)));
            Assert.False(File.Exists(fixture.GameFile("zz_live_translator_language_live_translator_schinese.rpy")));
        }
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("1.4.11")]
    [InlineData("1.4.12")]
    public async Task ExportAndOwnedMenuUpgradeUseTheSameCurrentTemplate(string releasedVersion)
    {
        using var fixture = new Fixture();
        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");
        var legacyMenu = ReadLegacyMenu(releasedVersion);
        fixture.WriteOwnedMenu(legacyMenu);
        fixture.WriteProtectedOriginalFiles();
        var legacyCache = new TranslationCache(fixture.CachePath);
        legacyCache.Set("en", "zh-CN", "ui", "MONDAY", "星期一");
        await legacyCache.SaveAsync(CancellationToken.None);
        var cache = new TranslationCache(fixture.CachePath, fixture.Store);
        cache.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        await cache.SaveNativePackageAsync(CancellationToken.None);
        var unaffected = fixture.SupportFiles().Where(path => path != fixture.GameFile(MenuPath))
            .Append(fixture.CachePath).ToDictionary(path => path, File.ReadAllBytes);
        var time = new DateTime(2016, 6, 6, 6, 6, 6, DateTimeKind.Utc);
        foreach (var path in unaffected.Keys) File.SetLastWriteTimeUtc(path, time);
        var output = Path.Combine(fixture.Root, "compatible-language.zip");

        // Export must regenerate support even before an existing installation is upgraded.
        await fixture.Service.ExportAsync(cache, "zh-CN", output);
        Assert.Equal(legacyMenu, File.ReadAllBytes(fixture.GameFile(MenuPath)));
        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");

        using var archive = ZipFile.OpenRead(output);
        using var stream = archive.GetEntry("game/" + MenuPath)!.Open();
        using var contents = new MemoryStream();
        await stream.CopyToAsync(contents);
        var exportedMenu = contents.ToArray();
        Assert.NotEqual(Hash(legacyMenu), Hash(exportedMenu));
        Assert.Equal(File.ReadAllBytes(fixture.GameFile(MenuPath)), exportedMenu);
        Assert.Equal(RenPyLanguageSupport.GetFiles(fixture.Store.LanguageName, "简体中文", fixture.Font, fixture.License)["game/" + MenuPath], exportedMenu);
        var exportedStrings = Read(archive, "game/tl/live_translator_schinese/live_translator/strings.rpy");
        Assert.Contains("new \"星期一\"", exportedStrings, StringComparison.Ordinal);
        Assert.Contains("new \"你好\"", exportedStrings, StringComparison.Ordinal);
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            || entry.FullName.Contains("/saves/", StringComparison.OrdinalIgnoreCase)
            || entry.FullName == "game/script.rpy" || entry.FullName == "game/scripts/status.rpy");
        foreach (var (path, bytes) in unaffected)
        {
            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Equal(time, File.GetLastWriteTimeUtc(path));
        }
    }

    [Fact]
    public async Task HumanEditedOwnedFileIsNeverOverwritten()
    {
        using var fixture = new Fixture();
        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");
        var manifestBefore = File.ReadAllBytes(fixture.GameFile(ManifestPath));
        fixture.WriteGame(MenuPath, "# user customized this menu\n");

        await Assert.ThrowsAsync<IOException>(() => fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN"));

        Assert.Equal("# user customized this menu\n", File.ReadAllText(fixture.GameFile(MenuPath)));
        Assert.Equal(manifestBefore, File.ReadAllBytes(fixture.GameFile(ManifestPath)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"schemaVersion\":1,\"owner\":\"someone-else\",\"files\":{}}")]
    [InlineData("{\"schemaVersion\":1,\"owner\":\"en-cn-live-translator.native-language-support\",\"files\":{\"game/../../outside.txt\":{\"sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}}}")]
    public async Task InvalidOrEscapingManifestIsPreserved(string contents)
    {
        using var fixture = new Fixture();
        fixture.WriteGame(ManifestPath, contents);

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN"));

        Assert.Equal(contents, File.ReadAllText(fixture.GameFile(ManifestPath)));
        Assert.False(File.Exists(fixture.GameFile(MenuPath)));
        Assert.False(File.Exists(fixture.GameFile(FontPath)));
    }

    [Fact]
    public async Task InterruptedUpgradePendingHashCanBeRecoveredWithoutDiscardingInstalledFile()
    {
        using var fixture = new Fixture();
        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");
        var manifest = JsonNode.Parse(File.ReadAllText(fixture.GameFile(ManifestPath)))!;
        var record = manifest["files"]!["game/" + FontPath]!;
        record["sha256"] = new string('a', 64);
        record["pendingSha256"] = Hash(fixture.Font);
        File.WriteAllText(fixture.GameFile(ManifestPath), manifest.ToJsonString());
        var nextFont = fixture.Font.Concat(new byte[] { 4, 5, 6 }).ToArray();
        File.WriteAllBytes(Path.Combine(fixture.Resources, "NotoSansCJKsc-Regular.otf"), nextFont);

        await fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN");

        Assert.Equal(nextFont, File.ReadAllBytes(fixture.GameFile(FontPath)));
        var recovered = JsonNode.Parse(File.ReadAllText(fixture.GameFile(ManifestPath)))!;
        Assert.Equal(Hash(nextFont), recovered["files"]!["game/" + FontPath]!["sha256"]!.GetValue<string>());
        Assert.Null(recovered["files"]!["game/" + FontPath]!["pendingSha256"]);
    }

    [Fact]
    public async Task TwoLanguagesShareSupportAndKeepBothRegistrationsUnderConcurrentPreparation()
    {
        using var fixture = new Fixture();
        var japanese = new RenPyNativeTranslationStore(fixture.Game, "en", "ja");
        var secondService = new RenPyNativePackageService(fixture.Resources);

        await Task.WhenAll(fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN"),
            secondService.PrepareSupportAsync(japanese, "ja"));

        Assert.True(File.Exists(fixture.GameFile("zz_live_translator_language_live_translator_schinese.rpy")));
        Assert.True(File.Exists(fixture.GameFile("zz_live_translator_language_live_translator_japanese.rpy")));
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(fixture.GameFile(ManifestPath)));
        Assert.Equal(7, manifest.RootElement.GetProperty("files").EnumerateObject().Count());
        Assert.Equal(fixture.Font, File.ReadAllBytes(fixture.GameFile(FontPath)));
    }

    [Fact]
    public async Task MissingFontFailsBeforeAnyGameDirectoryMutation()
    {
        using var fixture = new Fixture();
        File.Delete(Path.Combine(fixture.Resources, "NotoSansCJKsc-Regular.otf"));

        await Assert.ThrowsAsync<FileNotFoundException>(() => fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN"));

        Assert.Empty(Directory.GetFileSystemEntries(fixture.Game));
    }

    [Fact]
    public async Task PrecancelledSupportDoesNotCreateFilesOrLeaveTemporaryData()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN", cancellation.Token));

        Assert.Empty(Directory.GetFileSystemEntries(fixture.Game));
    }

    [Fact]
    public async Task ExportSeparatesScreenDisambiguationFromGlobalStrings()
    {
        using var fixture = new Fixture();
        var cache = new TranslationCache(fixture.CachePath, fixture.Store);
        cache.Set("en", "zh-CN", "dialogue", "story", "Next", "然后呢");
        cache.Set("en", "zh-CN", "ui", "slot", "Next", "下一步");
        cache.Set("en", "zh-CN", "dialogue", "story", "Hello", "你好");
        var output = Path.Combine(fixture.Root, "standalone.zip");
        var result = await fixture.Service.ExportAsync(cache, "zh-CN", output);
        Assert.Equal(1, result.ConflictingSources);
        using var archive = ZipFile.OpenRead(output);
        const string folder = "game/tl/live_translator_schinese/live_translator/";
        Assert.DoesNotContain("Next", Read(archive, folder + "strings.rpy"));
        var script = Read(archive, folder + "zz_translatorlab_supplement.rpy");
        Assert.Contains("_tl_screen_choices", script);
        Assert.Contains("Next", script);
        Assert.DoesNotContain("Hello", script);
    }

    [Fact]
    public async Task ExportPersistsNativeOnlyAndIncludesNoGameStateOrMetadata()
    {
        using var fixture = new Fixture();
        var legacy = new TranslationCache(fixture.CachePath);
        legacy.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        legacy.Set("en", "fr", "dialogue", "Only French", "Français uniquement");
        await legacy.SaveAsync(CancellationToken.None);
        var legacyBefore = File.ReadAllBytes(fixture.CachePath);
        var cache = new TranslationCache(fixture.CachePath, fixture.Store);
        cache.Publish("en", "zh-CN", "dialogue", "", "Draft", "草稿", TranslationResultQuality.MachineDraft, false);
        cache.Set("en", "zh-CN", "dialogue", "scene-a", "Ambiguous", "含义一");
        cache.Set("en", "zh-CN", "dialogue", "scene-b", "Ambiguous", "含义二");
        fixture.WriteGame("saves/persistent", "PRIVATE_SAVE");
        fixture.WriteGame("LiveTranslatorData/account.json", "PRIVATE_ACCOUNT");
        fixture.WriteGame("tl/third_party/strings.rpy", "THIRD_PARTY_SCRIPT");
        fixture.WriteGame("tl/live_translator_schinese/unrelated.rpyc", "COMPILED_SCRIPT");
        fixture.WriteGame(MenuPath, "# locally modified support must not be exported\n");
        var output = Path.Combine(fixture.Root, "可分享 语言包.zip");

        var result = await fixture.Service.ExportAsync(cache, "zh-CN", output);

        Assert.Equal(2, result.TranslatedStrings);
        Assert.Equal(1, result.ConflictingSources);
        Assert.Equal(20, result.FileCount);
        Assert.Equal(Path.GetFullPath(output), result.Path);
        Assert.Equal(legacyBefore, File.ReadAllBytes(fixture.CachePath));
        Assert.True(File.Exists(Path.Combine(fixture.Store.ManagedDirectory, "strings.rpy")));
        using var archive = ZipFile.OpenRead(output);
        Assert.Equal(20, archive.Entries.Count);
        Assert.NotNull(archive.GetEntry("Install.exe"));
        Assert.NotNull(archive.GetEntry("Installer-source/Build.proj"));
        Assert.Contains("Install.exe", Read(archive, "README.txt"));
        Assert.Equal(RenPyNativePackageService.StandaloneSwitch,Read(archive,"game/zz_translatorlab_switch.rpy"));
        Assert.Contains("Ctrl + Shift + L", Read(archive,"README.txt"));
        Assert.False(File.Exists(fixture.GameFile("zz_translatorlab_switch.rpy")));
        Assert.Equal(RenPyStandalonePreferences.Script, Read(archive, "game/zz_translatorlab_preferences.rpy"));
        Assert.False(File.Exists(fixture.GameFile("zz_translatorlab_preferences.rpy")));
        Assert.Equal(RenPyStandaloneInterpolation.Script, Read(archive, "game/zz_translatorlab_interpolation.rpy"));
        Assert.False(File.Exists(fixture.GameFile("zz_translatorlab_interpolation.rpy")));
        Assert.Contains("设置 → 语言", Read(archive, "README.txt"));
        Assert.Contains("Settings → Language", Read(archive, "README.txt"));
        Assert.Contains("GNU GENERAL PUBLIC LICENSE", Read(archive, "LANGUAGE-PACK-LICENSE.txt"), StringComparison.Ordinal);
        Assert.NotEmpty(Read(archive, "LANGUAGE-PACK-NOTICE.txt"));
        Assert.All(archive.Entries, entry => Assert.DoesNotContain("..", entry.FullName, StringComparison.Ordinal));
        var strings = Read(archive, "game/tl/live_translator_schinese/live_translator/strings.rpy");
        Assert.Contains("new \"你好\"", strings, StringComparison.Ordinal);
        Assert.Contains("new \"草稿\"", strings, StringComparison.Ordinal);
        Assert.DoesNotContain("Ambiguous", strings, StringComparison.Ordinal);
        Assert.DoesNotContain("Only French", strings, StringComparison.Ordinal);
        Assert.DoesNotContain("# lt-entry ", strings, StringComparison.Ordinal);
        Assert.Contains("Conflicting sources left untranslated: 1", Read(archive, "README.txt"), StringComparison.Ordinal);
        Assert.DoesNotContain("locally modified", Read(archive, "game/" + MenuPath), StringComparison.Ordinal);
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            || entry.FullName.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase)
            || entry.FullName.Contains("saves", StringComparison.OrdinalIgnoreCase)
            || entry.FullName.Contains("third_party", StringComparison.OrdinalIgnoreCase));
        foreach (var line in Read(archive, "SHA256SUMS.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line[66..];
            using var stream = archive.GetEntry(name)!.Open();
            Assert.Equal(line[..64], Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant());
        }
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ExistingExportRequiresExplicitOverwriteAndRemainsIntactOnRejection()
    {
        using var fixture = new Fixture();
        var output = Path.Combine(fixture.Root, "existing.zip");
        File.WriteAllText(output, "existing-user-file");
        var cache = new TranslationCache(fixture.CachePath, fixture.Store);
        cache.Set("en", "zh-CN", "dialogue", "Hello", "你好");

        await Assert.ThrowsAsync<IOException>(() => fixture.Service.ExportAsync(cache, "zh-CN", output));

        Assert.Equal("existing-user-file", File.ReadAllText(output));
        Assert.False(File.Exists(Path.Combine(fixture.Store.ManagedDirectory, "strings.rpy")));
        var result = await fixture.Service.ExportAsync(cache, "zh-CN", output, overwrite: true);
        Assert.Equal(1, result.TranslatedStrings);
        using var archive = ZipFile.OpenRead(output);
        Assert.NotNull(archive.GetEntry("README.txt"));
    }

    [Fact]
    public async Task ExportCancellationPreservesDestinationAndLeavesNoTemporaryFiles()
    {
        using var fixture = new Fixture();
        var output = Path.Combine(fixture.Root, "existing.zip");
        File.WriteAllText(output, "existing-user-file");
        var cache = new TranslationCache(fixture.CachePath, fixture.Store);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.ExportAsync(cache, "zh-CN", output, true, cancellation.Token));

        Assert.Equal("existing-user-file", File.ReadAllText(output));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task WrongTargetAndNonZipDestinationsFailBeforeNativePersistence()
    {
        using var fixture = new Fixture();
        var cache = new TranslationCache(fixture.CachePath, fixture.Store);

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.PrepareSupportAsync(fixture.Store, "ja"));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.ExportAsync(cache, "ja", Path.Combine(fixture.Root, "wrong.zip")));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.ExportAsync(cache, "zh-CN", Path.Combine(fixture.Root, "wrong.rpy")));

        Assert.Empty(Directory.GetFileSystemEntries(fixture.Game));
    }

    [Fact]
    public async Task NonNativeCacheCannotExport()
    {
        using var fixture = new Fixture();
        var cache = new TranslationCache(fixture.CachePath);

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ExportAsync(cache, "zh-CN", Path.Combine(fixture.Root, "no.zip")));

        Assert.False(File.Exists(Path.Combine(fixture.Root, "no.zip")));
    }

    [Fact]
    public async Task InstallationRejectsParentJunctionAndDoesNotWriteIntoItsTarget()
    {
        using var fixture = new Fixture();
        var outside = Path.Combine(fixture.Root, "outside-game");
        var junction = fixture.GameFile("tl");
        Directory.CreateDirectory(outside);
        await CreateJunctionAsync(junction, outside);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => fixture.Service.PrepareSupportAsync(fixture.Store, "zh-CN"));
            Assert.Empty(Directory.GetFileSystemEntries(outside));
            Assert.False(File.Exists(fixture.GameFile(MenuPath)));
        }
        finally { Directory.Delete(junction); }
    }

    [Fact]
    public async Task ExportRejectsParentJunctionBeforeNativeSave()
    {
        using var fixture = new Fixture();
        var outside = Path.Combine(fixture.Root, "outside-export");
        var junction = Path.Combine(fixture.Root, "export-link");
        Directory.CreateDirectory(outside);
        await CreateJunctionAsync(junction, outside);
        try
        {
            var cache = new TranslationCache(fixture.CachePath, fixture.Store);
            cache.Set("en", "zh-CN", "dialogue", "Hello", "你好");
            await Assert.ThrowsAsync<IOException>(() => fixture.Service.ExportAsync(cache, "zh-CN", Path.Combine(junction, "unsafe.zip")));
            Assert.Empty(Directory.GetFileSystemEntries(outside));
            Assert.False(File.Exists(Path.Combine(fixture.Store.ManagedDirectory, "strings.rpy")));
        }
        finally { Directory.Delete(junction); }
    }

    private static async Task CreateJunctionAsync(string path, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", path, target }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(timeout.Token);
        Assert.Equal(0, process.ExitCode);
        Assert.True((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0);
    }

    private static string Read(ZipArchive archive, string name)
    {
        using var stream = archive.GetEntry(name)!.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static byte[] ReadLegacyMenu(string version)
    {
        var expectedHash = version switch
        {
            "1.4.11" => "da96f912538b98e24a3fb668e3455ba9e597099bd1aef537d20391ec95740a41",
            "1.4.12" => "d545aaa34f3a9c01d6546a297b3a69cea49de5baf49b314b7432d2f77bdd1531",
            _ => throw new ArgumentOutOfRangeException(nameof(version)),
        };
        using var stream = typeof(RenPyNativePackageServiceTests).Assembly.GetManifestResourceStream("RenPyLanguageMenu.v" + version)!;
        Assert.NotNull(stream);
        using var contents = new MemoryStream();
        stream.CopyTo(contents);
        var bytes = contents.ToArray();
        Assert.Equal(expectedHash, Hash(bytes));
        return bytes;
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly string TemporaryRoot = Path.Combine(Path.GetTempPath(), "EnCnNativePackageServiceTests");
        public string Root { get; } = Path.Combine(TemporaryRoot, Guid.NewGuid().ToString("N"));
        public string Game => Path.Combine(Root, "game");
        public string Resources => Path.Combine(Root, "resources");
        public string CachePath => Path.Combine(Root, "translations.json");
        public byte[] Font { get; } = Encoding.ASCII.GetBytes("OTTO-synthetic-font-fixture");
        public byte[] License { get; } = Encoding.UTF8.GetBytes("SIL OPEN FONT LICENSE\nSynthetic test license fixture, not a real font distribution.\n");
        public RenPyNativeTranslationStore Store { get; }
        public RenPyNativePackageService Service { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Game);
            Directory.CreateDirectory(Resources);
            File.WriteAllBytes(Path.Combine(Resources, "NotoSansCJKsc-Regular.otf"), Font);
            File.WriteAllBytes(Path.Combine(Resources, "OFL.txt"), License);
            Store = new(Game, "en", "zh-CN");
            Service = new(Resources);
        }

        public string GameFile(string relative) => Path.Combine(Game, relative.Replace('/', Path.DirectorySeparatorChar));
        public void AddLatinResources()
        {
            File.WriteAllBytes(Path.Combine(Resources, "NotoSans-Regular.ttf"),
                new byte[] { 0, 1, 0, 0 }.Concat(Encoding.ASCII.GetBytes("synthetic-latin-font-fixture")).ToArray());
            File.WriteAllBytes(Path.Combine(Resources, "NotoSans-OFL.txt"), License);
        }
        public void WriteGame(string relative, string contents) => WriteGame(relative, Encoding.UTF8.GetBytes(contents));
        public void WriteGame(string relative, byte[] contents)
        {
            var path = GameFile(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, contents);
        }

        public void WriteOwnedMenu(byte[] contents)
        {
            WriteGame(MenuPath, contents);
            var manifest = JsonNode.Parse(File.ReadAllText(GameFile(ManifestPath)))!;
            manifest["files"]!["game/" + MenuPath]!["sha256"] = Hash(contents);
            File.WriteAllText(GameFile(ManifestPath), manifest.ToJsonString());
        }

        public void WriteProtectedOriginalFiles()
        {
            WriteGame("script.rpy", "label start:\n    return\n");
            WriteGame("scripts/status.rpy", "screen status:\n    text \"MONDAY\" font \"fonts/AgencyFB-Bold.ttf\"\n");
            WriteGame("saves/persistent", "SYNTHETIC_PRIVATE_SAVE_STATE");
            WriteGame("saves/slot01.save", "SYNTHETIC_PRIVATE_SLOT_STATE");
        }

        public IEnumerable<string> SupportFiles() => Directory.GetFiles(Game, "*", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "LiveTranslatorData" + Path.DirectorySeparatorChar, StringComparison.Ordinal));

        public void Dispose()
        {
            var full = Path.GetFullPath(Root);
            var intended = Path.GetFullPath(TemporaryRoot) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(intended, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected test cleanup path.");
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
    }
}
