using System.Reflection;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RuntimeOfflineRouteCacheTests
{
    private const string Source = "Take the train.";
    private static string Layer(string node = "") => RenPyNativeLanguageContext.Scope("english", node);

    [Theory]
    [InlineData("dialogue", "auto")]
    [InlineData("menu", "auto")]
    [InlineData("dialogue", "en")]
    [InlineData("menu", "en")]
    public async Task PredictionReusesOfflineRowsButStillQueuesTheUntranslatedRemainder(string kind, string language)
    {
        await using var run = new Session(language);
        run.Seed(kind, Layer());
        var scene = Layer("renpy:station:3");
        run.Predict(new(kind, Source, scene), new(kind, "Wait for the next train.", Layer("renpy:station:4")));
        run.Current(kind, scene);

        Assert.Single(run.Complete);
        Assert.Equal("Wait for the next train.", Assert.Single(run.Candidates.Values).SourceText);
        Assert.Equal(0, run.Coordinator.ActivitySnapshot.PendingRequests);
    }

    [Fact]
    public async Task PredictionCannotBorrowSiblingChoicesOtherLanguagesOrOtherKinds()
    {
        await using var run = new Session("auto");
        run.Seed("menu", Layer("renpy:station:5"));
        run.Seed("menu", RenPyNativeLanguageContext.Scope("portuguese", ""));
        run.Seed("menu", "");
        run.Seed("dialogue", Layer());
        var scene = Layer("renpy:station:3");
        run.Predict(new RoutePredictionEntry("menu", Source, scene));
        Assert.Empty(run.Complete);
        Assert.Equal(scene, Assert.Single(run.Candidates.Values).Context);
    }

    [Fact]
    public async Task ExactSceneDraftKeepsItsOwnRefinementEvenWhenGlobalTextIsFinal()
    {
        var provider = new RefinementProbe();
        await using var run = new Session("en", provider);
        var scene = Layer("renpy:station:3");
        run.Seed("menu", Layer(), TranslationResultQuality.Curated);
        run.Seed("menu", scene);
        run.Predict(new RoutePredictionEntry("menu", Source, scene));
        var item = await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(scene, item.Context);
        Assert.Equal("坐火车。", item.ExistingTranslation);
        Assert.Empty(run.Candidates);
    }

    [Fact]
    public async Task ShowingAPredictedDraftPromotesOnlyTheOwnerOfTheCachedText()
    {
        var provider = new RefinementProbe();
        await using var run = new Session("en", provider);
        run.Seed("dialogue", Layer());
        var scene = Layer("renpy:station:3");
        run.Predict(new RoutePredictionEntry("dialogue", Source, scene));
        var item = await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Layer(), item.Context);
        Assert.Equal("坐火车。", item.ExistingTranslation);
        run.Current("dialogue", scene);
        Assert.Equal(1, run.Coordinator.ActivitySnapshot.PendingRequests);
        Assert.Single(run.Complete);
        Assert.Empty(run.Candidates);
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory().FullName;
        private readonly TranslationCache _cache;
        private readonly TranslationRuntime _runtime;
        private readonly string _language;
        private long _sequence;
        public TranslationCoordinator Coordinator { get; }
        public HashSet<string> Complete { get; } = [];
        public Dictionary<string, TranslationRuntime.RuntimeMissCandidate> Candidates { get; } = [];

        public Session(string language, ITranslationProvider? provider = null)
        {
            _language = language;
            var settings = new AppSettings { SourceLanguage = language, TargetLanguage = "zh-CN",
                PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt3" };
            _cache = new TranslationCache(Path.Combine(_directory, "translations.json"));
            var timeline = new TranslationTimeline(Path.Combine(_directory, "timeline.jsonl"));
            Coordinator = new TranslationCoordinator(_cache, provider ?? new OfflineTranslationProvider(
                Path.Combine(_directory, "no-runtime")), settings, timeline: timeline);
            Coordinator.SetNativeSourceLanguageHint("", "english");
            var server = new BridgeServer(Coordinator, timeline: timeline);
            var game = new GameInfo(GameEngineKind.RenPy, Path.Combine(_directory, "never-launched.exe"),
                _directory, _directory, "test");
            var ctor = typeof(TranslationRuntime).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            _runtime = (TranslationRuntime)ctor.Invoke([Coordinator, server, timeline, TextWriter.Null,
                Path.Combine(_directory, "debug.log"), _directory, game, _cache, settings]);
        }

        public void Seed(string kind, string context, TranslationResultQuality quality = TranslationResultQuality.MachineDraft) =>
            Assert.True(_cache.Publish(_language, "zh-CN", kind, context, Source, "坐火车。", quality, true).CandidateAccepted);

        public void Predict(params RoutePredictionEntry[] rows) =>
            _runtime.AddRoutePredictionCandidates(new(new("anchor", "dialogue", "The station.", Layer(), "location",
                "node", "current", true, "test"), rows, false, "end"),
                Coordinator.CurrentFocusGeneration, Candidates, Complete, ref _sequence);

        public void Current(string kind, string context) =>
            _runtime.AddOrPromoteCurrentCandidate(new(kind, Source, context, "location"), "station", 3,
                Coordinator.CurrentFocusGeneration, Candidates, Complete, new HashSet<string>(), ref _sequence);

        public async ValueTask DisposeAsync()
        {
            await _runtime.DisposeAsync();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class RefinementProbe : IStagedTranslationProvider
    {
        public string DisplayName => "Test";
        public TranslationResultQuality DisplayResultQuality => TranslationResultQuality.MachineDraft;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public TaskCompletionSource<TranslationRequestItem> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStagedAsync(
            IReadOnlyList<TranslationRequestItem> items, AppSettings settings, Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted, bool enableRefinement, Action firstStageCompleted,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult(Assert.Single(items));
            firstStageCompleted();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new Dictionary<string, string>();
        }

        public Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, Action<TranslationProviderItem>? itemCompleted,
            CancellationToken token) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
