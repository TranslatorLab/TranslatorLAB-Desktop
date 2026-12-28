using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class OfflineChapterTimeoutTests
{
    [Fact]
    public void ProviderTimeoutIsRetryableAndExportsOnlyTheNormalizedReason()
    {
        var error = OfflineTranslationProvider.Failure("private diagnostics", "TIMEOUT");
        Assert.True(error.IsTransient);
        Assert.Equal(TranslationProviderFailureKind.Timeout, error.FailureKind);
        var issue = new OfflineChapterFailure(6, 35, error.ErrorCode);
        Assert.Equal("TIMEOUT", issue.Code);
        Assert.Equal(issue, new OfflineChapterFailure(6, 35, "TIMEOUT"));
        var json = JsonSerializer.SerializeToElement(issue);
        Assert.Equal(3, json.EnumerateObject().Count());
        Assert.Equal("TIMEOUT", json.GetProperty("Code").GetString());
        Assert.DoesNotContain(error.Message, json.GetRawText());
    }

    [Theory]
    [InlineData("zh-Hans", "等待模型响应超时")]
    [InlineData("zh-Hant", "等待模型回應逾時")]
    [InlineData("en", "Timed out waiting for the model to respond")]
    public void ChapterDetailsShowTheTimeoutInEachBundledLanguage(string language, string expected)
    {
        var key = UiStrings.ChapterFailureReason("TIMEOUT");
        Assert.True(UiStrings.Contains(key));
        Assert.Equal(expected, UiStrings.Translate(key, language));
    }

    [Theory]
    [InlineData("TIMEOUT: private diagnostics")]
    [InlineData("OFFLINE_TIMEOUT\nprivate diagnostics")]
    [InlineData("OFFLINE_OFFLINE_TIMEOUT")]
    [InlineData("TIMEOUT_OTHER")]
    public void UnknownCodesRemainRedacted(string code)
    {
        var issue = new OfflineChapterFailure(0, 2, code);
        Assert.Equal("CHAPTER_FAILED", issue.Code);
        Assert.Equal("整章翻译未完成", UiStrings.ChapterFailureReason(issue.Code));
        Assert.DoesNotContain("TIMEOUT", JsonSerializer.Serialize(issue));
    }

    [Fact]
    public async Task TimeoutDoesNotBecomeAContentRejectionOnEitherWirePath()
    {
        Assert.Null(OfflineChapterFailure.WorkerReason("TIMEOUT"));
        bool rejected = false;
        var single = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            OfflineWorkerClient.ReadTranslationsAsync("id", 1, () => Task.FromResult(
                JsonSerializer.SerializeToDocument(new { id = "id", error = "TIMEOUT" })), null, default,
                chapterProgress:_ => { }, terminalRejection:() => rejected = true));
        Assert.False(rejected);
        Assert.True(single.IsTransient);
        var group = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            OfflineWorkerClient.ReadChaptersAsync("id", [2], () => Task.FromResult(JsonSerializer.SerializeToDocument(
                new { type = "chapter", id = "id", index = 0, error = "TIMEOUT" })),
                (_, _, _) => Assert.Fail("Unnegotiated worker code accepted."), default));
        Assert.Equal("OFFLINE_INVALID_RESPONSE", group.ErrorCode);
    }
}
