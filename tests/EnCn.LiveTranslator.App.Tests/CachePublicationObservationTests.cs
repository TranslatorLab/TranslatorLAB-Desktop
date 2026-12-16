using System.Collections.Concurrent;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CachePublicationObservationTests
{
    [Fact]
    public void SnapshotContainsOnlyDisplayableExactKeysForTheRequestedLanguagePair()
    {
        var cache = CreateCache();
        cache.InstallSharedUi("en", "zh-CN");
        Publish(cache, "Hello", "你好", TranslationResultQuality.MachineDraft, context: "scene-a");
        Publish(cache, "Hello", "您好", context: "scene-b");
        Publish(cache, "Hello", "问好", kind: "menu", context: "scene-a");
        Publish(cache, "Anna", "安娜", kind: "name", context: "scene-a");
        Publish(cache, "Anna", "安娜", kind: "name", context: "scene-b");
        Publish(cache, "Empty", " \t ");
        cache.Set("ja", "zh-CN", "dialogue", "Hello", "其他源语言");
        cache.Set("en", "fr", "dialogue", "Hello", "Bonjour");
        cache.Set("en", "zh-CN-extra", "dialogue", "Hello", "其他目标语言");
        var notifications = new List<CacheTranslationPublication>();

        using var observation = cache.SubscribeDisplayableTranslations("en", "zh-CN", notifications.Add);

        Assert.True(observation.InitiallyDisplayableKeys.SetEquals(new[]
        {
            Key("Hello", context: "scene-a"),
            Key("Hello", context: "scene-b"),
            Key("Hello", kind: "menu", context: "scene-a"),
            Key("Anna", kind: "name"),
        }));
        Assert.Empty(notifications);
        Assert.True(observation.InitiallyRefinedKeys.SetEquals(new[]
        {
            Key("Hello", context: "scene-b"),
            Key("Hello", kind: "menu", context: "scene-a"),
            Key("Anna", kind: "name"),
        }));
        Assert.True(observation.MutationVersion > 0);
        Assert.True(cache.TryGetEntry("en", "zh-CN", "ui", "menu:save", "Save", out var shared));
        Assert.Equal(TranslationResultQuality.Curated, shared.Quality);
        Assert.DoesNotContain(Key("Save", kind: "ui"), observation.InitiallyDisplayableKeys);
        Assert.DoesNotContain(Key("Save", kind: "ui"), observation.InitiallyRefinedKeys);
    }

    [Fact]
    public void SubscriptionReceivesFirstPublicationAndFiltersOtherLanguagePairs()
    {
        var cache = CreateCache();
        var notifications = new List<CacheTranslationPublication>();
        using var observation = cache.SubscribeDisplayableTranslations("en", "zh-CN", notifications.Add);

        var result = Publish(cache, "Hello", "你好", TranslationResultQuality.MachineDraft);
        cache.Set("en", "fr", "dialogue", "Hello", "Bonjour");
        cache.Set("en", "zh-CN-extra", "dialogue", "Hello", "其他目标语言");

        Assert.Empty(observation.InitiallyDisplayableKeys);
        Assert.True(result.StateChanged);
        var publication = Assert.Single(notifications);
        Assert.Equal(Key("Hello"), publication.Key);
        Assert.True(publication.IsDisplayable);
        Assert.Equal(TranslationResultQuality.MachineDraft, publication.Quality);
        Assert.True(publication.MutationVersion > observation.MutationVersion);
    }

    [Fact]
    public void QualityOnlyUpgradeAdvancesMutationVersionWithoutAdvancingContentRevision()
    {
        var cache = CreateCache();
        var notifications = new List<CacheTranslationPublication>();
        using var observation = cache.SubscribeDisplayableTranslations("en", "zh-CN", notifications.Add);

        var draft = Publish(cache, "Hello", "你好", TranslationResultQuality.MachineDraft);
        var final = Publish(cache, "Hello", "你好", TranslationResultQuality.CodexFinal);
        var duplicate = Publish(cache, "Hello", "你好", TranslationResultQuality.CodexFinal);
        var rejected = Publish(cache, "Hello", "草稿", TranslationResultQuality.MachineDraft);

        Assert.True(final.StateChanged);
        Assert.False(final.TextChanged);
        Assert.Equal(draft.Revision, final.Revision);
        Assert.False(duplicate.StateChanged);
        Assert.False(rejected.CandidateAccepted);
        Assert.Equal(2, notifications.Count);
        Assert.All(notifications, publication => Assert.True(publication.IsDisplayable));
        Assert.Equal(TranslationResultQuality.MachineDraft, notifications[0].Quality);
        Assert.Equal(TranslationResultQuality.CodexFinal, notifications[1].Quality);
        Assert.True(notifications[1].MutationVersion > notifications[0].MutationVersion);
    }

    [Fact]
    public void InsertIfAbsentAndRemovalNotifyOnlyActualChanges()
    {
        var cache = CreateCache();
        var notifications = new List<CacheTranslationPublication>();
        using var observation = cache.SubscribeDisplayableTranslations("en", "zh-CN", notifications.Add);

        Assert.True(cache.TrySetIfAbsent("en", "zh-CN", "dialogue", "scene", "Hello", "你好"));
        Assert.False(cache.TrySetIfAbsent("en", "zh-CN", "dialogue", "scene", "Hello", "另一个译文"));
        Assert.True(cache.Remove("en", "zh-CN", "dialogue", "scene", "Hello"));
        Assert.False(cache.Remove("en", "zh-CN", "dialogue", "scene", "Hello"));

        Assert.Equal(2, notifications.Count);
        Assert.All(notifications, publication => Assert.Equal(Key("Hello", context: "scene"), publication.Key));
        Assert.True(notifications[0].IsDisplayable);
        Assert.Equal(TranslationResultQuality.CodexFinal, notifications[0].Quality);
        Assert.False(notifications[1].IsDisplayable);
        Assert.Null(notifications[1].Quality);
        Assert.True(notifications[1].MutationVersion > notifications[0].MutationVersion);
        using var afterRemoval = cache.SubscribeDisplayableTranslations("en", "zh-CN", _ => { });
        Assert.Empty(afterRemoval.InitiallyDisplayableKeys);
        Assert.Empty(afterRemoval.InitiallyRefinedKeys);
    }

    [Fact]
    public void BlankReplacementNotifiesThatTheEntryIsNoLongerDisplayable()
    {
        var cache = CreateCache();
        Publish(cache, "Hello", "你好");
        var notifications = new List<CacheTranslationPublication>();
        using var observation = cache.SubscribeDisplayableTranslations("en", "zh-CN", notifications.Add);

        var result = Publish(cache, "Hello", " \t ");

        Assert.True(result.StateChanged);
        var publication = Assert.Single(notifications);
        Assert.False(publication.IsDisplayable);
        Assert.Equal(TranslationResultQuality.CodexFinal, publication.Quality);
        Assert.Contains(Key("Hello"), observation.InitiallyDisplayableKeys);
        using var afterReplacement = cache.SubscribeDisplayableTranslations("en", "zh-CN", _ => { });
        Assert.Empty(afterReplacement.InitiallyDisplayableKeys);
        Assert.Empty(afterReplacement.InitiallyRefinedKeys);
    }

    [Fact]
    public void CuratedEntryIsIncludedInBothInitialQualitySets()
    {
        var cache = CreateCache();
        Publish(cache, "Hello", "你好", TranslationResultQuality.Curated);

        using var observation = cache.SubscribeDisplayableTranslations("en", "zh-CN", _ => { });

        Assert.Equal(Key("Hello"), Assert.Single(observation.InitiallyDisplayableKeys));
        Assert.Equal(Key("Hello"), Assert.Single(observation.InitiallyRefinedKeys));
    }

    [Fact]
    public void DisposeUnsubscribesOnlyItsOwnObserverAndIsIdempotent()
    {
        var cache = CreateCache();
        var firstNotifications = new List<CacheTranslationPublication>();
        var secondNotifications = new List<CacheTranslationPublication>();
        var first = cache.SubscribeDisplayableTranslations("en", "zh-CN", firstNotifications.Add);
        using var second = cache.SubscribeDisplayableTranslations("en", "zh-CN", secondNotifications.Add);

        first.Dispose();
        first.Dispose();
        Publish(cache, "Hello", "你好");

        Assert.Empty(firstNotifications);
        Assert.Single(secondNotifications);
    }

    [Fact]
    public void ThrowingObserverDoesNotBreakWritesOrOtherObservers()
    {
        var cache = CreateCache();
        using var throwing = cache.SubscribeDisplayableTranslations("en", "zh-CN", _ =>
            throw new InvalidOperationException("The statistics observer failed."));
        var notifications = new List<CacheTranslationPublication>();
        using var working = cache.SubscribeDisplayableTranslations("en", "zh-CN", notifications.Add);

        Assert.True(Publish(cache, "Hello", "你好").CandidateAccepted);
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "Hello", out var translated));
        Assert.Equal("你好", translated);
        Assert.True(cache.TrySetIfAbsent("en", "zh-CN", "dialogue", "", "World", "世界"));
        Assert.True(cache.Remove("en", "zh-CN", "dialogue", "", "Hello"));
        Assert.Equal(3, notifications.Count);
    }

    [Fact]
    public async Task SubscriptionSnapshotCoversAnOlderPublicationWhoseNotificationIsStillBlocked()
    {
        var cache = CreateCache();
        using var observerEntered = new ManualResetEventSlim();
        using var releaseObserver = new ManualResetEventSlim();
        using var blocking = cache.SubscribeDisplayableTranslations("en", "zh-CN", publication =>
        {
            if (publication.Key == Key("Hello"))
            {
                observerEntered.Set();
                releaseObserver.Wait(TimeSpan.FromSeconds(10));
            }
        });
        var firstWrite = Task.Run(() => Publish(cache, "Hello", "你好"));
        CacheTranslationObservation? laterObservation = null;
        var laterNotifications = new ConcurrentQueue<CacheTranslationPublication>();
        try
        {
            Assert.True(observerEntered.Wait(TimeSpan.FromSeconds(5)));
            // This must finish while the older callback is blocked: callbacks
            // run outside the cache gate, and the snapshot already has Hello.
            laterObservation = await Task.Run(() => cache.SubscribeDisplayableTranslations(
                "en", "zh-CN", laterNotifications.Enqueue)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(Key("Hello"), laterObservation.InitiallyDisplayableKeys);
        }
        finally
        {
            releaseObserver.Set();
            await firstWrite.WaitAsync(TimeSpan.FromSeconds(5));
        }

        using (laterObservation)
        {
            Assert.Empty(laterNotifications);
            Publish(cache, "World", "世界");
            var publication = Assert.Single(laterNotifications);
            Assert.Equal(Key("World"), publication.Key);
            Assert.True(publication.MutationVersion > laterObservation!.MutationVersion);
        }
    }

    [Fact]
    public async Task ConcurrentNotificationsCarryMutationOrderEvenWhenCallbacksArriveOutOfOrder()
    {
        var cache = CreateCache();
        using var firstObserverEntered = new ManualResetEventSlim();
        using var releaseFirstObserver = new ManualResetEventSlim();
        using var blocking = cache.SubscribeDisplayableTranslations("en", "zh-CN", publication =>
        {
            if (publication.MutationVersion == 1)
            {
                firstObserverEntered.Set();
                releaseFirstObserver.Wait(TimeSpan.FromSeconds(10));
            }
        });
        var notifications = new ConcurrentQueue<CacheTranslationPublication>();
        using var observation = cache.SubscribeDisplayableTranslations("en", "zh-CN", notifications.Enqueue);
        var firstWrite = Task.Run(() => Publish(cache, "Hello", "你好", TranslationResultQuality.MachineDraft));
        try
        {
            Assert.True(firstObserverEntered.Wait(TimeSpan.FromSeconds(5)));
            await Task.Run(() => Publish(cache, "Hello", "你好", TranslationResultQuality.CodexFinal))
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseFirstObserver.Set();
            await firstWrite.WaitAsync(TimeSpan.FromSeconds(5));
        }

        var received = notifications.ToArray();
        Assert.Equal(2, received.Length);
        Assert.Equal(Key("Hello"), received[0].Key);
        Assert.Equal(received[0].Key, received[1].Key);
        Assert.True(received[0].MutationVersion > received[1].MutationVersion);
    }

    private static TranslationCache CreateCache() => new(System.IO.Path.Combine(
        System.IO.Path.GetTempPath(),
        "en-cn-cache-observation-tests-" + Guid.NewGuid().ToString("N"),
        "translations.json"));

    private static string Key(string sourceText, string kind = "dialogue", string context = "") =>
        TranslationCache.Key("en", "zh-CN", kind, context, sourceText);

    private static CachePublishResult Publish(
        TranslationCache cache,
        string sourceText,
        string translation,
        TranslationResultQuality quality = TranslationResultQuality.CodexFinal,
        string kind = "dialogue",
        string context = "") => cache.Publish(
            "en", "zh-CN", kind, context, sourceText, translation, quality, replaceEqualQuality: true);
}
