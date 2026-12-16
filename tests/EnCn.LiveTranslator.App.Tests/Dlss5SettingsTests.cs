using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class Dlss5SettingsTests
{
    [Fact]
    public void NewAndLegacySettingsEnableDlss5ByDefault()
    {
        using var directory = new TestDirectory();
        var store = new AppSettingsStore(directory.Path);
        Assert.True(new AppSettings().EnableDlss5);
        Assert.Equal("F10", new AppSettings().Dlss5ToggleHotkey);
        Assert.True(store.Load().EnableDlss5);

        File.WriteAllText(directory.Path, """
            { "settingsVersion": 7, "primaryTranslationEngine": "google",
              "refinementEngine": "gemini", "geminiModel": "user-model" }
            """);
        var settings = store.Load();
        Assert.True(settings.EnableDlss5);
        Assert.Equal("F10", settings.Dlss5ToggleHotkey);
        Assert.Equal("offline", settings.PrimaryTranslationEngine);


        File.WriteAllText(directory.Path, """
            { "game_executable_path": "D:\\Games\\Legacy.exe", "source_language": "ja" }
            """);
        var legacy = store.Load();
        Assert.True(legacy.EnableDlss5);
        Assert.Equal("F10", legacy.Dlss5ToggleHotkey);
        Assert.Equal(@"D:\Games\Legacy.exe", legacy.GameExecutable);
        Assert.Equal("ja", legacy.SourceLanguage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitPreferenceRoundTripsWithoutChangingOtherSettingsOrPersistingSecrets(bool enabled)
    {
        using var directory = new TestDirectory();
        var store = new AppSettingsStore(directory.Path);
        var settings = new AppSettings
        {
            EnableDlss5 = enabled,
            GameExecutable = @"D:\Games\Current.exe",
            SourceLanguage = "ja",
            TargetLanguage = "zh-CN",
            PrimaryTranslationEngine = "google",

            Appearance = "light",
            UiLanguage = "zh-Hant",

        };
        store.Save(settings);
        var loaded = store.Load();
        Assert.Equal(enabled, loaded.EnableDlss5);
        Assert.Equal(settings.GameExecutable, loaded.GameExecutable);
        Assert.Equal(settings.SourceLanguage, loaded.SourceLanguage);
        Assert.Equal(settings.TargetLanguage, loaded.TargetLanguage);
        Assert.Equal(settings.PrimaryTranslationEngine, loaded.PrimaryTranslationEngine);

        Assert.Equal(settings.Appearance, loaded.Appearance);
        Assert.Equal(settings.UiLanguage, loaded.UiLanguage);


        using var json = JsonDocument.Parse(File.ReadAllText(directory.Path));
        Assert.Equal(enabled, json.RootElement.GetProperty("enableDlss5").GetBoolean());
        Assert.DoesNotContain(json.RootElement.EnumerateObject(),
            field => field.Name.Contains("apikey", StringComparison.OrdinalIgnoreCase));
        store.Save(loaded);
        Assert.Equal(enabled, store.Load().EnableDlss5);
    }

    [Theory]
    [InlineData("Ctrl+Alt+F11")]
    [InlineData("Shift + F9")]
    [InlineData("")]
    [InlineData("user-selected-value")]
    public void HotkeyRoundTripsExactlyWithoutSilentlyChangingUserSelection(string hotkey)
    {
        using var directory = new TestDirectory();
        var store = new AppSettingsStore(directory.Path);
        store.Save(new AppSettings { Dlss5ToggleHotkey = hotkey, EnableDlss5 = false });
        var loaded = store.Load();
        Assert.Equal(hotkey, loaded.Dlss5ToggleHotkey);
        Assert.False(loaded.EnableDlss5);
        using var json = JsonDocument.Parse(File.ReadAllText(directory.Path));
        Assert.Equal(hotkey, json.RootElement.GetProperty("dlss5ToggleHotkey").GetString());
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "dlss5-settings-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(_directory, "settings.json");
        public TestDirectory() => Directory.CreateDirectory(_directory);
        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
