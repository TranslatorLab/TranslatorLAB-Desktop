using System.Net;
using System.Text;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class ProviderFailureScopeTests
{
    [Theory]
    [InlineData("content_blocked")]
    [InlineData("placeholder_mismatch")]
    [InlineData("invalid_response")]
    public async Task BatchRejectionDoesNotOpenCircuitOrRepeatedlyResubmitSameText(string code)
    {
        using var directory = new TestDirectory();
        var cache = new TranslationCache(directory.File("cache.json"));
        var provider = new FakeProvider((items, _) => items.Any(item => item.Text == "Rejected sentence.")
            ? throw new TranslationProviderException("This batch was rejected.", false, code)
            : Translate(items));
        await using var coordinator = Coordinator(cache, provider);
        Assert.Null(await Live(coordinator, "Rejected sentence."));
        Assert.False(coordinator.IsProviderCircuitOpen);
        var retry = coordinator.RequestWithState("dialogue", "Rejected sentence.");
        Assert.Equal(TranslationCoordinator.RequestDisposition.Rejected, retry.Disposition);
        Assert.Null(await retry.Completion);
        Assert.Equal(1, provider.Calls);
        Assert.NotNull(await Live(coordinator, "Another sentence."));
        Assert.Equal(2, provider.Calls);
        cache.Set("en", "zh-CN", "dialogue", "Rejected sentence.", "后来补入的有效译文");
        Assert.Equal("后来补入的有效译文", await Live(coordinator, "Rejected sentence."));
        Assert.Equal(2, provider.Calls);
    }

    

    

    [Fact]
    public async Task ExplicitConfigurationFailureStillStopsPureProviderAndAllowsCache()
    {
        using var directory = new TestDirectory();
        var cache = new TranslationCache(directory.File("cache.json"));
        var provider = new FakeProvider((_, _) => throw new TranslationProviderException(
            "Login required.", false, "authentication", isConfigurationError: true));
        await using var coordinator = Coordinator(cache, provider);
        Assert.Null(await Live(coordinator, "First sentence."));
        Assert.True(coordinator.IsProviderCircuitOpen);
        Assert.Null(await Live(coordinator, "Another sentence."));
        Assert.Equal(1, provider.Calls);
        cache.Set("en", "zh-CN", "dialogue", "First sentence.", "缓存译文");
        Assert.Equal("缓存译文", await Live(coordinator, "First sentence."));
    }

    [Fact]
    public async Task ExhaustedPlaceholderRepairIsBoundedAcrossRecapturesButOtherTextContinues()
    {
        using var directory = new TestDirectory();
        var provider = new FakeProvider((items, _) => Translate(items)); // Omits protected tokens deliberately.
        await using var coordinator = Coordinator(new(directory.File("cache.json")), provider);
        Assert.Null(await Live(coordinator, "Hello [player]."));
        Assert.Equal(2, provider.Calls); // Original + the existing single repair pass.
        Assert.Null(await Live(coordinator, "Hello [player]."));
        Assert.Equal(2, provider.Calls);
        Assert.False(coordinator.IsProviderCircuitOpen);
        Assert.NotNull(await Live(coordinator, "Hello again."));
        Assert.Equal(3, provider.Calls);
    }

    

    

    [Fact]
    public void RejectedIdentityHistoryIsBoundedAndLanguageAndContextSpecific()
    {
        var rejected = new RejectedTranslationRequests(2);
        var settings = Settings();
        var first = RejectedTranslationRequests.Identity(new("0", "dialogue", "Sentence.", "scene 1"), settings);
        rejected.Add(first);
        rejected.Add(first);
        var second = RejectedTranslationRequests.Identity(new("0", "dialogue", "Sentence.", "scene 2"), settings);
        rejected.Add(second);
        Assert.True(rejected.Contains(first));
        settings.TargetLanguage = "ja";
        var third = RejectedTranslationRequests.Identity(new("0", "dialogue", "Sentence.", "scene 1"), settings);
        Assert.False(rejected.Contains(third));
        rejected.Add(third);
        Assert.False(rejected.Contains(first));
        Assert.True(rejected.Contains(second));
        Assert.True(rejected.Contains(third));
    }

    

    private static IReadOnlyDictionary<string, string> Translate(IReadOnlyList<TranslationRequestItem> items) =>
        items.ToDictionary(item => item.Id, _ => "有效译文");
    private static AppSettings Settings() => new()
    { PrimaryTranslationEngine = "test", SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 };
    private static TranslationCoordinator Coordinator(TranslationCache cache, ITranslationProvider provider) =>
        new(cache, provider, Settings(), minimumRequestInterval: TimeSpan.Zero);
    private static Task<string?> Live(TranslationCoordinator coordinator, string text) => coordinator.RequestAsync(
        "dialogue", text, priority: TranslationCoordinator.RequestPriority.Live).WaitAsync(TimeSpan.FromSeconds(5));
    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }
    private sealed class FakeProvider(Func<IReadOnlyList<TranslationRequestItem>, int, IReadOnlyDictionary<string, string>> handle) : ITranslationProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string DisplayName => "Offline fake";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) =>
            Task.FromResult(handle(items, Interlocked.Increment(ref _calls)));
    }
    private sealed class Handler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    }
    private sealed class TestDirectory : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "failure-scope-" + Guid.NewGuid().ToString("N"));
        public TestDirectory() => Directory.CreateDirectory(_path);
        public string File(string name) => Path.Combine(_path, name);
        public void Dispose() => Directory.Delete(_path, recursive: true);
    }
}
