using System.Text.Json;
using System.Text.Json.Serialization;

namespace TranslatorLab.App;

internal sealed class AppSettings
{
    public const int CurrentSettingsVersion = 10;
    public const string OfflineTranslationEngine = "offline";
    public const string DefaultPrimaryTranslationEngine = OfflineTranslationEngine;
    public const string HyTranslationModel = "hy-mt3";
    internal static bool IsHyModel(string model) => model is HyTranslationModel or "hy-mt2";
    public int SettingsVersion { get; set; } = CurrentSettingsVersion;
    public string Appearance { get; set; } = "dark";
    public string UiLanguage { get; set; } = "system";
    public bool UiLanguageConfirmed { get; set; }
    public bool AutoCheckUpdates { get; set; } = true;
    [JsonIgnore] internal TranslatorLab.Adapters.ITextAdapter? SessionAdapter { get; set; }
    [JsonIgnore] public string ResolvedUiLanguage { get; set; } = string.Empty;
    public string GameExecutable { get; set; } = string.Empty;
    public string SourceLanguage { get; set; } = "en";
    public string TargetLanguage { get; set; } = "zh-CN";
    public string PrimaryTranslationEngine { get; set; } = DefaultPrimaryTranslationEngine;
    public string OfflineTranslationModel { get; set; } = HyTranslationModel;
    public string OfflineTranslationDevice { get; set; } = "auto";
    private volatile bool _sequentialTranslation = true;
    public bool SequentialTranslation
    {
        get => _sequentialTranslation;
        set => _sequentialTranslation = value;
    }
    public bool EnableDlss5 { get; set; }
    public bool UseDlss5HardwareAcceleration { get; set; } = true;
    public string Dlss5ToggleHotkey { get; set; } = "F10";
    // Only used by injected providers in isolated coordinator tests. HY uses
    // one coordinator lane and four native inference slots.
    [JsonIgnore] public int WorkerParallelism { get; set; } = 2;

    internal void UseHyTranslation()
    {
        SettingsVersion = CurrentSettingsVersion;
        PrimaryTranslationEngine = OfflineTranslationEngine;
        OfflineTranslationModel = HyTranslationModel;
    }
}

internal sealed class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
    public AppSettingsStore(string? settingsPath = null) => SettingsPath = settingsPath ?? TestUserDataProfile.DataFile("settings");
    public string SettingsPath { get; }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new();
            var json = File.ReadAllText(SettingsPath);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var settings = root.TryGetProperty("game_executable_path", out _)
                ? new AppSettings
                {
                    GameExecutable = ReadString(root, "game_executable_path"),
                    SourceLanguage = ReadString(root, "source_language", "en"),
                    TargetLanguage = ReadString(root, "target_language", "zh-CN"),
                }
                : JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new();
            Normalize(settings);
            return settings;
        }
        catch { return new(); }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Normalize(settings);
        var directory = Path.GetDirectoryName(SettingsPath)
            ?? throw new InvalidOperationException("配置路径没有父目录。");
        Directory.CreateDirectory(directory);
        var temporaryPath = SettingsPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporaryPath, SettingsPath, overwrite: true);
    }

    private static void Normalize(AppSettings settings)
    {
        // Retired provider, proxy and credential fields are not part of this
        // schema. They cannot select a backend, trigger login, or block HY.
        settings.UseHyTranslation();
        settings.SourceLanguage = HyLanguageCatalog.Normalize(settings.SourceLanguage, allowAuto: true) ?? settings.SourceLanguage;
        settings.TargetLanguage = HyLanguageCatalog.Normalize(settings.TargetLanguage) ?? settings.TargetLanguage;
        settings.Appearance = settings.Appearance?.ToLowerInvariant() switch
        {
            "light" => "light", "system" => "system", _ => "dark",
        };
        settings.OfflineTranslationDevice = settings.OfflineTranslationDevice?.ToLowerInvariant() switch
        {
            "cuda" => "cuda", "cpu" => "cpu", _ => "auto",
        };
    }
    private static string ReadString(JsonElement root, string name, string fallback = "") =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback : fallback;
}
