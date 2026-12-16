using System.Text.Json;
using EnCn.LiveTranslator.App;
using EnCn.LiveTranslator.BrowserHost;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class BrowserMultilingualRegressionTests
{
    [Fact]
    public void MissingLanguageFieldsKeepLegacyDefaults()
    {
        var options = JsonSerializer.Deserialize<BrowserOptions>("{\"model\":\"hy-mt2\",\"device\":\"cpu\"}", NativeProtocol.Json)!;
        Assert.Equal("auto", options.SourceLanguage);
        Assert.Equal("zh-CN", options.TargetLanguage);
        options.Validate();
    }

    public static IEnumerable<object[]> Targets => HyLanguageCatalog.Languages.Where(language => language.GameTarget)
        .Select(language => new object[] { language.Code });
    public static IEnumerable<object[]> Sources => HyLanguageCatalog.Languages
        .Select(language => new object[] { language.Code });

    [Theory]
    [MemberData(nameof(Targets))]
    public void AllTwentyTargetsReachWorkerSettingsAndNativeJson(string target)
    {
        var options = JsonSerializer.Deserialize<BrowserOptions>(
            JsonSerializer.Serialize(new { sourceLanguage = "auto", targetLanguage = target, device = "cpu" }), NativeProtocol.Json)!;
        var settings = OfflineBrowserBackend.CreateSettings(options);
        Assert.Equal("auto", settings.SourceLanguage);
        Assert.Equal(target, settings.TargetLanguage);
        Assert.Equal("cpu", settings.OfflineTranslationDevice);
        Assert.Equal("hy-mt2", settings.OfflineTranslationModel);
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void AllThirtyEightExplicitSourcesAreAccepted(string source)
    {
        var target = source == "en" ? "ja" : "en";
        var settings = OfflineBrowserBackend.CreateSettings(new(SourceLanguage: source, TargetLanguage: target));
        Assert.Equal(source, settings.SourceLanguage);
        Assert.Equal(target, settings.TargetLanguage);
    }

    [Theory]
    [InlineData("zh-CN", "en", "打开大门", "Open the gate")]
    [InlineData("ja", "en", "名前", "Name")]
    [InlineData("ja-JP", "zh-CN", "無料", "免费")]
    [InlineData("zh-CN", "zh-TW", "打开大门", "打開大門")]
    [InlineData("en", "ru", "Train agility", "Тренировать ловкость")]
    public void SourceAndTargetControlActualFragmentPlanningAndValidation(string source, string target, string text, string translated)
    {
        var partials = new List<BrowserText>();
        var batch = new BrowserTextBatch([new("1", text)], new(SourceLanguage: source, TargetLanguage: target), partials.Add);
        Assert.Equal(text, Assert.Single(batch.Texts));
        batch.Accept(0, translated);
        var result = batch.Finish([translated]);
        Assert.Empty(result.Failures);
        Assert.Equal(translated, result.Items["1"]);
        Assert.Equal(translated, Assert.Single(partials).Text);
    }

    [Fact]
    public void AutoChineseBypassRemainsLiteralButExplicitJapaneseInfers()
    {
        var automatic = new BrowserTextBatch([new("1", "名前")], new(), _ => {});
        Assert.Empty(automatic.Texts);
        Assert.Equal("名前", automatic.Finish([]).Items["1"]);
        var declared = new BrowserTextBatch([new("1", "名前")], new(SourceLanguage: "ja"), _ => {});
        Assert.Equal("名前", Assert.Single(declared.Texts));
    }

    [Theory]
    [InlineData("invalid", "en")]
    [InlineData("en", "ar")]
    [InlineData("auto", "auto")]
    [InlineData("en-US", "en")]
    [InlineData("zh-Hans", "zh-CN")]
    public void InvalidOrIdenticalLanguagePairIsRejectedBeforeBackendAdmission(string source, string target)
    {
        Assert.Throws<InvalidDataException>(() => BrowserTranslationSession.ValidateRequest("test", [new("1", "Hello")],
            new(SourceLanguage: source, TargetLanguage: target)));
    }

    [Fact]
    public void LanguageAliasesAreCanonicalForWorker()
    {
        var settings = OfflineBrowserBackend.CreateSettings(new(SourceLanguage: "JA_jp", TargetLanguage: "zh-Hant"));
        Assert.Equal("ja", settings.SourceLanguage);
        Assert.Equal("zh-TW", settings.TargetLanguage);
    }
}
