using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class SingleChapterActivityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RequestOptsIntoGenerationWithoutBreakingErrorNegotiation(bool reuse)
    {
        var request = JsonSerializer.SerializeToElement(OfflineWorkerClient.CreateChapterRequest(
            "work", ["First", "Second"], new(), "", reuse ? [0] : null));
        Assert.True(request.TryGetProperty("report_generation", out var enabled) && enabled.GetBoolean());
        Assert.Equal("report_chapter_errors", request.EnumerateObject().Last().Name);
    }

    private static JsonDocument Delta(int seq) =>
        JsonSerializer.SerializeToDocument(new { type = "generation", id = "work", seq });

    [Fact]
    public async Task ALongRetryRenewsWhileDecodingBelowTheFirstPass()
    {
        // At 87% the first pass stopped. The second pass needs over 30
        // minutes to catch up, without advancing the published row count.
        int[] minutes = [25, 35, 46, 57, 70, 82, 91];
        var visible = new List<int>();
        var frames = new Queue<JsonDocument>();
        frames.Enqueue(JsonSerializer.SerializeToDocument(new { id = "work", type = "progress", done = 416 }));
        for (int seq = 1; seq <= 4; seq++) frames.Enqueue(Delta(seq));
        frames.Enqueue(JsonSerializer.SerializeToDocument(new { id = "work", type = "progress", done = 421 }));
        frames.Enqueue(JsonSerializer.SerializeToDocument(new { id = "work", texts = Enumerable.Repeat("完成", 478) }));
        int i = -1, deadline = 30, signals = 0;
        Task<JsonDocument> Read()
        {
            Assert.True(minutes[++i] < deadline);
            return Task.FromResult(frames.Dequeue());
        }
        var result = await OfflineWorkerClient.ReadTranslationsAsync("work", 478, Read, null, default, visible.Add,
            renewChapter: span =>
            {
                Assert.Equal(TimeSpan.FromMinutes(30), span);
                deadline = minutes[i] + 30;
            }, generated: () => signals++);
        Assert.Equal(4, signals);
        Assert.Equal([416, 421], visible);
        Assert.Equal(478, result.Count);
        Assert.Empty(frames);
    }

    [Theory]
    [InlineData("""{"type":"generation","id":8,"seq":1}""")]
    [InlineData("""{"type":false,"id":"work","seq":1}""")]
    [InlineData("""{"type":"progress","id":"work","done":"1"}""")]
    [InlineData("""[{"type":"generation","id":"work","seq":1}]""")]
    [InlineData("""{"type":"generation","id":"work","seq":0}""")]
    [InlineData("""{"type":"generation","id":"work","seq":-1}""")]
    [InlineData("""{"type":"generation","id":"work","seq":2}""")]
    [InlineData("""{"type":"generation","id":"other","seq":1}""")]
    [InlineData("""{"type":"generation","id":"work","seq":"1"}""")]
    [InlineData("""{"type":"generation","id":"work","seq":1.0}""")]
    [InlineData("""{"type":"generation","id":"work","seq":1,"index":0}""")]
    [InlineData("""{"type":"generation","id":"work","seq":1,"texts":["word"]}""")]
    [InlineData("""{"type":"generation","id":"work","seq":1,"seq":1}""")]
    [InlineData("""{"type":"generation","id":"work"}""")]
    public async Task InvalidSignalsNeverCountAsWork(string frame)
    {
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadTranslationsAsync(
            "work", 1, () => Task.FromResult(JsonDocument.Parse(frame)), null, default, _ => Assert.Fail(),
            renewChapter: _ => Assert.Fail(), generated: () => Assert.Fail()));
    }

    [Fact]
    public async Task DuplicateOrUnexpectedActivityCannotRenew()
    {
        int renewals = 0, signals = 0;
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadTranslationsAsync(
            "work", 1, () => Task.FromResult(Delta(1)), null, default, _ => Assert.Fail(),
            renewChapter: _ => renewals++, generated: () => signals++));
        Assert.Equal((1, 1), (renewals, signals));
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadTranslationsAsync(
            "work", 1, () => Task.FromResult(Delta(1)), null, default, _ => Assert.Fail(),
            renewChapter: _ => Assert.Fail()));
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadTranslationsAsync(
            "work", 1, () => Task.FromResult(Delta(1)), null, default, generated: () => Assert.Fail()));
    }

    [Fact]
    public async Task PartialItemResponsesCannotExtendAChapter()
    {
        var frames = new Queue<JsonDocument>();
        frames.Enqueue(JsonSerializer.SerializeToDocument(new { id = "work", type = "item", index = 0, text = "甲" }));
        frames.Enqueue(Delta(1));
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadTranslationsAsync(
            "work", 2, () => Task.FromResult(frames.Dequeue()), null, default, _ => Assert.Fail(),
            renewChapter: _ => Assert.Fail(), generated: () => Assert.Fail()));
        Assert.Empty(frames);
    }

    [Fact]
    public async Task CancelledGenerationDrainsWithoutTouchingTheDeadline()
    {
        using var stop = new CancellationTokenSource();
        var frames = new Queue<JsonDocument>();
        frames.Enqueue(Delta(1));
        frames.Enqueue(Delta(2));
        frames.Enqueue(JsonSerializer.SerializeToDocument(new { id = "work", cancelled = true }));
        int renewals = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OfflineWorkerClient.ReadTranslationsAsync(
            "work", 2, () => Task.FromResult(frames.Dequeue()), null, stop.Token, _ => Assert.Fail(),
            renewChapter: _ => renewals++, generated: stop.Cancel));
        Assert.Equal(1, renewals);
        Assert.Empty(frames);
    }
}
