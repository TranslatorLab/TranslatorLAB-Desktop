using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class TargetLanguageValidationTests
{
    [Theory]
    [InlineData("Hello, traveler.", "안녕하세요 여행자님.", "zh-CN", "dialogue")]
    [InlineData("Hello, traveler.", "안녕하세요 여행자님.", "ja", "dialogue")]
    [InlineData("Hello, traveler.", "안녕하세요 여행자님.", "en", "dialogue")]
    [InlineData("네", " 네! ", "zh-CN", "dialogue")]
    [InlineData("응", "{i}응{/i}...", "fr", "menu")]
    [InlineData("네", "네", "de", "dialogue")]
    [InlineData("Long sentence", "你好，오늘은 날씨가 정말 좋습니다。", "zh-Hans", "dialogue")]
    [InlineData("[name] 정말 감사합니다.", "[name] 정말 감사합니다.", "ru", "dialogue")]
    public void RejectsObviousKoreanProseAndUntranslatedShortAnswers(string source, string translation, string target, string kind) =>
        Assert.True(TargetLanguageValidation.HasUnexpectedKoreanText(source, translation, target, kind));

    [Theory]
    [InlineData("Hello", "안녕하세요 여행자님.", "ko", "dialogue")]
    [InlineData("Hello", "안녕하세요 여행자님.", "ko-KR", "dialogue")]
    [InlineData("네", "是的。", "zh-CN", "dialogue")]
    [InlineData("Hello", "こんにちは。", "ja", "dialogue")]
    [InlineData("Hello", "Bonjour.", "fr", "dialogue")]
    [InlineData("박지민", "박지민", "zh-CN", "name")]
    [InlineData("Park Jimin", "박지민", "zh-CN", "name")]
    [InlineData("Park Jimin came.", "박지민来了。", "zh-CN", "dialogue")]
    [InlineData("Say 안녕하세요 politely.", "请礼貌地说“안녕하세요”。", "zh-CN", "dialogue")]
    [InlineData("Hello", "{font=한국어글꼴.otf}你好[name]{/font}", "zh-CN", "dialogue")]
    [InlineData("Hello", "你好 https://example.test/한국어문장", "zh-CN", "dialogue")]
    [InlineData("Hello", "__RPT_0000__ 123 — 🙂", "zh-CN", "dialogue")]
    public void PreservesSupportedTargetsNamesTermsAndNonProse(string source, string translation, string target, string kind) =>
        Assert.False(TargetLanguageValidation.HasUnexpectedKoreanText(source, translation, target, kind));

    [Theory]
    [InlineData("en", "안녕하세요 여행자님.", "ko")]
    [InlineData("en", "네", "ko")]
    [InlineData("en", "Hello, traveler.", "en")]
    [InlineData("en", "오늘은 Sunny Day입니다.", "auto")]
    [InlineData("en", "박지민 said hello.", "en")]
    [InlineData("en", "[한국어변수] Hello.", "en")]
    [InlineData("auto", "안녕하세요.", "auto")]
    [InlineData("ko-KR", "Hello.", "ko-KR")]
    [InlineData("en", "Тренировать ловкость", "auto")]
    [InlineData("en-US", "Train ловкость", "auto")]
    [InlineData("en", "Нет", "auto")]
    [InlineData("ru", "Тренировать ловкость", "ru")]
    [InlineData("auto", "Тренировать ловкость", "auto")]
    [InlineData("en", "{font=кириллица.ttf}Train [персонаж]{/font}", "en")]
    [InlineData("en", "Train https://example.test/ловкость", "en")]
    public void ResolvesSourcePerEntryWithoutChangingDeclaredEnglishPeers(string declared, string text, string expected) =>
        Assert.Equal(expected, TargetLanguageValidation.ResolveSourceLanguage(declared, text));

    [Fact]
    public void InvalidUtf16AndSupplementaryCharactersDoNotBreakValidation()
    {
        Assert.False(TargetLanguageValidation.HasUnexpectedKoreanText("Hello", "你好\uD800𠀀🙂", "zh-CN"));
        Assert.Equal("en", TargetLanguageValidation.ResolveSourceLanguage("en", "hello\uD800🙂"));
    }
}
