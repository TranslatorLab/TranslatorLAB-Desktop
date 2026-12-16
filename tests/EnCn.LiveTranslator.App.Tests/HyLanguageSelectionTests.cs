using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class HyLanguageSelectionTests
{
    public static IEnumerable<object[]> TargetLanguages => HyLanguageCatalog.Languages
        .Where(language => language.GameTarget).Select(language => new object[] { language.Code });

    [Theory]
    [MemberData(nameof(TargetLanguages))]
    public void EveryOfferedTargetPassesPreflightAndIsSentToWorker(string target)
    {
        var settings = new AppSettings { SourceLanguage = "auto", TargetLanguage = target };
        OfflineTranslationProvider.ValidateSettings(settings, checkFiles: false);
        using var message = JsonDocument.Parse(JsonSerializer.Serialize(
            OfflineWorkerClient.CreateRequest("request", ["Hello."], settings, null)));
        Assert.Equal(target, message.RootElement.GetProperty("target_language").GetString());
        Assert.Equal("auto", message.RootElement.GetProperty("source_language").GetString());
        Assert.Equal("hy-mt2", settings.OfflineTranslationModel);
        Assert.Equal(JsonValueKind.Null, message.RootElement.GetProperty("prompt_profile").ValueKind);
    }

    [Theory]
    [InlineData("en-US", "en", "zh-Hant", "zh-TW")]
    [InlineData("ru_RU", "ru", "ja-JP", "ja")]
    [InlineData("zh-CN", "zh-CN", "en-GB", "en")]
    [InlineData("he-IL", "he", "zh-Hans", "zh-CN")]
    public void AliasesSelectCanonicalLanguageNamesWithoutLosingThePair(string source, string expectedSource,
        string target, string expectedTarget)
    {
        Assert.Equal(expectedSource, HyLanguageCatalog.Normalize(source, allowAuto: true));
        Assert.Equal(expectedTarget, HyLanguageCatalog.Normalize(target));
        using var message = JsonDocument.Parse(JsonSerializer.Serialize(OfflineWorkerClient.CreateRequest("1", ["Text"],
            new AppSettings { SourceLanguage = source, TargetLanguage = target }, [new()])));
        Assert.Equal(expectedSource, message.RootElement.GetProperty("source_language").GetString());
        Assert.Equal(expectedTarget, message.RootElement.GetProperty("target_language").GetString());
        Assert.Equal("game-context-v2", message.RootElement.GetProperty("prompt_profile").GetString());
    }

    [Theory]
    [InlineData("en", "en")]
    [InlineData("en", "auto")]
    [InlineData("en", "unsupported")]
    [InlineData("unsupported", "zh-CN")]
    [InlineData("en", "ar")]
    public void InvalidOrUnrenderableSelectionsFailBeforeLoadingTheModel(string source, string target)
    {
        var error = Assert.Throws<TranslationProviderException>(() => OfflineTranslationProvider.ValidateSettings(
            new AppSettings { SourceLanguage = source, TargetLanguage = target }, checkFiles: false));
        Assert.True(error.IsConfigurationError);
        Assert.True(UiStrings.Contains(error.Message));
    }

    [Theory]
    [InlineData("ar")]
    [InlineData("he")]
    [InlineData("uk")]
    [InlineData("pl")]
    public void ModelLanguagesOutsideTheBundledFontCanBeUsedAsSource(string source)
        => OfflineTranslationProvider.ValidateSettings(new AppSettings { SourceLanguage = source }, checkFiles: false);

    [Fact]
    public void ChineseSourceToEnglishIsInferredWhileTokensAndLineBreaksStayLocal()
    {
        const string original = " {b}你好，[player]！{/b}\r\n你好吗？ ";
        var protectedText = RenPyTextProtector.Protect(original);
        var plan = OfflineTextPlan.Create([new("1", "dialogue", protectedText.Text,
            ProtectedPlaceholderPrefix: protectedText.PlaceholderPrefix)], sourceLanguage: "zh-CN", targetLanguage: "en");
        Assert.Equal(["你好，", "你好吗？"], plan.Texts);
        var output = plan.Restore(["Hello,", "How are you?"])["1"];
        Assert.Equal(" {b}Hello,[player]！{/b}\r\nHow are you? ", RenPyTextProtector.Restore(output, protectedText));
    }

    [Fact]
    public void ExplicitChineseSourceAllowsScriptConversion()
    {
        var plan = OfflineTextPlan.Create([new("1", "dialogue", "这里有一辆车。")],
            sourceLanguage: "zh-CN", targetLanguage: "zh-TW");
        Assert.Equal("这里有一辆车。", Assert.Single(plan.Texts));
        Assert.Equal("這裡有一輛車。", plan.Restore(["這裡有一輛車。"]) ["1"]);
        Assert.False(NativeTextPolicy.IsAlreadyChinese("这里有一辆车。", "zh-TW", "zh-CN"));
        Assert.True(NativeTextPolicy.IsAlreadyChinese("已有中文", "zh-CN", "en"));
    }

    [Fact]
    public void RussianTargetIsNotRejectedAsUntranslatedChinese()
    {
        var plan = OfflineTextPlan.Create([new("1", "dialogue", "Тренировать ловкость")],
            sourceLanguage: "auto", targetLanguage: "ru");
        Assert.Equal("Тренировать ловкость", plan.Restore(["Тренировать ловкость"])["1"]);
    }

    [Fact]
    public void TargetLanguageHasItsOwnCacheIdentityAndNativePackage()
    {
        var source = "en";
        Assert.NotEqual(TranslationCache.Key(source, "zh-CN", "dialogue", "Hello."),
            TranslationCache.Key(source, "ru", "dialogue", "Hello."));
        var game = Path.Combine(Path.GetTempPath(), "hy-language-" + Guid.NewGuid().ToString("N"), "game");
        var chinese = new RenPyNativeTranslationStore(game, source, "zh-CN");
        var russian = new RenPyNativeTranslationStore(game, source, "ru");
        var fromRussian = new RenPyNativeTranslationStore(game, "ru", "zh-CN");
        Assert.NotEqual(chinese.ManagedDirectory, russian.ManagedDirectory);
        Assert.NotEqual(chinese.LanguageName, russian.LanguageName);
        Assert.NotEqual(chinese.ManagedDirectory, fromRussian.ManagedDirectory);
        Assert.NotEqual(chinese.LanguageName, fromRussian.LanguageName);
    }

    [Fact]
    public void EveryLanguageOptionHasLocalizedLabels()
    {
        Assert.All(HyLanguageCatalog.Languages, language => Assert.True(UiStrings.Contains(language.Label)));
        Assert.Equal(38, HyLanguageCatalog.Languages.Count);
        Assert.Equal(20, HyLanguageCatalog.Languages.Count(language => language.GameTarget));
    }

    [Fact]
    public void NativeSupportWhitelistsTheFallbackFontAndItsLicense()
    {
        var font = "OTTOsynthetic-cjk"u8.ToArray();
        var latinFont = new byte[] { 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        var license = "SIL OPEN FONT LICENSE"u8.ToArray();
        var files = RenPyLanguageSupport.GetFiles("live_translator_french", "French", font, license,
            latinFont: latinFont, latinLicense: license);
        Assert.Equal(7, files.Count);
        Assert.Equal(latinFont, files["game/fonts/live_translator/NotoSans-Regular.ttf"]);
        Assert.Contains("latin_font = \"fonts/live_translator/NotoSans-Regular.ttf\"",
            System.Text.Encoding.UTF8.GetString(files[RenPyLanguageSupport.MenuPath]));
        Assert.Throws<ArgumentException>(() => RenPyLanguageSupport.GetFiles("live_translator_french", "French",
            font, license, latinFont: latinFont, latinLicense: "unlicensed"u8.ToArray()));
    }
}
