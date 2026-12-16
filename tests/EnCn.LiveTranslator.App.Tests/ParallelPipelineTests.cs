using System.Collections.Concurrent;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class ParallelPipelineTests
{
    [Fact]
    public async Task CoordinatorRunsTwoBackgroundBatchesConcurrentlyAndKeepsTheThirdBounded()
    {
        using var temporary = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temporary.Path, "translations.json"));
        var provider = new BlockingProvider(expectedConcurrentCalls: 2);
        await using var coordinator = new TranslationCoordinator(
            cache,
            provider,
            Settings(parallelism: 3),
            statusHeartbeatInterval: TimeSpan.FromSeconds(10));

        var requests = new[]
        {
            coordinator.RequestAsync(
                "dialogue", "First", priority: TranslationCoordinator.RequestPriority.Background),
            coordinator.RequestAsync(
                "dialogue", "Second", priority: TranslationCoordinator.RequestPriority.Background),
            coordinator.RequestAsync(
                "dialogue", "Third", priority: TranslationCoordinator.RequestPriority.Background),
        };

        await provider.ExpectedConcurrencyReached.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, provider.CallCount);
        Assert.Equal(2, provider.MaximumObservedConcurrency);

        provider.Release();
        var results = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, provider.CallCount);
        Assert.Equal(2, provider.MaximumObservedConcurrency);
        Assert.All(results, value => Assert.NotNull(value));
    }

    [Fact]
    public async Task RateLimitDowngradesTheWholeSessionAndDoesNotLoseQueuedText()
    {
        using var temporary = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temporary.Path, "translations.json"));
        var provider = new ScriptedProvider(call => call == 1
            ? new TranslationProviderException(
                "rate limited",
                isTransient: true,
                errorCode: "HTTP 429",
                retryAfter: TimeSpan.FromMilliseconds(5))
            : null);
        var statuses = new ConcurrentQueue<string>();
        await using var coordinator = new TranslationCoordinator(
            cache,
            provider,
            Settings(parallelism: 2),
            defaultRateLimitDelay: TimeSpan.FromMilliseconds(10),
            transientRetryBaseDelay: TimeSpan.FromMilliseconds(5),
            statusHeartbeatInterval: TimeSpan.FromMilliseconds(50));
        coordinator.StatusChanged += statuses.Enqueue;

        var first = coordinator.RequestAsync("dialogue", "First after rate limit");
        var second = coordinator.RequestAsync("dialogue", "Second after rate limit");
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, coordinator.EffectiveParallelism);
        Assert.True(provider.CallCount >= 3);
        Assert.All(results, value => Assert.NotNull(value));
        Assert.Contains(statuses, value => value.Contains(
            "在线并发已自动从 2 路降为 1 路",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task PermanentProviderFailureTripsOneGlobalCircuitAndStillAllowsCacheHits()
    {
        using var temporary = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temporary.Path, "translations.json"));
        var provider = new ScriptedProvider(_ => new TranslationProviderException(
            "weekly usage exhausted",
            isTransient: false,
            errorCode: "usageLimitExceeded", isConfigurationError: true));
        var statuses = new ConcurrentQueue<string>();
        await using var coordinator = new TranslationCoordinator(
            cache,
            provider,
            Settings(parallelism: 2),
            statusHeartbeatInterval: TimeSpan.FromSeconds(10));
        coordinator.StatusChanged += statuses.Enqueue;

        var requests = Enumerable.Range(0, 8)
            .Select(index => coordinator.RequestAsync("dialogue", "Queued " + index))
            .ToArray();
        var results = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(coordinator.IsProviderCircuitOpen);
        Assert.All(results, value => Assert.Null(value));
        Assert.InRange(provider.CallCount, 1, 2);
        // Pending completions may resume before the worker publishes its status event.
        using var statusTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!statuses.Any(value => value.Contains("全局服务熔断器", StringComparison.Ordinal)))
            await Task.Delay(5, statusTimeout.Token);
        Assert.Single(statuses.Where(value => value.Contains(
            "全局服务熔断器",
            StringComparison.Ordinal)));

        cache.Set("en", "zh-CN", "dialogue", "Cached", "已缓存");
        Assert.Equal("已缓存", await coordinator.RequestAsync("dialogue", "Cached"));
        Assert.Null(await coordinator.RequestAsync("dialogue", "Fresh after circuit"));
    }

    [Fact]
    public async Task ConcurrentCacheSavesUseOneWriterAndPreserveTheLatestSnapshot()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var cache = new TranslationCache(path);

        var saves = Enumerable.Range(0, 32).Select(index => Task.Run(async () =>
        {
            cache.Set("en", "zh-CN", "dialogue", "Line " + index, "译文 " + index);
            await cache.SaveAsync(CancellationToken.None);
        })).ToArray();
        await Task.WhenAll(saves).WaitAsync(TimeSpan.FromSeconds(10));

        var reloaded = new TranslationCache(path);
        Assert.Equal(32, reloaded.Count);
        Assert.Empty(Directory.EnumerateFiles(
            temporary.Path,
            ".translations.json.*.tmp",
            SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task DedicatedForegroundLaneDoesNotTakeBackgroundWhileSecondLaneIsBlocked()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new PriorityProbeProvider();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 2),
            minimumRequestInterval: TimeSpan.Zero);

        var blocker = coordinator.RequestAsync(
            "dialogue",
            "Background blocker",
            priority: TranslationCoordinator.RequestPriority.Background);
        await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondBackground = coordinator.RequestAsync(
            "dialogue",
            "Second background",
            priority: TranslationCoordinator.RequestPriority.Background);
        var live = coordinator.RequestAsync(
            "dialogue",
            "Live now",
            priority: TranslationCoordinator.RequestPriority.Live);

        Assert.Equal(
            "译：Live now",
            await live.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("Live now", provider.Calls.ElementAt(1));
        Assert.False(blocker.IsCompleted);
        Assert.False(secondBackground.IsCompleted);
        provider.ReleaseBackground.TrySetResult();
        await Task.WhenAll(blocker, secondBackground).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task FreeHelperLaneStartsLiveWithoutWaitingForLookahead()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new ForegroundOrderProvider();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 3),
            minimumRequestInterval: TimeSpan.Zero);
        coordinator.AdvanceFocusGeneration(1);

        var blocker = coordinator.RequestAsync(
            "dialogue",
            "Foreground blocker",
            priority: TranslationCoordinator.RequestPriority.Live,
            focusGeneration: 1);
        await provider.BlockerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var lookahead = coordinator.RequestAsync(
            "dialogue",
            "Lookahead later",
            priority: TranslationCoordinator.RequestPriority.Lookahead,
            focusGeneration: 1);
        var live = coordinator.RequestAsync(
            "dialogue",
            "Live first",
            priority: TranslationCoordinator.RequestPriority.Live,
            focusGeneration: 1);

        await Task.WhenAll(
                provider.LiveStarted.Task,
                provider.LookaheadStarted.Task)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(blocker.IsCompleted);

        provider.ReleaseHelpers.TrySetResult();
        provider.ReleaseBlocker.TrySetResult();
        await Task.WhenAll(blocker, live, lookahead).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, provider.Calls.Count);
    }

    [Fact]
    public async Task ThreeLanesShareLiveAndLookaheadMicroBatchesBeforeBackground()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new StreamingHorizonProvider(expectedForegroundConcurrency: 3);
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 3),
            minimumRequestInterval: TimeSpan.Zero);
        coordinator.AdvanceFocusGeneration(1);

        var current = coordinator.RequestAsync(
            "dialogue",
            "Current playback head",
            priority: TranslationCoordinator.RequestPriority.Live,
            focusGeneration: 1);
        var lookahead = Enumerable.Range(1, 20)
            .Select(index => coordinator.RequestAsync(
                "dialogue",
                "Near future " + index,
                priority: TranslationCoordinator.RequestPriority.Lookahead,
                focusGeneration: 1))
            .ToArray();
        var background = Enumerable.Range(1, 41)
            .Select(index => coordinator.RequestAsync(
                "dialogue",
                "Cold catalog " + index,
                priority: TranslationCoordinator.RequestPriority.Background))
            .ToArray();

        await provider.ExpectedForegroundConcurrencyReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var foregroundBatches = provider.AttemptedBatches
            .Where(batch => batch.All(text =>
                text == "Current playback head"
                || text.StartsWith("Near future ", StringComparison.Ordinal)))
            .ToArray();

        Assert.Equal(3, foregroundBatches.Length);
        Assert.Contains(
            foregroundBatches,
            batch => batch is ["Current playback head"]);
        Assert.Equal(
            2,
            foregroundBatches.Count(batch => batch.All(text =>
                text.StartsWith("Near future ", StringComparison.Ordinal))));
        Assert.All(
            foregroundBatches.Where(batch => batch[0].StartsWith("Near future ", StringComparison.Ordinal)),
            batch => Assert.InRange(batch.Length, 1, 10));
        Assert.DoesNotContain(
            provider.AttemptedBatches,
            batch => batch.Any(text => text.StartsWith("Cold catalog ", StringComparison.Ordinal)));

        provider.ReleaseForeground.TrySetResult();
        await Task.WhenAll(new[] { current }.Concat(lookahead).Concat(background))
            .WaitAsync(TimeSpan.FromSeconds(5));

        // Producers may start before all twenty requests have arrived. Verify
        // complete, unique delivery instead of requiring two full batches.
        Assert.Equal(Enumerable.Range(1, 20).Select(index => "Near future " + index).Order(StringComparer.Ordinal),
            provider.AttemptedBatches.SelectMany(batch => batch)
                .Where(text => text.StartsWith("Near future ", StringComparison.Ordinal)).Order(StringComparer.Ordinal));

        var backgroundBatches = provider.AttemptedBatches
            .Where(batch => batch.All(text =>
                text.StartsWith("Cold catalog ", StringComparison.Ordinal)))
            .ToArray();
        Assert.Equal(41, backgroundBatches.Sum(batch => batch.Length));
        Assert.All(backgroundBatches, batch => Assert.InRange(batch.Length, 1, 20));
        Assert.Equal(Enumerable.Range(1, 41).Select(index => "Cold catalog " + index).Order(StringComparer.Ordinal),
            backgroundBatches.SelectMany(batch => batch).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task SingleLiveRequestStartsWithoutWaitingForTenItems()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new SingleLiveProbeProvider();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 1),
            minimumRequestInterval: TimeSpan.Zero);
        coordinator.AdvanceFocusGeneration(1);

        var live = coordinator.RequestAsync(
            "dialogue",
            "Only visible sentence",
            priority: TranslationCoordinator.RequestPriority.Live,
            focusGeneration: 1);

        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["Only visible sentence"], provider.StartedBatch);

        provider.Release.TrySetResult();
        Assert.Equal(
            "译：Only visible sentence",
            await live.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task LiveQueueCapsPopulatedMicroBatchesAtTenItems()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new SingleLiveProbeProvider();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 1),
            minimumRequestInterval: TimeSpan.Zero);
        coordinator.AdvanceFocusGeneration(1);

        var live = Enumerable.Range(1, 20)
            .Select(index => coordinator.RequestAsync(
                "dialogue",
                "Visible sentence " + index,
                priority: TranslationCoordinator.RequestPriority.Live,
                focusGeneration: 1))
            .ToArray();

        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.InRange(provider.StartedBatch.Length, 1, 10);

        provider.Release.TrySetResult();
        var results = await Task.WhenAll(live).WaitAsync(TimeSpan.FromSeconds(5));
        // RequestAsync enqueues one item at a time while the independent
        // producer is already draining the queue. The provider gate blocks
        // consumption, not batch formation: [10, 7, 3] is as valid as [10, 10].
        // Assert the cap and complete delivery without requiring live text to
        // wait for a full batch.
        var batches = provider.AttemptedBatches.ToArray();
        Assert.All(batches, batch => Assert.InRange(batch.Length, 1, 10));
        Assert.Equal(20, batches.Sum(batch => batch.Length));
        var expected = Enumerable.Range(1, 20).Select(index => "Visible sentence " + index).ToArray();
        Assert.Equal(expected.Order(StringComparer.Ordinal), batches.SelectMany(batch => batch).Order(StringComparer.Ordinal));
        Assert.Equal(expected.Select(text => "译：" + text), results);
    }

    [Fact]
    public async Task ActiveForegroundPreventsANewBackgroundBatchFromStarting()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new ForegroundGateProvider();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 3),
            minimumRequestInterval: TimeSpan.Zero);
        coordinator.AdvanceFocusGeneration(1);

        var blockerOne = coordinator.RequestAsync(
            "dialogue",
            "Initial background one",
            priority: TranslationCoordinator.RequestPriority.Background);
        var blockerTwo = coordinator.RequestAsync(
            "dialogue",
            "Initial background two",
            priority: TranslationCoordinator.RequestPriority.Background);
        await provider.InitialBackgroundsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var deferredBackground = coordinator.RequestAsync(
            "dialogue",
            "Deferred background",
            priority: TranslationCoordinator.RequestPriority.Background);
        // Give the background producer time to materialize this batch while
        // both helper lanes are still occupied. The assertion below therefore
        // verifies foreground gating, not producer batching latency.
        await Task.Delay(300);
        var live = coordinator.RequestAsync(
            "dialogue",
            "Live foreground blocker",
            priority: TranslationCoordinator.RequestPriority.Live,
            focusGeneration: 1);
        await provider.LiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        provider.ReleaseInitialBackgrounds.TrySetResult();
        await Task.WhenAll(blockerOne, blockerTwo).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        Assert.False(provider.DeferredBackgroundStarted.Task.IsCompleted);

        provider.ReleaseLive.TrySetResult();
        await provider.DeferredBackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(live, deferredBackground).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task PlaybackActivityHoldCoversTheSeekSettlementGap()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new BlockingProvider(expectedConcurrentCalls: 1);
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 3),
            minimumRequestInterval: TimeSpan.Zero);

        coordinator.SignalPlaybackActivity(TimeSpan.FromMilliseconds(300));
        var background = coordinator.RequestAsync(
            "dialogue",
            "Cold work during seek",
            priority: TranslationCoordinator.RequestPriority.Background);

        await Task.Delay(120);
        Assert.Equal(0, provider.CallCount);

        await provider.ExpectedConcurrencyReached.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, provider.CallCount);
        provider.Release();
        Assert.Equal(
            "译：Cold work during seek",
            await background.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task FocusGenerationAdvanceCancelsOldLaneOneBatchAndRunsTheNewGeneration()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new FocusCancellationProvider();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 3),
            minimumRequestInterval: TimeSpan.Zero);
        coordinator.AdvanceFocusGeneration(1);

        var obsolete = coordinator.RequestAsync(
            "dialogue",
            "Obsolete lookahead",
            priority: TranslationCoordinator.RequestPriority.Lookahead,
            focusGeneration: 1);
        await provider.ObsoleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        coordinator.AdvanceFocusGeneration(2);
        var current = coordinator.RequestAsync(
            "dialogue",
            "Current generation",
            priority: TranslationCoordinator.RequestPriority.Live,
            focusGeneration: 2);

        Assert.Null(await obsolete.WaitAsync(TimeSpan.FromSeconds(2)));
        await provider.ObsoleteCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            "译：Current generation",
            await current.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(
            ["Obsolete lookahead", "Current generation"],
            provider.Calls.ToArray());
        Assert.Equal(1, provider.MaximumObservedConcurrency);
    }

    [Fact]
    public async Task BackgroundInterestSurvivesFocusAdvanceAndUsesOneProviderCall()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new PriorityProbeProvider();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 2),
            minimumRequestInterval: TimeSpan.Zero);

        var background = coordinator.RequestAsync(
            "dialogue",
            "Background blocker",
            priority: TranslationCoordinator.RequestPriority.Background);
        await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        coordinator.AdvanceFocusGeneration(1);
        var focused = coordinator.RequestAsync(
            "dialogue",
            "Background blocker",
            priority: TranslationCoordinator.RequestPriority.Lookahead,
            focusGeneration: 1);

        coordinator.AdvanceFocusGeneration(2);
        Assert.False(background.IsCompleted);
        Assert.False(focused.IsCompleted);

        provider.ReleaseBackground.TrySetResult();
        var results = await Task.WhenAll(background, focused).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, value => Assert.Equal("译：Background blocker", value));
        Assert.Equal(1, provider.Calls.Count(value => value == "Background blocker"));
    }

    [Fact]
    public async Task ExplicitPromotionMovesExactPendingItemToLiveLaneWithoutDuplicateProviderCall()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new PriorityProbeProvider();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 2),
            minimumRequestInterval: TimeSpan.Zero);

        var blocker = coordinator.RequestAsync(
            "dialogue",
            "Background blocker",
            priority: TranslationCoordinator.RequestPriority.Background);
        await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var target = coordinator.RequestAsync(
            "dialogue",
            "Promote me",
            priority: TranslationCoordinator.RequestPriority.Background);
        var later = coordinator.RequestAsync(
            "dialogue",
            "Later background",
            priority: TranslationCoordinator.RequestPriority.Background);

        Assert.True(coordinator.PromotePriority("dialogue", "Promote me"));
        Assert.Equal("译：Promote me", await target.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("Promote me", provider.Calls.ElementAt(1));
        Assert.Equal(1, provider.Calls.Count(value => value == "Promote me"));

        provider.ReleaseBackground.TrySetResult();
        await Task.WhenAll(blocker, later).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, provider.Calls.Count(value => value == "Promote me"));
    }

    [Fact]
    public async Task PromotionJoinsClaimedBackgroundBatchWithoutCancellingLaneTwoOrThree()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new ClaimedBatchPromotionProvider();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 3),
            minimumRequestInterval: TimeSpan.Zero);
        coordinator.AdvanceFocusGeneration(1);

        var targetBackground = coordinator.RequestAsync(
            "dialogue",
            "Promoted from claimed batch",
            context: "same-route",
            priority: TranslationCoordinator.RequestPriority.Background);
        var otherOne = coordinator.RequestAsync(
            "dialogue",
            "Background remainder one",
            context: "same-route",
            priority: TranslationCoordinator.RequestPriority.Background);
        var otherTwo = coordinator.RequestAsync(
            "dialogue",
            "Background remainder two",
            context: "same-route",
            priority: TranslationCoordinator.RequestPriority.Background);

        await provider.ClaimedBatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var attemptedBatchSize = provider.AttemptedBatches.Single().Length;

        var promoted = coordinator.RequestWithState(
            "dialogue",
            "Promoted from claimed batch",
            context: "same-route",
            priority: TranslationCoordinator.RequestPriority.Live,
            focusGeneration: 1);
        var joinedPending = promoted.Disposition
                            == TranslationCoordinator.RequestDisposition.JoinedPending;
        var sharedCompletion = ReferenceEquals(targetBackground, promoted.Completion);
        var cancellationObservedAfterPromotion = provider.CancellationObserved;
        provider.ReleaseClaimedBatch.TrySetResult();

        var results = await Task.WhenAll(
                promoted.Completion,
                targetBackground,
                otherOne,
                otherTwo)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, attemptedBatchSize);
        Assert.True(joinedPending);
        Assert.True(sharedCompletion);
        Assert.All(results, value => Assert.NotNull(value));
        Assert.False(cancellationObservedAfterPromotion);
        Assert.False(provider.CancellationObserved);
        Assert.Equal(0, provider.DuplicateConcurrentTexts);
        Assert.Equal(
            1,
            provider.CompletedTexts["Promoted from claimed batch"]);
        Assert.Equal(1, provider.CompletedTexts["Background remainder one"]);
        Assert.Equal(1, provider.CompletedTexts["Background remainder two"]);
        Assert.Single(provider.AttemptedBatches);
        Assert.Single(provider.SuccessfulBatches);
        Assert.Equal(
            provider.AttemptedBatches.Single(),
            provider.SuccessfulBatches.Single());
    }

    [Fact]
    public async Task CancellationIgnoringOldForegroundCannotCompleteSamePendingItemAfterGenerationReuse()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new CancellationIgnoringGenerationReuseProvider();
        var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 3),
            minimumRequestInterval: TimeSpan.Zero);
        coordinator.AdvanceFocusGeneration(1);

        try
        {
            var blockerOne = coordinator.RequestAsync(
                "dialogue",
                "Generation blocker one",
                priority: TranslationCoordinator.RequestPriority.Background);
            var blockerTwo = coordinator.RequestAsync(
                "dialogue",
                "Generation blocker two",
                priority: TranslationCoordinator.RequestPriority.Background);
            await provider.BackgroundLanesBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var background = coordinator.RequestAsync(
                "dialogue",
                "Same pending item across generations",
                context: "generation-route",
                priority: TranslationCoordinator.RequestPriority.Background);
            var generationOne = coordinator.RequestWithState(
                "dialogue",
                "Same pending item across generations",
                context: "generation-route",
                priority: TranslationCoordinator.RequestPriority.Lookahead,
                focusGeneration: 1);
            Assert.Same(background, generationOne.Completion);
            await provider.GenerationOneStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            coordinator.AdvanceFocusGeneration(2);
            var generationTwo = coordinator.RequestWithState(
                "dialogue",
                "Same pending item across generations",
                context: "generation-route",
                priority: TranslationCoordinator.RequestPriority.Live,
                focusGeneration: 2);
            Assert.Same(background, generationTwo.Completion);
            await provider.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

            provider.EmitLateResult.TrySetResult();
            await provider.LateResultStreamed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(generationTwo.Completion.IsCompleted);

            provider.AllowGenerationOneReturn.TrySetResult();
            Assert.Equal(
                "旧代缓存译文",
                await generationTwo.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, provider.ExactTextCallCount);
            Assert.True(coordinator.CacheHits >= 1);

            provider.ReleaseBackgroundLanes.TrySetResult();
            await Task.WhenAll(blockerOne, blockerTwo).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            provider.EmitLateResult.TrySetResult();
            provider.AllowGenerationOneReturn.TrySetResult();
            provider.ReleaseBackgroundLanes.TrySetResult();
            await coordinator.DisposeAsync();
        }
    }

    [Fact]
    public async Task OldForegroundNonCancellationFailureCannotReleaseReusedGenerationWithNull()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new CancellationIgnoringGenerationReuseProvider(
            failGenerationOneWithCapacityError: true);
        var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 3),
            minimumRequestInterval: TimeSpan.Zero);
        coordinator.AdvanceFocusGeneration(1);

        try
        {
            var blockerOne = coordinator.RequestAsync(
                "dialogue",
                "Generation blocker one",
                priority: TranslationCoordinator.RequestPriority.Background);
            var blockerTwo = coordinator.RequestAsync(
                "dialogue",
                "Generation blocker two",
                priority: TranslationCoordinator.RequestPriority.Background);
            await provider.BackgroundLanesBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var background = coordinator.RequestAsync(
                "dialogue",
                "Same pending item fails after reuse",
                context: "generation-failure-route",
                priority: TranslationCoordinator.RequestPriority.Background);
            var generationOne = coordinator.RequestWithState(
                "dialogue",
                "Same pending item fails after reuse",
                context: "generation-failure-route",
                priority: TranslationCoordinator.RequestPriority.Lookahead,
                focusGeneration: 1);
            Assert.Same(background, generationOne.Completion);
            await provider.GenerationOneStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            coordinator.AdvanceFocusGeneration(2);
            var generationTwo = coordinator.RequestWithState(
                "dialogue",
                "Same pending item fails after reuse",
                context: "generation-failure-route",
                priority: TranslationCoordinator.RequestPriority.Live,
                focusGeneration: 2);
            Assert.Same(background, generationTwo.Completion);
            await provider.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

            provider.EmitLateResult.TrySetResult();
            await provider.GenerationTwoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(
                "第二代恢复译文",
                await generationTwo.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, provider.ExactTextCallCount);

            provider.ReleaseBackgroundLanes.TrySetResult();
            await Task.WhenAll(blockerOne, blockerTwo).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            provider.EmitLateResult.TrySetResult();
            provider.AllowGenerationOneReturn.TrySetResult();
            provider.ReleaseBackgroundLanes.TrySetResult();
            await coordinator.DisposeAsync();
        }
    }

    [Fact]
    public async Task OldBatchFinalizationCannotCompleteANewerGenerationForTheSameExactKey()
    {
        using var temporary = new TemporaryDirectory();
        var cache = new TranslationCache(Path.Combine(temporary.Path, "translations.json"));
        var provider = new GenerationRaceProvider();
        await using var coordinator = new TranslationCoordinator(
            cache,
            provider,
            Settings(parallelism: 2),
            minimumRequestInterval: TimeSpan.Zero);

        var first = coordinator.RequestAsync(
            "dialogue",
            "Same generation key",
            priority: TranslationCoordinator.RequestPriority.Background);
        await provider.FirstStreamed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("第一代", await first.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(cache.Remove("en", "zh-CN", "dialogue", "", "Same generation key"));

        var second = coordinator.RequestAsync(
            "dialogue",
            "Same generation key",
            priority: TranslationCoordinator.RequestPriority.Live);
        await provider.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        provider.ReleaseFirstTurn.TrySetResult();
        await provider.FirstTurnReturned.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(100);
        Assert.False(second.IsCompleted);

        provider.ReleaseSecondTurn.TrySetResult();
        Assert.Equal("第二代", await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, provider.CallCount);
    }

    [Fact]
    public async Task SecondCacheCheckClosesMissThenPriorStreamCompletesRace()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new CacheRecheckProvider();
        var secondMissObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSecondMiss = new ManualResetEventSlim();
        var misses = 0;
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 2),
            minimumRequestInterval: TimeSpan.Zero,
            initialCacheMissObserved: _ =>
            {
                if (Interlocked.Increment(ref misses) != 2)
                {
                    return;
                }

                secondMissObserved.TrySetResult();
                releaseSecondMiss.Wait(TimeSpan.FromSeconds(5));
            });

        var first = coordinator.RequestAsync("dialogue", "Cache race");
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Task.Run(async () =>
            await coordinator.RequestAsync("dialogue", "Cache race"));
        await secondMissObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        provider.Release.TrySetResult();
        Assert.Equal("竞态缓存译文", await first.WaitAsync(TimeSpan.FromSeconds(5)));
        releaseSecondMiss.Set();
        Assert.Equal("竞态缓存译文", await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, provider.CallCount);
    }

    [Fact]
    public async Task DisposeFlushesAlreadyAcceptedStreamingTranslationEvenWhenTurnIsCancelled()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var provider = new OneThenWaitProvider();
        var coordinator = new TranslationCoordinator(
            new TranslationCache(path),
            provider,
            Settings(parallelism: 1),
            minimumRequestInterval: TimeSpan.Zero);

        var request = coordinator.RequestAsync("dialogue", "Persist before cancel");
        Assert.Equal("取消前已接受", await request.WaitAsync(TimeSpan.FromSeconds(5)));
        await coordinator.DisposeAsync();

        var reloaded = new TranslationCache(path);
        Assert.True(reloaded.TryGet(
            "en", "zh-CN", "dialogue", "Persist before cancel", out var persisted));
        Assert.Equal("取消前已接受", persisted);
    }

    [Fact]
    public async Task BridgeCorrelatesApplyAcknowledgementWithoutTextAndSuppressesBackgroundCacheNoise()
    {
        using var temporary = new TemporaryDirectory();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            new ScriptedProvider(_ => null),
            Settings(parallelism: 1),
            minimumRequestInterval: TimeSpan.Zero);
        await using var server = new BridgeServer(coordinator);
        var debug = new ConcurrentQueue<string>();
        var status = new ConcurrentQueue<string>();
        server.DebugMessage += debug.Enqueue;
        server.StatusChanged += status.Enqueue;
        var port = server.Start();

        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(
            stream,
            new System.Text.UTF8Encoding(false),
            leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        await writer.WriteLineAsync(
            "{\"type\":\"lookup\",\"id\":\"live-1\",\"kind\":\"dialogue\",\"text\":\"Apply one\",\"priority\":\"live\"}");
        Assert.Contains(
            "\"id\":\"live-1\"",
            await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)),
            StringComparison.Ordinal);
        await writer.WriteLineAsync(
            "{\"type\":\"translation_applied\",\"id\":\"live-1\",\"status\":\"applied\",\"applied\":1,\"total\":1}");
        await WaitUntilAsync(() => debug.Any(value => value.Contains("画面已应用", StringComparison.Ordinal)));

        await writer.WriteLineAsync(
            "{\"type\":\"lookup\",\"id\":\"live-2\",\"kind\":\"dialogue\",\"text\":\"Apply two\",\"priority\":\"live\"}");
        Assert.Contains(
            "\"id\":\"live-2\"",
            await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)),
            StringComparison.Ordinal);
        await writer.WriteLineAsync(
            "{\"type\":\"translation_applied\",\"id\":\"live-2\",\"status\":\"unbound\",\"reason\":\"dialogue changed\"}");
        await WaitUntilAsync(() => status.Any(value => value.Contains("未绑定", StringComparison.Ordinal)));

        await writer.WriteLineAsync(
            "{\"type\":\"lookup\",\"id\":\"background-cache\",\"kind\":\"dialogue\",\"text\":\"Prefetch only\",\"priority\":\"background\"}");
        Assert.Contains(
            "\"id\":\"background-cache\"",
            await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)),
            StringComparison.Ordinal);
        var statusCountBeforeCacheAck = status.Count;
        await writer.WriteLineAsync(
            "{\"type\":\"translation_applied\",\"id\":\"background-cache\",\"status\":\"unbound\",\"reason\":\"cache\",\"total\":0}");
        await WaitUntilAsync(() => debug.Any(value => value.Contains("ID=background-cache", StringComparison.Ordinal)));
        Assert.Equal(statusCountBeforeCacheAck, status.Count);

        await writer.WriteLineAsync(
            "{\"type\":\"lookup\",\"id\":\"recover\",\"kind\":\"dialogue\",\"text\":\"Retry the widget\",\"priority\":\"live\"}");
        Assert.Contains(
            "\"id\":\"recover\"",
            await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)),
            StringComparison.Ordinal);
        await writer.WriteLineAsync(
            "{\"type\":\"translation_applied\",\"id\":\"recover\",\"kind\":\"dialogue\",\"status\":\"failed\",\"reason\":\"set_text_failed\",\"retryable\":true,\"failed\":1,\"total\":1}");
        await WaitUntilAsync(() => debug.Any(value => value.Contains("ID=recover", StringComparison.Ordinal)
            && value.Contains("应用失败", StringComparison.Ordinal)));
        await writer.WriteLineAsync(
            "{\"type\":\"translation_applied\",\"id\":\"recover\",\"kind\":\"dialogue\",\"status\":\"applied\",\"applied\":1,\"total\":1}");
        await WaitUntilAsync(() => debug.Any(value => value.Contains("ID=recover", StringComparison.Ordinal)
            && value.Contains("画面已应用", StringComparison.Ordinal)));
        await WaitUntilAsync(() => status.Any(value => value.Contains("重试写入成功", StringComparison.Ordinal)));

        await writer.WriteLineAsync(
            "{\"type\":\"translation_applied\",\"id\":\"not-sent\",\"status\":\"applied\"}");
        await WaitUntilAsync(() => debug.Any(value => value.Contains("未关联或重复", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task BridgeLookupPriorityPromotesAlreadyQueuedBackgroundLookup()
    {
        using var temporary = new TemporaryDirectory();
        var provider = new PriorityProbeProvider();
        await using var coordinator = new TranslationCoordinator(
            new TranslationCache(Path.Combine(temporary.Path, "translations.json")),
            provider,
            Settings(parallelism: 2),
            minimumRequestInterval: TimeSpan.Zero);
        await using var server = new BridgeServer(coordinator);
        var port = server.Start();

        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(
            stream,
            new System.Text.UTF8Encoding(false),
            leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };

        await writer.WriteLineAsync(
            "{\"type\":\"lookup\",\"id\":\"blocker\",\"kind\":\"dialogue\",\"text\":\"Background blocker\",\"priority\":\"background\"}");
        await provider.BackgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await writer.WriteLineAsync(
            "{\"type\":\"lookup\",\"id\":\"target\",\"kind\":\"dialogue\",\"text\":\"Protocol promotion\",\"priority\":\"background\"}");
        await writer.WriteLineAsync(
            "{\"type\":\"lookup_priority\",\"id\":\"target\",\"kind\":\"dialogue\",\"text\":\"Protocol promotion\",\"priority\":\"live\"}");

        var targetResponse = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("\"id\":\"target\"", targetResponse, StringComparison.Ordinal);
        Assert.Equal(1, provider.Calls.Count(value => value == "Protocol promotion"));

        provider.ReleaseBackground.TrySetResult();
        var blockerResponse = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("\"id\":\"blocker\"", blockerResponse, StringComparison.Ordinal);
    }

    private static AppSettings Settings(int parallelism) => new()
    {
        PrimaryTranslationEngine = "test",
        SourceLanguage = "en",
        TargetLanguage = "zh-CN",
        WorkerParallelism = parallelism,
    };

    private sealed class BlockingProvider : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        private readonly int _expectedConcurrentCalls;
        private readonly TaskCompletionSource<bool> _expectedConcurrencyReached = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        private int _callCount;
        private int _maximumObservedConcurrency;

        public BlockingProvider(int expectedConcurrentCalls)
        {
            _expectedConcurrentCalls = expectedConcurrentCalls;
        }

        public string DisplayName => "blocking-test-provider";

        public int MaximumBatchItems => 1;

        public long MaximumBatchUtf8Bytes => 1024 * 1024;

        public int CallCount => Volatile.Read(ref _callCount);

        public int MaximumObservedConcurrency => Volatile.Read(ref _maximumObservedConcurrency);

        public Task ExpectedConcurrencyReached => _expectedConcurrencyReached.Task;

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
            items,
            settings,
            progress,
            itemCompleted: null,
            cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            var active = Interlocked.Increment(ref _active);
            UpdateMaximum(active);
            if (active >= _expectedConcurrentCalls)
            {
                _expectedConcurrencyReached.TrySetResult(true);
            }

            try
            {
                await _release.Task.WaitAsync(cancellationToken);
                var result = items.ToDictionary(
                    item => item.Id,
                    item => "译：" + item.Text,
                    StringComparer.Ordinal);
                foreach (var pair in result)
                {
                    itemCompleted?.Invoke(new TranslationProviderItem(pair.Key, pair.Value));
                }

                return result;
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public void Release() => _release.TrySetResult(true);

        private void UpdateMaximum(int observed)
        {
            while (true)
            {
                var current = Volatile.Read(ref _maximumObservedConcurrency);
                if (observed <= current
                    || Interlocked.CompareExchange(
                        ref _maximumObservedConcurrency,
                        observed,
                        current) == current)
                {
                    return;
                }
            }
        }
    }

    private sealed class ScriptedProvider : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        private readonly Func<int, Exception?> _failureForCall;
        private int _callCount;

        public ScriptedProvider(Func<int, Exception?> failureForCall)
        {
            _failureForCall = failureForCall;
        }

        public string DisplayName => "scripted-test-provider";

        public int MaximumBatchItems => 1;

        public long MaximumBatchUtf8Bytes => 1024 * 1024;

        public int CallCount => Volatile.Read(ref _callCount);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
            items,
            settings,
            progress,
            itemCompleted: null,
            cancellationToken);

        public Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var call = Interlocked.Increment(ref _callCount);
            if (_failureForCall(call) is { } failure)
            {
                return Task.FromException<IReadOnlyDictionary<string, string>>(failure);
            }

            var result = items.ToDictionary(
                item => item.Id,
                item => "译：" + item.Text,
                StringComparer.Ordinal);
            foreach (var pair in result)
            {
                itemCompleted?.Invoke(new TranslationProviderItem(pair.Key, pair.Value));
            }

            return Task.FromResult<IReadOnlyDictionary<string, string>>(result);
        }
    }

    private sealed class ForegroundOrderProvider : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        public string DisplayName => "foreground-order";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public ConcurrentQueue<string> Calls { get; } = new();
        public TaskCompletionSource BlockerStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseBlocker { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LiveStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LookaheadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseHelpers { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items, settings, progress, null, cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            var text = items.Single().Text;
            Calls.Enqueue(text);
            if (text == "Foreground blocker")
            {
                BlockerStarted.TrySetResult();
                await ReleaseBlocker.Task.WaitAsync(cancellationToken);
            }
            else if (text == "Live first")
            {
                LiveStarted.TrySetResult();
                await ReleaseHelpers.Task.WaitAsync(cancellationToken);
            }
            else if (text == "Lookahead later")
            {
                LookaheadStarted.TrySetResult();
                await ReleaseHelpers.Task.WaitAsync(cancellationToken);
            }

            var translation = "译：" + text;
            itemCompleted?.Invoke(new TranslationProviderItem(items.Single().Id, translation));
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [items.Single().Id] = translation,
            };
        }
    }

    private sealed class FocusCancellationProvider : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        private int _active;
        private int _maximumObservedConcurrency;

        public string DisplayName => "focus-cancellation";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public ConcurrentQueue<string> Calls { get; } = new();
        public TaskCompletionSource ObsoleteStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ObsoleteCancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MaximumObservedConcurrency => Volatile.Read(ref _maximumObservedConcurrency);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items, settings, progress, null, cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            var text = items.Single().Text;
            Calls.Enqueue(text);
            var active = Interlocked.Increment(ref _active);
            UpdateMaximum(active);
            try
            {
                if (text == "Obsolete lookahead")
                {
                    ObsoleteStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        ObsoleteCancelled.TrySetResult();
                        throw;
                    }
                }

                var translation = "译：" + text;
                itemCompleted?.Invoke(new TranslationProviderItem(items.Single().Id, translation));
                return new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [items.Single().Id] = translation,
                };
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private void UpdateMaximum(int observed)
        {
            while (true)
            {
                var current = Volatile.Read(ref _maximumObservedConcurrency);
                if (observed <= current
                    || Interlocked.CompareExchange(
                        ref _maximumObservedConcurrency,
                        observed,
                        current) == current)
                {
                    return;
                }
            }
        }
    }

    private sealed class PriorityProbeProvider : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        public string DisplayName => "priority-probe";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public ConcurrentQueue<string> Calls { get; } = new();
        public TaskCompletionSource BackgroundStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseBackground { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items, settings, progress, null, cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            var text = items.Single().Text;
            Calls.Enqueue(text);
            if (text == "Background blocker")
            {
                BackgroundStarted.TrySetResult();
                await ReleaseBackground.Task.WaitAsync(cancellationToken);
            }

            var translation = "译：" + text;
            itemCompleted?.Invoke(new TranslationProviderItem(items.Single().Id, translation));
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [items.Single().Id] = translation,
            };
        }
    }

    private sealed class ClaimedBatchPromotionProvider :
        IStreamingTranslationProvider,
        ITranslationProviderCapacity
    {
        private readonly ConcurrentDictionary<string, byte> _activeTexts = new(StringComparer.Ordinal);
        private int _cancellationObserved;
        private int _duplicateConcurrentTexts;

        public string DisplayName => "claimed-batch-promotion";
        public int MaximumBatchItems => 3;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public int DuplicateConcurrentTexts => Volatile.Read(ref _duplicateConcurrentTexts);
        public bool CancellationObserved => Volatile.Read(ref _cancellationObserved) != 0;
        public ConcurrentQueue<string[]> AttemptedBatches { get; } = new();
        public ConcurrentQueue<string[]> SuccessfulBatches { get; } = new();
        public ConcurrentDictionary<string, int> CompletedTexts { get; } = new(StringComparer.Ordinal);
        public TaskCompletionSource ClaimedBatchStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseClaimedBatch { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items,
                settings,
                progress,
                itemCompleted: null,
                cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            var texts = items.Select(item => item.Text).ToArray();
            var ownedTexts = new List<string>(texts.Length);
            foreach (var text in texts)
            {
                if (_activeTexts.TryAdd(text, 0))
                {
                    ownedTexts.Add(text);
                }
                else
                {
                    Interlocked.Increment(ref _duplicateConcurrentTexts);
                }
            }

            AttemptedBatches.Enqueue(texts);
            try
            {
                using var registration = cancellationToken.Register(
                    () => Volatile.Write(ref _cancellationObserved, 1));
                ClaimedBatchStarted.TrySetResult();
                await ReleaseClaimedBatch.Task;

                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var item in items)
                {
                    var translation = "译：" + item.Text;
                    result[item.Id] = translation;
                    CompletedTexts.AddOrUpdate(item.Text, 1, static (_, count) => count + 1);
                    itemCompleted?.Invoke(new TranslationProviderItem(item.Id, translation));
                }

                SuccessfulBatches.Enqueue(texts);
                return result;
            }
            finally
            {
                foreach (var text in ownedTexts)
                {
                    _activeTexts.TryRemove(text, out _);
                }
            }
        }
    }

    private sealed class SingleLiveProbeProvider :
        IStreamingTranslationProvider,
        ITranslationProviderCapacity
    {
        public string DisplayName => "single-live-probe";
        public int MaximumBatchItems => 150;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public string[] StartedBatch { get; private set; } = [];
        public ConcurrentQueue<string[]> AttemptedBatches { get; } = new();
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items,
                settings,
                progress,
                itemCompleted: null,
                cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            StartedBatch = items.Select(item => item.Text).ToArray();
            AttemptedBatches.Enqueue(StartedBatch);
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);

            var result = items.ToDictionary(
                item => item.Id,
                item => "译：" + item.Text,
                StringComparer.Ordinal);
            foreach (var item in items)
            {
                itemCompleted?.Invoke(new TranslationProviderItem(item.Id, result[item.Id]));
            }

            return result;
        }
    }

    private sealed class StreamingHorizonProvider :
        IStreamingTranslationProvider,
        ITranslationProviderCapacity
    {
        private readonly int _expectedForegroundConcurrency;
        private int _activeForegroundCalls;

        public StreamingHorizonProvider(int expectedForegroundConcurrency)
        {
            _expectedForegroundConcurrency = expectedForegroundConcurrency;
        }

        public string DisplayName => "streaming-horizon";
        public int MaximumBatchItems => 150;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public ConcurrentQueue<string[]> AttemptedBatches { get; } = new();
        public TaskCompletionSource ExpectedForegroundConcurrencyReached { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseForeground { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items,
                settings,
                progress,
                itemCompleted: null,
                cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            var texts = items.Select(item => item.Text).ToArray();
            AttemptedBatches.Enqueue(texts);
            var isForeground = texts.All(text =>
                text == "Current playback head"
                || text.StartsWith("Near future ", StringComparison.Ordinal));
            if (isForeground)
            {
                if (Interlocked.Increment(ref _activeForegroundCalls)
                    == _expectedForegroundConcurrency)
                {
                    ExpectedForegroundConcurrencyReached.TrySetResult();
                }

                try
                {
                    await ReleaseForeground.Task.WaitAsync(cancellationToken);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeForegroundCalls);
                }
            }

            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                var translation = "译：" + item.Text;
                result[item.Id] = translation;
                itemCompleted?.Invoke(new TranslationProviderItem(item.Id, translation));
            }

            return result;
        }
    }

    private sealed class ForegroundGateProvider :
        IStreamingTranslationProvider,
        ITranslationProviderCapacity
    {
        private int _initialBackgroundsStarted;

        public string DisplayName => "foreground-gate";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public TaskCompletionSource InitialBackgroundsStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseInitialBackgrounds { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LiveStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseLive { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DeferredBackgroundStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items,
                settings,
                progress,
                itemCompleted: null,
                cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            var item = items.Single();
            switch (item.Text)
            {
                case "Initial background one":
                case "Initial background two":
                    if (Interlocked.Increment(ref _initialBackgroundsStarted) == 2)
                    {
                        InitialBackgroundsStarted.TrySetResult();
                    }

                    await ReleaseInitialBackgrounds.Task.WaitAsync(cancellationToken);
                    break;

                case "Live foreground blocker":
                    LiveStarted.TrySetResult();
                    await ReleaseLive.Task.WaitAsync(cancellationToken);
                    break;

                case "Deferred background":
                    DeferredBackgroundStarted.TrySetResult();
                    break;
            }

            var translation = "译：" + item.Text;
            itemCompleted?.Invoke(new TranslationProviderItem(item.Id, translation));
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [item.Id] = translation,
            };
        }
    }

    private sealed class CancellationIgnoringGenerationReuseProvider :
        IStreamingTranslationProvider,
        ITranslationProviderCapacity
    {
        private readonly bool _failGenerationOneWithCapacityError;
        private int _blockersStarted;
        private int _exactTextCallCount;

        public CancellationIgnoringGenerationReuseProvider(
            bool failGenerationOneWithCapacityError = false)
        {
            _failGenerationOneWithCapacityError = failGenerationOneWithCapacityError;
        }

        public string DisplayName => "cancellation-ignoring-generation-reuse";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public int ExactTextCallCount => Volatile.Read(ref _exactTextCallCount);
        public TaskCompletionSource BackgroundLanesBlocked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseBackgroundLanes { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource GenerationOneStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource GenerationTwoStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource EmitLateResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LateResultStreamed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowGenerationOneReturn { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items, settings, progress, null, cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            var item = items.Single();
            if (item.Text.StartsWith("Generation blocker ", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _blockersStarted) == 2)
                {
                    BackgroundLanesBlocked.TrySetResult();
                }

                await ReleaseBackgroundLanes.Task.WaitAsync(cancellationToken);
                var blockerTranslation = "译：" + item.Text;
                itemCompleted?.Invoke(new TranslationProviderItem(item.Id, blockerTranslation));
                return new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [item.Id] = blockerTranslation,
                };
            }

            var exactCall = Interlocked.Increment(ref _exactTextCallCount);
            if (exactCall > 1)
            {
                GenerationTwoStarted.TrySetResult();
                itemCompleted?.Invoke(new TranslationProviderItem(item.Id, "第二代恢复译文"));
                return new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [item.Id] = "第二代恢复译文",
                };
            }

            using var registration = cancellationToken.Register(
                () => CancellationObserved.TrySetResult());
            GenerationOneStarted.TrySetResult();

            // This old foreground request ignores its cancelled token so the
            // coordinator must reject direct delivery by schedule version.
            await EmitLateResult.Task;
            if (_failGenerationOneWithCapacityError)
            {
                throw new TranslationProviderException(
                    "old generation capacity failure",
                    isTransient: false,
                    errorCode: "TEST_CAPACITY",
                    isCapacityError: true);
            }

            itemCompleted?.Invoke(new TranslationProviderItem(item.Id, "旧代缓存译文"));
            LateResultStreamed.TrySetResult();
            await AllowGenerationOneReturn.Task;
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [item.Id] = "旧代缓存译文",
            };
        }
    }

    private sealed class GenerationRaceProvider : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        private int _callCount;

        public string DisplayName => "generation-race";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public int CallCount => Volatile.Read(ref _callCount);
        public TaskCompletionSource FirstStreamed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstTurn { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstTurnReturned { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecondTurn { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items, settings, progress, null, cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            var translation = call == 1 ? "第一代" : "第二代";
            if (call == 1)
            {
                itemCompleted?.Invoke(new TranslationProviderItem(items.Single().Id, translation));
                FirstStreamed.TrySetResult();
                await ReleaseFirstTurn.Task.WaitAsync(cancellationToken);
                FirstTurnReturned.TrySetResult();
            }
            else
            {
                SecondStarted.TrySetResult();
                await ReleaseSecondTurn.Task.WaitAsync(cancellationToken);
                itemCompleted?.Invoke(new TranslationProviderItem(items.Single().Id, translation));
            }

            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [items.Single().Id] = translation,
            };
        }
    }

    private sealed class OneThenWaitProvider : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        public string DisplayName => "one-then-wait";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items, settings, progress, null, cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            itemCompleted?.Invoke(new TranslationProviderItem(items.Single().Id, "取消前已接受"));
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new Dictionary<string, string>();
        }
    }

    private sealed class CacheRecheckProvider : IStreamingTranslationProvider, ITranslationProviderCapacity
    {
        private int _callCount;

        public string DisplayName => "cache-recheck";
        public int MaximumBatchItems => 1;
        public long MaximumBatchUtf8Bytes => 1024 * 1024;
        public int CallCount => Volatile.Read(ref _callCount);
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            CancellationToken cancellationToken) => TranslateStreamingAsync(
                items, settings, progress, null, cancellationToken);

        public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
            IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,
            Action<TranslationRequestProgress>? progress,
            Action<TranslationProviderItem>? itemCompleted,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            itemCompleted?.Invoke(new TranslationProviderItem(items.Single().Id, "竞态缓存译文"));
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [items.Single().Id] = "竞态缓存译文",
            };
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for the expected event.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "en-cn-parallel-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
            }
        }
    }
}
