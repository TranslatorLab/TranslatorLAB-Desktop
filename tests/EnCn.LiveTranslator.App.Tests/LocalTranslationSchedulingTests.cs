using System.Collections.Concurrent;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class LocalTranslationSchedulingTests
{
    [Fact]
    public void FragmentsCompleteOutOfOrderButOnlyWholeItemsPublishOnce()
    {
        var protectedText = RenPyTextProtector.Protect("Hello, [player]!\nGoodbye.");
        var plan = OfflineTextPlan.Create([
            new("a", "dialogue", protectedText.Text, ProtectedPlaceholderPrefix: protectedText.PlaceholderPrefix),
            new("b", "menu", "Goodbye."), new("c", "menu", "Goodbye.")]);
        var stream = plan.CreateStream();
        var first = stream.Accept(1, "再见。");
        Assert.Equal(new[] { "b", "c" }, first.Keys.Order().ToArray());
        var second = stream.Accept(0, "你好，");
        Assert.Equal("你好， [player]!\n再见。", RenPyTextProtector.Restore(second["a"], protectedText));
        Assert.Single(second);
        Assert.Empty(stream.Finish(["你好，", "再见。"]));
    }

    [Fact]
    public void PartialValidationKeepsBadOutputAndInconsistentTerminalOutOfCache()
    {
        var plan = OfflineTextPlan.Create([new("a", "ui", "Тренировать ловкость")], multilingual: true);
        var stream = plan.CreateStream();
        Assert.Throws<TranslationProviderException>(() => stream.Accept(0, "Тренировать ловкость"));
        Assert.Throws<TranslationProviderException>(() => stream.Accept(2, "越界"));
        Assert.Equal("训练敏捷", stream.Accept(0, "训练敏捷")["a"]);
        Assert.Throws<TranslationProviderException>(() => stream.Accept(0, "重复"));
        Assert.Throws<TranslationProviderException>(() => stream.Finish(["不同的译文"]));
    }

    [Fact]
    public async Task WorkerDeliversFirstItemBeforeTerminalAndPreservesOutOfOrderIndexes()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<JsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new Queue<string>([
            "{\"type\":\"item\",\"id\":\"r\",\"index\":1,\"text\":\"再见\"}",
            "{\"type\":\"item\",\"id\":\"r\",\"index\":0,\"text\":\"你好\"}"]);
        var delivered = new List<int>();
        var task = OfflineWorkerClient.ReadTranslationsAsync("r", 2,
            () => messages.Count > 0 ? Task.FromResult(JsonDocument.Parse(messages.Dequeue())) : finish.Task,
            (index, _) => { delivered.Add(index); first.TrySetResult(); }, CancellationToken.None);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(task.IsCompleted);
        Assert.Equal(new[] { 1, 0 }, delivered);
        finish.SetResult(JsonDocument.Parse("{\"id\":\"r\",\"texts\":[\"你好\",\"再见\"]}"));
        Assert.Equal(new[] { "你好", "再见" }, await task);
    }

    [Fact]
    public async Task CancelledStreamDrainsItsTerminalWithoutDeliveringStaleItemsOrEatingNextRequest()
    {
        using var cancel = new CancellationTokenSource();
        var messages = new Queue<string>([
            "{\"type\":\"item\",\"id\":\"old\",\"index\":0,\"text\":\"一\"}",
            "{\"type\":\"item\",\"id\":\"old\",\"index\":1,\"text\":\"二\"}",
            "{\"id\":\"old\",\"texts\":null,\"cancelled\":true}",
            "{\"id\":\"new\",\"texts\":[\"新剧情\"]}"]);
        Task<JsonDocument> Read() => Task.FromResult(JsonDocument.Parse(messages.Dequeue()));
        var delivered = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OfflineWorkerClient.ReadTranslationsAsync(
            "old", 2, Read, (_, _) => { delivered++; cancel.Cancel(); }, cancel.Token));
        Assert.Equal(1, delivered);
        Assert.Single(messages);
        Assert.Equal(new[] { "新剧情" }, await OfflineWorkerClient.ReadTranslationsAsync("new", 1, Read, null, CancellationToken.None));
        Assert.Empty(messages);
    }

    [Theory]
    [InlineData("{\"type\":\"item\",\"id\":\"wrong\",\"index\":0,\"text\":\"错\"}")]
    [InlineData("{\"type\":\"item\",\"id\":\"r\",\"index\":9,\"text\":\"错\"}")]
    [InlineData("{\"id\":\"r\",\"texts\":[]}")]
    public async Task InvalidWorkerFrameIsRejected(string message) =>
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadTranslationsAsync("r", 1,
            () => Task.FromResult(JsonDocument.Parse(message)), null, CancellationToken.None));

    [Fact]
    public async Task NewLiveSentencePreemptsRetainedPredictionAtNextSmallBatchBoundary()
    {
        var directory = Path.Combine(Path.GetTempPath(), "local-scheduling-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings { PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt2", WorkerParallelism = 3 };
            var provider = new GatedProvider();
            await using var coordinator = new TranslationCoordinator(new TranslationCache(Path.Combine(directory, "cache.json")), provider, settings);
            Assert.Equal(1, coordinator.EffectiveParallelism);
            coordinator.SuspendColdBackground();
            coordinator.AdvanceFocusGeneration(1);
            var anchor = coordinator.RequestAsync("dialogue", "Anchor", "scene", priority: TranslationCoordinator.RequestPriority.Live, focusGeneration: 1);
            await provider.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var texts = Enumerable.Range(0, 20).Select(i => "Future " + i).ToArray();
            var future = texts.Select(text => coordinator.RequestAsync("dialogue", text, "scene",
                priority: TranslationCoordinator.RequestPriority.Lookahead, focusGeneration: 1)).ToArray();
            coordinator.AdvanceFocusGeneration(2, texts.Append("Anchor").Select(text => coordinator.TextId("dialogue", text, "scene")), preserveRetainedPriority: true);
            var live = coordinator.RequestAsync("dialogue", "New visible", "scene", priority: TranslationCoordinator.RequestPriority.Live, focusGeneration: 2);
            provider.Release.TrySetResult();
            Assert.Equal("译文", await live.WaitAsync(TimeSpan.FromSeconds(5)));
            await Task.WhenAll(future.Append(anchor)).WaitAsync(TimeSpan.FromSeconds(5));
            var calls = provider.Calls.ToArray();
            Assert.Equal(new[] { "Anchor", "New visible" }, calls.SelectMany(call => call).Take(2).ToArray());
            Assert.All(calls, call => Assert.InRange(call.Length, 1, 4));
            Assert.Equal(22, calls.SelectMany(call => call).Distinct().Count());
            Assert.Equal(22, calls.Sum(call => call.Length));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class GatedProvider : ITranslationProvider, ITranslationProviderResultQuality
    {
        public string DisplayName => "Local test";
        public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.MachineDraft;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public ConcurrentQueue<string[]> Calls { get; } = new();
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            Calls.Enqueue(items.Select(item => item.Text).ToArray());
            if (FirstStarted.TrySetResult()) await Release.Task.WaitAsync(cancellationToken);
            return items.ToDictionary(item => item.Id, _ => "译文");
        }
    }
}
