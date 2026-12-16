using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class TranslationTimelineTests
{
    [Fact]
    public void RecordWritesCompleteStructuredEventWithoutTruncatingText()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translation-timeline.jsonl");
        const string source = "Full source\nwith a quote \" and 中文";
        const string translation = "完整译文\n不会截断。";

        using (var timeline = new TranslationTimeline(path, "session-fixed"))
        {
            Assert.True(timeline.Record(
                "cache_publish",
                new TranslationTimelineFields(
                    TraceId: "trace-1",
                    RelatedTraceId: "work-trace-1",
                    BridgeMessageId: "bridge-message-1",
                    TextId: "text-1",
                    Text: source,
                    Translation: translation,
                    Kind: "dialogue",
                    Context: "speaker:alice",
                    Source: "game/story.rpy",
                    Node: "line:42",
                    Location: "game/story.rpy:42",
                    Priority: "live",
                    FocusGeneration: 7,
                    Ordinal: 41,
                    BatchNumber: 9,
                    Lane: 1,
                    Provider: "Microsoft + Codex",
                    Quality: TranslationResultQuality.MachineDraft,
                    CacheRevision: 123,
                    DurationMs: 456,
                    QueueWaitMs: 12,
                    Outcome: "accepted",
                    Detail: "first visible draft",
                    Counts: new Dictionary<string, long>
                    {
                        ["pending"] = 3,
                        ["queued"] = 2,
                    })));
            Assert.True(timeline.Record(
                "translation_ack",
                new TranslationTimelineFields(
                    TraceId: "trace-1",
                    TextId: "text-1",
                    Outcome: "applied")));
            Assert.True(timeline.Flush());
        }

        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        using var first = JsonDocument.Parse(lines[0]);
        using var second = JsonDocument.Parse(lines[1]);
        var root = first.RootElement;

        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("session-fixed", root.GetProperty("sessionId").GetString());
        Assert.Equal("cache_publish", root.GetProperty("event").GetString());
        Assert.Equal("trace-1", root.GetProperty("traceId").GetString());
        Assert.Equal("work-trace-1", root.GetProperty("relatedTraceId").GetString());
        Assert.Equal("bridge-message-1", root.GetProperty("bridgeMessageId").GetString());
        Assert.Equal(1, root.GetProperty("sequence").GetInt64());
        Assert.True(root.GetProperty("elapsedMs").GetInt64() >= 0);
        var timestamp = DateTimeOffset.Parse(root.GetProperty("timestampUtc").GetString()!);
        Assert.Equal(TimeSpan.Zero, timestamp.Offset);
        Assert.Equal(source, root.GetProperty("text").GetString());
        Assert.Equal(translation, root.GetProperty("translation").GetString());
        Assert.Equal("MachineDraft", root.GetProperty("quality").GetString());
        Assert.Equal(3, root.GetProperty("counts").GetProperty("pending").GetInt64());
        Assert.Equal(2, second.RootElement.GetProperty("sequence").GetInt64());
        Assert.True(
            second.RootElement.GetProperty("elapsedMs").GetInt64()
            >= root.GetProperty("elapsedMs").GetInt64());
    }

    [Fact]
    public void ConcurrentRecordsRemainOneValidJsonObjectPerLineInSequenceOrder()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translation-timeline.jsonl");
        const int eventCount = 500;
        var failures = new ConcurrentBag<int>();

        using (var timeline = new TranslationTimeline(path, "parallel-session", maximumEntries: eventCount))
        {
            Parallel.For(0, eventCount, index =>
            {
                if (!timeline.Record(
                        "capture",
                        new TranslationTimelineFields(
                            TraceId: "trace-" + index,
                            TextId: "text-" + index,
                            Text: "Source " + index)))
                {
                    failures.Add(index);
                }
            });
        }

        Assert.Empty(failures);
        var lines = File.ReadAllLines(path);
        Assert.Equal(eventCount, lines.Length);
        long previousElapsed = -1;
        for (var index = 0; index < lines.Length; index++)
        {
            using var document = JsonDocument.Parse(lines[index]);
            var root = document.RootElement;
            Assert.Equal(index + 1, root.GetProperty("sequence").GetInt64());
            var elapsed = root.GetProperty("elapsedMs").GetInt64();
            Assert.True(elapsed >= previousElapsed);
            previousElapsed = elapsed;
            Assert.Equal("parallel-session", root.GetProperty("sessionId").GetString());
        }
    }

    [Fact]
    public void SizePressureKeepsCurrentAndOneBoundedPrecedingSegment()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translation-timeline.jsonl");
        const long maximumBytes = 2048;
        string rotatedPath;

        using (var timeline = new TranslationTimeline(
                   path,
                   "rotation-session",
                   maximumBytes))
        {
            rotatedPath = timeline.RotatedPath;
            for (var index = 0; index < 40; index++)
            {
                Assert.True(timeline.Record(
                    "provider_item_result",
                    new TranslationTimelineFields(
                        TraceId: "trace-" + index,
                        Text: new string('x', 300) + index,
                        Translation: new string('译', 100),
                        Quality: TranslationResultQuality.CodexFinal)));
            }
        }

        Assert.True(File.Exists(path));
        Assert.True(File.Exists(rotatedPath));
        Assert.InRange(new FileInfo(path).Length, 1, maximumBytes);
        Assert.InRange(new FileInfo(rotatedPath).Length, 1, maximumBytes);
        var timelineFiles = Directory.GetFiles(temporary.Path, "translation-timeline*.jsonl");
        Assert.Equal(2, timelineFiles.Length);

        foreach (var timelinePath in timelineFiles)
        {
            foreach (var line in File.ReadLines(timelinePath))
            {
                using var document = JsonDocument.Parse(line);
                Assert.Equal(1, document.RootElement.GetProperty("schemaVersion").GetInt32());
            }
        }
    }

    [Fact]
    public void NewSessionRemovesPreviousLogIncludingItsPartialTail()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translation-timeline.jsonl");
        File.WriteAllText(path, "{\"legacy\":true}\n{\"partial\"");

        using (var timeline = new TranslationTimeline(path, "repair-session"))
        {
            Assert.True(timeline.Record("session_start"));
        }

        var lines = File.ReadAllLines(path);
        Assert.Single(lines);
        foreach (var line in lines)
        {
            using var unused = JsonDocument.Parse(line);
        }
    }

    [Fact]
    public void StorageFailureFlushAndRepeatedDisposeNeverEscapeToCaller()
    {
        using var temporary = new TemporaryDirectory();
        var blockingFile = Path.Combine(temporary.Path, "not-a-directory");
        File.WriteAllText(blockingFile, "block");
        var path = Path.Combine(blockingFile, "translation-timeline.jsonl");
        var timeline = new TranslationTimeline(path, "failed-session");

        var recordDuration = Stopwatch.StartNew();
        Assert.True(timeline.Record(
            "capture",
            new TranslationTimelineFields(Text: "The game must continue.")));
        recordDuration.Stop();
        Assert.True(
            recordDuration.Elapsed < TimeSpan.FromSeconds(1),
            $"Record unexpectedly waited {recordDuration.Elapsed} for failed storage.");
        Assert.False(timeline.Flush());
        Assert.NotNull(timeline.LastWriteError);
        var firstDispose = Record.Exception(timeline.Dispose);
        var secondDispose = Record.Exception(timeline.Dispose);

        Assert.Null(firstDispose);
        Assert.Null(secondDispose);
        Assert.False(timeline.Record("capture"));
        Assert.False(timeline.Flush());
    }

    [Fact]
    public void CountsAreSnapshottedBeforeTheBackgroundWriterSerializesThem()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translation-timeline.jsonl");
        var counts = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["pending"] = 3,
        };

        using (var timeline = new TranslationTimeline(path, "snapshot-session"))
        {
            Assert.True(timeline.Record(
                "queue_enqueued",
                new TranslationTimelineFields(Counts: counts)));
            counts["pending"] = 99;
            counts["new"] = 1;
            Assert.True(timeline.Flush());
        }

        using var document = JsonDocument.Parse(File.ReadAllLines(path).Single());
        var storedCounts = document.RootElement.GetProperty("counts");
        Assert.Equal(3, storedCounts.GetProperty("pending").GetInt64());
        Assert.False(storedCounts.TryGetProperty("new", out _));
    }

    [Fact]
    public void DisposeDrainsAConcurrentPressureBurstIntoValidOrderedJsonLines()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "translation-timeline.jsonl");
        const int eventCount = 4_000;
        var failures = new ConcurrentBag<int>();
        var timeline = new TranslationTimeline(
            path,
            "pressure-session",
            queueCapacity: eventCount + 64,
            maximumEntries: eventCount);

        Parallel.For(0, eventCount, index =>
        {
            if (!timeline.Record(
                    "cache_publish",
                    new TranslationTimelineFields(
                        TraceId: "trace-" + index,
                        Text: "完整源文 " + index,
                        Translation: "完整译文 " + index)))
            {
                failures.Add(index);
            }
        });
        timeline.Dispose();

        Assert.Empty(failures);
        var lines = File.ReadAllLines(path);
        Assert.Equal(eventCount, lines.Length);
        for (var index = 0; index < lines.Length; index++)
        {
            using var document = JsonDocument.Parse(lines[index]);
            Assert.Equal(index + 1, document.RootElement.GetProperty("sequence").GetInt64());
        }
    }

    [Fact]
    public void FullFailedStorageQueueDropsProgressBeforeReservedCriticalEvents()
    {
        using var temporary = new TemporaryDirectory();
        var blockingFile = Path.Combine(temporary.Path, "not-a-directory");
        File.WriteAllText(blockingFile, "block");
        var path = Path.Combine(blockingFile, "translation-timeline.jsonl");
        using var timeline = new TranslationTimeline(
            path,
            "bounded-session",
            queueCapacity: 16);

        Assert.True(timeline.Record("session_start"));
        Assert.True(SpinWait.SpinUntil(
            () => timeline.LastWriteError is not null,
            TimeSpan.FromSeconds(2)));

        var progressAccepted = 0;
        while (timeline.Record(
                   "provider_progress",
                   new TranslationTimelineFields(Detail: "heartbeat")))
        {
            progressAccepted++;
            Assert.True(progressAccepted < 16);
        }

        Assert.InRange(progressAccepted, 1, 12);
        Assert.True(timeline.Record(
            "translation_ack",
            new TranslationTimelineFields(
                TraceId: "critical-trace",
                BridgeMessageId: "critical-message",
                Outcome: "applied")));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "en-cn-translation-timeline-tests-" + Guid.NewGuid().ToString("N"));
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
