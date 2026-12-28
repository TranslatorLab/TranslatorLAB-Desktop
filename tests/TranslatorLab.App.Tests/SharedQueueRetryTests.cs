using System.Reflection;

namespace TranslatorLab.App.Tests;

public sealed class SharedQueueRetryTests : IAsyncDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _root = Directory.CreateTempSubdirectory("shared-retry-").FullName;
    private readonly TranslationCoordinator _coordinator;
    private readonly TranslationRuntime _runtime;
    private int _attempts;
    private bool _success;

    public SharedQueueRetryTests()
    {
        CatalogEntry[] rows = [new("dialogue", "Please wait here.", "label:start", "game/main.rpy", "line:1")];
        var settings = new AppSettings { SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1,
            PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt3" };
        var cache = new TranslationCache(Path.Combine(_root, "translations.json"));
        var timeline = new TranslationTimeline(Path.Combine(_root, "timeline.jsonl"));
        _coordinator = new TranslationCoordinator(cache,
            new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(_root, "no-runtime"))),
            settings, timeline:timeline);
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submit:(_, _, _, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
            rolling:(inputs, _, complete, _, _, _, _) =>
            {
                Assert.Single(inputs);
                Interlocked.Increment(ref _attempts);
                if (_success) complete(0, ["请在这里等。"], null);
                else complete(0, null, "CHAPTER_ALIGNMENT");
                return Task.CompletedTask;
            });
        var server = new BridgeServer(_coordinator, timeline:timeline);
        var game = new GameInfo(GameEngineKind.RenPy, Path.Combine(_root, "never-launched.exe"), _root, _root, "test");
        var ctor = typeof(TranslationRuntime).GetConstructors(Private).Single();
        _runtime = (TranslationRuntime)ctor.Invoke([_coordinator, server, timeline, TextWriter.Null,
            Path.Combine(_root, "debug.log"), _root, game, cache, settings]);
        // Simulate the attached owner without starting a runtime monitor or a game.
        void Set(string name, object value) => typeof(TranslationRuntime).GetField(name, Private)!.SetValue(_runtime, value);
        Set("_catalogEntries", rows);
        Set("_catalogSourceBatchIndex", new CatalogSourceBatchIndex(rows));
        Set("_backgroundWorkStarted", 1);
    }

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root, true);
    }

    private Task Producer() => ((Task)typeof(TranslationRuntime).GetField("_catalogPretranslationTask", Private)!
        .GetValue(_runtime)!).WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task SharedTailRetryActuallyResubmitsWhileOrdinaryResumesStayThrottled()
    {
        _runtime.SetQueuedTranslationEnabled(true);
        await Producer();
        Assert.Equal("CHAPTER_ALIGNMENT", Assert.Single(_runtime.OfflineProgressSnapshot.Failure!.Chapters).Code);
        _runtime.SetOfflineTranslationEnabled(false);
        _success = true;
        _runtime.SetQueuedTranslationEnabled(true);
        await Producer();
        Assert.Equal("COOLDOWN", Assert.Single(_runtime.OfflineProgressSnapshot.Failure!.Chapters).Code);
        Assert.Equal(1, _attempts);
        _runtime.SetOfflineTranslationEnabled(false);
        _runtime.SetQueuedTranslationEnabled(true, sharedRetry:true);
        await Producer();
        Assert.Equal(2, _attempts);
        Assert.Equal(TranslationSessionMode.LiveAttached, _runtime.SessionMode);
        Assert.Equal(1, _runtime.OfflineProgressSnapshot.CompletedLines);
        Assert.Null(_runtime.OfflineProgressSnapshot.Failure);
    }

    [Fact]
    public async Task SharedRetryClearsAPreviousSingleChapterRejectionAfterItsProducerDrains()
    {
        var previous = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(TranslationRuntime).GetField("_catalogPretranslationTask", Private)!.SetValue(_runtime, previous.Task);
        _success = true;
        _runtime.SetQueuedTranslationEnabled(true, sharedRetry:true);
        try
        {
            Assert.False(await _coordinator.EnsureChapterAsync(0, default));
            Assert.Equal(0, _attempts);
        }
        finally { previous.TrySetResult(); }
        await Producer();
        Assert.Equal(1, _attempts);
        Assert.Equal(1, _runtime.OfflineProgressSnapshot.CompletedLines);
    }

    [Fact]
    public async Task ASecondFailureRestoresTheNormalCooldownAfterOnePass()
    {
        _runtime.SetQueuedTranslationEnabled(true);
        await Producer();
        _runtime.SetOfflineTranslationEnabled(false);
        _runtime.SetQueuedTranslationEnabled(true, sharedRetry:true);
        await Producer();
        Assert.Equal(2, _attempts);
        Assert.Equal("CHAPTER_ALIGNMENT", Assert.Single(_runtime.OfflineProgressSnapshot.Failure!.Chapters).Code);
        _runtime.SetQueuedTranslationEnabled(false);
        _runtime.SetQueuedTranslationEnabled(true);
        await Producer();
        Assert.Equal("COOLDOWN", Assert.Single(_runtime.OfflineProgressSnapshot.Failure!.Chapters).Code);
        Assert.Equal(2, _attempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelOrLayerSwitchWhileWaitingPreservesExistingCooldown(bool cancel)
    {
        _runtime.SetQueuedTranslationEnabled(true);
        await Producer();
        var gate = (SemaphoreSlim)typeof(TranslationCoordinator).GetField("_chapterGate", Private)!.GetValue(_coordinator)!;
        using var stop = new CancellationTokenSource();
        await gate.WaitAsync();
        Task reset;
        try
        {
            reset = _coordinator.ResetSharedRetryCooldownsAsync("", stop.Token);
            Assert.False(reset.IsCompleted);
            if (cancel) stop.Cancel();
            else _coordinator.SetNativeSourceLanguageHint("en", "english");
        }
        finally { gate.Release(); }
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reset);
        else await reset;
        _coordinator.SetNativeSourceLanguageHint("");
        _runtime.SetOfflineTranslationEnabled(false);
        _runtime.SetQueuedTranslationEnabled(true);
        await Producer();
        Assert.Equal("COOLDOWN", Assert.Single(_runtime.OfflineProgressSnapshot.Failure!.Chapters).Code);
        Assert.Equal(1, _attempts);
    }

    [Fact]
    public async Task OnlyTheSelectedLayerGetsAnotherAttempt()
    {
        async Task Pass(string language, bool retry)
        {
            _coordinator.SetNativeSourceLanguageHint("en", language);
            _runtime.SetQueuedTranslationEnabled(true, sharedRetry:retry);
            await Producer();
            _runtime.SetOfflineTranslationEnabled(false);
        }
        await Pass("english", false);
        await Pass("other", false);
        await Pass("english", true);
        Assert.Equal(3, _attempts);
        await Pass("other", false);
        Assert.Equal(3, _attempts);
    }
}
