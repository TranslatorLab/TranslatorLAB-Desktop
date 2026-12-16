using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CachePublicationTests
{
    [Fact]
    public async Task CacheRevisionSurvivesRestartAndUsesStablePrefixContract()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");

        var first = new TranslationCache(path);
        first.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        await first.SaveAsync(CancellationToken.None);

        var firstJson = File.ReadAllText(path);
        Assert.StartsWith(
            "{\"version\":5,\"revision\":1,\"entries\":",
            firstJson,
            StringComparison.Ordinal);

        var reopened = new TranslationCache(path);
        reopened.Set("en", "zh-CN", "dialogue", "World", "世界");
        await reopened.SaveAsync(CancellationToken.None);

        Assert.Equal(2, ReadRevision(path));
        Assert.True(reopened.TryGet("en", "zh-CN", "dialogue", "Hello", out var hello));
        Assert.Equal("你好", hello);
    }

    [Fact]
    public async Task LegacyCacheWithoutRevisionStartsAtOneAfterFirstMutation()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var key = TranslationCache.Key("en", "zh-CN", "dialogue", "Old line");
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(new
            {
                version = 2,
                entries = new Dictionary<string, string> { [key] = "旧译文" },
            }));

        var cache = new TranslationCache(path);
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "Old line", out var old));
        Assert.Equal("旧译文", old);

        cache.Set("en", "zh-CN", "dialogue", "New line", "新译文");
        await cache.SaveAsync(CancellationToken.None);

        Assert.Equal(1, ReadRevision(path));
    }

    [Fact]
    public async Task NoOpSaveDoesNotAdvanceRevision()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var cache = new TranslationCache(path);
        cache.Set("en", "zh-CN", "dialogue", "Hello", "你好");
        await cache.SaveAsync(CancellationToken.None);

        await cache.SaveAsync(CancellationToken.None);

        Assert.Equal(1, ReadRevision(path));
    }

    [Fact]
    public async Task AtomicPublicationNeverExposesMixedRevisionAndEntries()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var cache = new TranslationCache(path);
        cache.Set("en", "zh-CN", "dialogue", "Line 0", "译文 0");
        await cache.SaveAsync(CancellationToken.None);

        var malformedReads = 0;
        var mixedReads = 0;
        var successfulReads = 0;
        using var finished = new CancellationTokenSource();
        var readerStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(async () =>
        {
            readerStarted.TrySetResult();
            while (!finished.IsCancellationRequested)
            {
                try
                {
                    await using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        4096,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    using var document = await JsonDocument.ParseAsync(stream);
                    var revision = document.RootElement.GetProperty("revision").GetInt64();
                    var entryCount = document.RootElement
                        .GetProperty("entries")
                        .EnumerateObject()
                        .Count();
                    if (revision != entryCount)
                    {
                        Interlocked.Increment(ref mixedReads);
                    }

                    Interlocked.Increment(ref successfulReads);
                }
                catch (JsonException)
                {
                    Interlocked.Increment(ref malformedReads);
                }
                catch (IOException)
                {
                    // A replacement/open race may be retried. A partial JSON
                    // document or mixed generation is never acceptable.
                }
            }
        });

        await readerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var index = 1; index <= 150; index++)
        {
            cache.Set(
                "en",
                "zh-CN",
                "dialogue",
                "Line " + index,
                "译文 " + index);
            await cache.SaveAsync(CancellationToken.None);
        }

        finished.Cancel();
        await reader;

        Assert.Equal(0, malformedReads);
        Assert.Equal(0, mixedReads);
        Assert.True(successfulReads > 0);
        Assert.Equal(151, ReadRevision(path));
    }

    [Fact]
    public async Task FailedReplacementKeepsOldSnapshotAndPendingRetrySucceeds()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translations.json");
        var cache = new TranslationCache(path);
        cache.Set("en", "zh-CN", "dialogue", "First", "第一");
        await cache.SaveAsync(CancellationToken.None);

        cache.Set("en", "zh-CN", "dialogue", "Second", "第二");
        Exception? replacementFailure;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            replacementFailure = await Record.ExceptionAsync(
                () => cache.SavePendingAsync(CancellationToken.None));
            Assert.NotNull(replacementFailure);
            Assert.True(replacementFailure is IOException or UnauthorizedAccessException);
            Assert.Equal(1, ReadRevision(path));
        }

        await cache.SavePendingAsync(CancellationToken.None);

        Assert.Equal(2, ReadRevision(path));
        var reloaded = new TranslationCache(path);
        Assert.True(reloaded.TryGet("en", "zh-CN", "dialogue", "Second", out var second));
        Assert.Equal("第二", second);
    }

    private static long ReadRevision(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("revision").GetInt64();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "en-cn-cache-publication-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException)
            {
            }
        }
    }
}
