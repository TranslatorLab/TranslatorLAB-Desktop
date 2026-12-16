using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.BrowserHost;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class BrowserTranslationSessionTests
{
    private sealed class FakeBackend : IBrowserBackend
    {
        public string Device => "NVIDIA GPU";
        public int Calls, Disposals;
        public bool Wait, Fail, LiteralOnly;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<BrowserBatchResult> TranslateAsync(IReadOnlyList<BrowserText> items,
            BrowserOptions options, Action ready, Action<BrowserText> completed, CancellationToken token)
        {
            Calls++; if (!LiteralOnly) ready(); Started.TrySetResult();
            if (Wait) await Task.Delay(Timeout.Infinite, token);
            if (Fail) throw new IOException("private path and page contents must not leak");
            var result = items.ToDictionary(i => i.Id, i => "译文：" + i.Text);
            foreach (var item in result) completed(new(item.Key, item.Value));
            return new(result, []);
        }
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }
    private static BrowserText[] Items => [new("1", "How are you?"), new("2", "Hello")];

    [Fact]
    public async Task AlreadyChineseWithoutInferenceDoesNotClaimModelResidency()
    {
        var backend = new FakeBackend { LiteralOnly = true };
        await using var session = new BrowserTranslationSession(() => backend);
        await session.TranslateAsync("literal", [new("1", "这里已经是中文 Hello")], new(), _ => {}, default);
        Assert.Equal("unloaded", session.Status.State);
        Assert.Equal("", session.Status.Device);
        Assert.Equal(1, backend.Disposals);
    }

    [Fact]
    public async Task StatusIsLazyAndPollingDoesNotRenewIdleDeadline()
    {
        var now = DateTimeOffset.UtcNow;
        var made = 0; var backend = new FakeBackend();
        await using var session = new BrowserTranslationSession(() => { made++; return backend; }, () => now);
        Assert.Equal("unloaded", session.Status.State);
        await session.CheckIdleAsync(); Assert.Equal(0, made);
        var partials = new List<BrowserText>();
        var result = await session.TranslateAsync("a", Items, new(), partials.Add, default);
        Assert.Equal(2, result.Items.Count); Assert.Equal(2, partials.Count);
        Assert.Equal("NVIDIA GPU", session.Status.Device);
        now += TimeSpan.FromSeconds(59);
        Assert.Equal(1, session.Status.IdleSecondsRemaining);
        await session.CheckIdleAsync(); Assert.Equal(0, backend.Disposals);
        now += TimeSpan.FromSeconds(1);
        await session.CheckIdleAsync(); Assert.Equal(1, backend.Disposals);
        Assert.Equal("unloaded", session.Status.State);
    }

    [Fact]
    public async Task ConsecutivePagesReuseHyWorkerButDeviceChangeDisposesOldOne()
    {
        var backends = new List<FakeBackend>();
        await using var session = new BrowserTranslationSession(() => { var b = new FakeBackend(); backends.Add(b); return b; });
        await session.TranslateAsync("a", Items, new("hy-mt2", "cpu"), _ => {}, default);
        await session.TranslateAsync("b", Items, new("hy-mt2", "cpu"), _ => {}, default);
        Assert.Single(backends); Assert.Equal(2, backends[0].Calls);
        await session.TranslateAsync("c", Items, new("hy-mt2", "cuda"), _ => {}, default);
        Assert.Equal(2, backends.Count); Assert.Equal(1, backends[0].Disposals);
    }

    [Fact]
    public async Task StopCancelsActiveAndQueuedWorkAndOnlyDisposesOwnedBackend()
    {
        var backend = new FakeBackend { Wait = true };
        var unrelated = new FakeBackend();
        await using var session = new BrowserTranslationSession(() => backend);
        var a = session.TranslateAsync("a", Items, new(), _ => throw new Exception("late result"), default);
        await backend.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var b = session.TranslateAsync("b", Items, new(), _ => {}, default);
        await session.UnloadAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
        Assert.Equal(1, backend.Calls); Assert.Equal(1, backend.Disposals); Assert.Equal(0, unrelated.Disposals);
        Assert.Equal("unloaded", session.Status.State);
        Assert.Equal(0, session.Status.Pending);
    }

    [Fact]
    public async Task HiddenTabCancellationAllowsNextDocumentToStartFresh()
    {
        var first = new FakeBackend { Wait = true }; var second = new FakeBackend(); var made = 0;
        await using var session = new BrowserTranslationSession(() => ++made == 1 ? first : second);
        var a = session.TranslateAsync("a", Items, new(), _ => {}, default);
        await first.Started.Task;
        session.Cancel("a");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        await session.TranslateAsync("b", Items, new(), _ => {}, default);
        Assert.Equal(1, first.Disposals); Assert.Equal(1, second.Calls);
    }

    [Fact]
    public async Task FailureReleasesWorkerAndDoesNotLeakInternalDiagnostic()
    {
        var backend = new FakeBackend { Fail = true };
        await using var session = new BrowserTranslationSession(() => backend);
        await Assert.ThrowsAsync<IOException>(() => session.TranslateAsync("a", Items, new(), _ => {}, default));
        Assert.Equal("error", session.Status.State);
        Assert.DoesNotContain("private", session.Status.Error);
        Assert.Equal(1, backend.Disposals);
    }

    [Fact]
    public async Task IdleCheckNeverStopsAnActiveInference()
    {
        var now = DateTimeOffset.UtcNow;
        var backend = new FakeBackend { Wait = true };
        await using var session = new BrowserTranslationSession(() => backend, () => now);
        var task = session.TranslateAsync("a", Items, new(), _ => {}, default);
        await backend.Started.Task;
        now += TimeSpan.FromMinutes(30);
        await session.CheckIdleAsync(); Assert.Equal(0, backend.Disposals);
        session.Cancel("a"); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task QueueIsBoundedAndDuplicateRequestCannotCancelAnother()
    {
        var backend = new FakeBackend { Wait = true };
        await using var session = new BrowserTranslationSession(() => backend);
        var jobs = Enumerable.Range(0, 8).Select(i => session.TranslateAsync(i.ToString(), Items, new(), _ => {}, default)).ToArray();
        await backend.Started.Task;
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.TranslateAsync("9", Items, new(), _ => {}, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.TranslateAsync("0", Items, new(), _ => {}, default));
        await session.UnloadAsync();
        foreach (var job in jobs) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
    }

    [Fact]
    public void InputLimitsAndFixedModelAllowlistAreEnforced()
    {
        Assert.Throws<InvalidDataException>(() => BrowserTranslationSession.ValidateRequest("a", [new("1", "a"), new("1", "b")], new()));
        Assert.Throws<InvalidDataException>(() => BrowserTranslationSession.ValidateRequest("a", [new("1", new('x', 4001))], new()));
        Assert.Throws<InvalidDataException>(() => BrowserTranslationSession.ValidateRequest("a", Items, new("arbitrary-executable")));
        Assert.Throws<InvalidDataException>(() => BrowserTranslationSession.ValidateRequest("a", Items, new(IdleSeconds: 0)));
        BrowserTranslationSession.ValidateRequest("a", [new("1", "Тренировать ловкость")], new());
    }

    [Fact]
    public async Task NativeFramingRoundTripsUtf8AndEof()
    {
        using var stream = new MemoryStream();
        NativeProtocol.Write(stream, new { text = "中文 / Русский", id = "a" });
        stream.Position = 0;
        using var parsed = await NativeProtocol.ReadAsync(stream, default);
        Assert.Equal("中文 / Русский", parsed!.RootElement.GetProperty("text").GetString());
        Assert.Null(await NativeProtocol.ReadAsync(stream, default));
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0, 0 })]
    [InlineData(new byte[] { 0, 0, 5, 0 })]
    public async Task NativeFramingRejectsOversizeBeforeAllocating(byte[] data)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeProtocol.ReadAsync(new MemoryStream(data), default));
    }

    [Fact]
    public async Task NativeFramingRejectsTruncatedHeaderOrPayload()
    {
        await Assert.ThrowsAsync<EndOfStreamException>(() => NativeProtocol.ReadAsync(new MemoryStream([1]), default));
        await Assert.ThrowsAsync<EndOfStreamException>(() => NativeProtocol.ReadAsync(new MemoryStream([2,0,0,0,123]), default));
    }

    [Fact]
    public void InvalidRussianFragmentDoesNotRejectOtherCommentsOrInterruptTheStream()
    {
        var partials = new List<BrowserText>();
        var batch = new BrowserTextBatch([new("1", "Неизменное имя"), new("2", "How are you?")], new(), partials.Add);
        batch.Accept(0, "Неизменное имя");
        batch.Accept(1, "你好吗？");
        var result = batch.Finish(["Неизменное имя", "你好吗？"]);
        Assert.Equal("你好吗？", Assert.Single(result.Items).Value);
        Assert.Equal("OFFLINE_TARGET_LANGUAGE", Assert.Single(result.Failures).Code);
        Assert.Equal("2", Assert.Single(partials).Id);
    }

    [Fact]
    public void BrowserRejectsRemovedModelsAndHyHandlesMixedLanguageFragments()
    {
        BrowserText[] items = [new("1", "Тренировать ловкость"), new("2", "Open the gate")];
        Assert.Throws<InvalidDataException>(() => new BrowserTextBatch(items, new("opus-en-zh"), _ => {}));
        var batch = new BrowserTextBatch(items, new("hy-mt2"), _ => {});
        Assert.Equal(2, batch.Texts.Count);
        var result = batch.Finish(["训练敏捷", "打开大门"]);
        Assert.Equal(2, result.Items.Count); Assert.Empty(result.Failures);
    }

    [Fact]
    public void OutputLimitRetainsAlreadyCompleteComments()
    {
        var batch = new BrowserTextBatch(Items, new(), _ => {});
        batch.Accept(0, "你好吗？");
        var result = batch.OutputLimited();
        Assert.Equal("1", Assert.Single(result.Items).Key);
        Assert.Equal("2", Assert.Single(result.Failures).Id);
        Assert.Equal("OFFLINE_OUTPUT_LIMIT", result.Failures[0].Code);
    }

    [Fact]
    public void LongItemPublishesOnceOnlyAfterEveryPartAndPreservesWhitespace()
    {
        var partials = new List<BrowserText>();
        var batch = new BrowserTextBatch([new("1", "  Hello\nHow are you?  ")], new(), partials.Add);
        Assert.Equal(2, batch.Texts.Count);
        batch.Accept(0, "你好"); Assert.Empty(partials);
        batch.Accept(1, "你好吗？");
        var result = batch.Finish(["你好", "你好吗？"]);
        Assert.Single(partials); Assert.Equal("  你好\n你好吗？  ", result.Items["1"]);
    }
}
