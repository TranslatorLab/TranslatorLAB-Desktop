using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class ProviderSettingsMigrationTests
{
    [Fact]
    public void DefaultsRequireOnlyHy()
    {
        var settings = new AppSettings();
        Assert.Equal("offline", settings.PrimaryTranslationEngine);
        Assert.Equal("hy-mt2", settings.OfflineTranslationModel);
        OfflineTranslationProvider.ValidateSettings(settings, false);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("microsoft")]
    [InlineData("google")]
    [InlineData("baidu")]
    [InlineData("gemini")]
    [InlineData("offline")]
    [InlineData("unknown")]
    public void LegacyProvidersAndOpusMigrateWithoutCloudFieldsOrCredentialReads(string provider)
    {
        using var directory = new MigrationDirectory();
        var path = Path.Combine(directory.Path,"settings.json");
        var credentials = Path.Combine(directory.Path,"microsoft-translator.bin");
        File.WriteAllText(credentials,"synthetic encrypted bytes that must remain untouched");
        var before = File.ReadAllBytes(credentials);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            settingsVersion=9, primaryTranslationEngine=provider, offlineTranslationModel="opus-en-zh",
            offlineTranslationDevice="cuda", gameExecutable=@"D:\Games\Example.exe",
            sourceLanguage="ru", targetLanguage="zh-CN", appearance="light", uiLanguage="zh-Hant",
            enableDlss5=false, useDlss5HardwareAcceleration=false, dlss5ToggleHotkey="Ctrl+Alt+F11",
            networkMode="proxy", proxyAddress="invalid old proxy", microsoftTranslatorEndpoint="invalid endpoint",
            microsoftTranslatorApiKey="synthetic-old-secret", googleApiKey="synthetic-google-secret",
            baiduAppId="old-id", enableCodexRefinement=true, refinementEngine="gemini", codexModel="retired-model",
        }));
        var store = new AppSettingsStore(path);
        var loaded = store.Load();
        Assert.Equal("offline",loaded.PrimaryTranslationEngine);
        Assert.Equal("hy-mt2",loaded.OfflineTranslationModel);
        Assert.Equal("cuda",loaded.OfflineTranslationDevice);
        Assert.Equal(@"D:\Games\Example.exe",loaded.GameExecutable);
        Assert.Equal("ru",loaded.SourceLanguage);
        Assert.Equal("zh-CN",loaded.TargetLanguage);
        Assert.Equal("light",loaded.Appearance);
        Assert.Equal("zh-Hant",loaded.UiLanguage);
        Assert.False(loaded.EnableDlss5); Assert.False(loaded.UseDlss5HardwareAcceleration);
        Assert.Equal("Ctrl+Alt+F11",loaded.Dlss5ToggleHotkey);
        store.Save(loaded);
        var json=File.ReadAllText(path);
        Assert.DoesNotContain("secret",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("proxy",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refinement",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("codex",json,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("baidu",json,StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before,File.ReadAllBytes(credentials));
        Assert.Equal(AppSettings.CurrentSettingsVersion,store.Load().SettingsVersion);
    }

    [Theory]
    [InlineData("cpu")]
    [InlineData("cuda")]
    [InlineData("auto")]
    public void SavingCannotPersistARetiredBackend(string device)
    {
        using var directory = new MigrationDirectory();
        var store=new AppSettingsStore(Path.Combine(directory.Path,"settings.json"));
        store.Save(new AppSettings { PrimaryTranslationEngine="google", OfflineTranslationModel="opus-en-zh", OfflineTranslationDevice=device });
        var loaded=store.Load();
        Assert.Equal("offline",loaded.PrimaryTranslationEngine); Assert.Equal("hy-mt2",loaded.OfflineTranslationModel);
        Assert.Equal(device,loaded.OfflineTranslationDevice);
    }

    [Theory]
    [InlineData("opus-en-zh")]
    [InlineData("unknown")]
    public void DirectWorkerCallsCannotSelectAnotherModel(string model)
    {
        var error=Assert.Throws<TranslationProviderException>(() => OfflineTranslationProvider.ValidateSettings(
            new AppSettings { OfflineTranslationModel=model }, false));
        Assert.Equal("OFFLINE_MODEL_INVALID",error.ErrorCode);
        Assert.True(error.IsConfigurationError);
    }

    [Fact]
    public void MissingHyFilesFailLocallyAndDoNotFindAnOnlineFallback()
    {
        using var directory=new MigrationDirectory();
        var error=Assert.Throws<TranslationProviderException>(() => OfflineTranslationProvider.ValidateSettings(
            new AppSettings(),true,directory.Path));
        Assert.Equal("OFFLINE_MISSING_FILES",error.ErrorCode);
        Assert.True(error.IsConfigurationError);
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public void RuntimePreflightAlsoMigratesOldInMemorySelections()
    {
        var settings=new AppSettings { PrimaryTranslationEngine="codex", OfflineTranslationModel="opus-en-zh" };
        try { TranslationRuntime.ValidateTranslationProviderPreflight(settings); }
        catch(TranslationProviderException exception) { Assert.Equal("OFFLINE_MISSING_FILES",exception.ErrorCode); }
        Assert.Equal("offline",settings.PrimaryTranslationEngine); Assert.Equal("hy-mt2",settings.OfflineTranslationModel);
    }

    [Fact]
    public void ProductionAssemblyContainsNoCloudProviderOrAccountImplementation()
    {
        var names=typeof(AppSettings).Assembly.GetTypes().Select(t=>t.Name).ToHashSet();
        foreach(var retired in new[] { "MicrosoftTranslatorProvider","GoogleCloudTranslationProvider","BaiduTranslationProvider",
            "GeminiTranslationProvider","CodexCliTranslator","CodexAppServerRunner","AzureTranslatorSetup",
            "MicrosoftAccountQuotaMonitor","OnlineProviderCredentialStore","ConcurrentDraftRefinementProvider" })
            Assert.DoesNotContain(retired,names);
        Assert.Contains("OfflineTranslationProvider",names);
    }

    private sealed class MigrationDirectory:IDisposable
    {
        public string Path {get;}=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"hy-only-"+Guid.NewGuid().ToString("N"));
        public MigrationDirectory()=>Directory.CreateDirectory(Path);
        public void Dispose()=>Directory.Delete(Path,true);
    }
}
