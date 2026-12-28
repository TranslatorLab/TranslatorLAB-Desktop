namespace TranslatorLab.App.Tests;

public sealed class ChapterFailureReasonUiTests
{
    [Theory]
    [InlineData("CHAPTER_ROW_LIMIT", "单行译文异常长", "單行譯文異常長", "A translated line is unusually long")]
    [InlineData("CHAPTER_ROW_IDS", "译文中混入了行号", "譯文中混入了行號", "Line numbers appeared in the translation")]
    [InlineData("CHAPTER_SHIFT", "译文疑似跨行错位", "譯文疑似跨行錯位", "Some translations may have shifted to the wrong lines")]
    [InlineData("CHAPTER_REPEAT", "译文中整段内容异常重复", "譯文中整段內容異常重複", "The translation repeats an entire passage")]
    [InlineData("CHAPTER_COPY", "译文整段照抄了原文", "譯文整段照抄了原文", "An entire passage was copied without translation")]
    [InlineData("CHAPTER_NOTE", "译文中混入了模型提示词", "譯文中混入了模型提示詞", "The model prompt appeared in the translation")]
    [InlineData("CHAPTER_OUTPUT_REJECTED", "译文未通过校验", "譯文未通過驗證", "Translation validation failed")]
    [InlineData(@"CHAPTER_NOTE C:\private\example.txt", "整章翻译未完成", "整章翻譯未完成", "Chapter translation did not finish")]
    public void UsesOnlyBundledTextForEachReason(string code, string simplified, string traditional, string english)
    {
        var key = UiStrings.ChapterFailureReason(code);
        Assert.True(UiStrings.Contains(key));
        Assert.Equal(simplified, UiStrings.Translate(key, "zh-Hans"));
        Assert.Equal(traditional, UiStrings.Translate(key, "zh-Hant"));
        Assert.Equal(english, UiStrings.Translate(key, "en"));
    }
}
