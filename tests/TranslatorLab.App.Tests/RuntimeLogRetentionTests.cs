using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.Reflection;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

// The finite-retention cases must observe the writer before the real
// 600 ms idle deadline. Keep their clock and I/O checks independent of
// thread-pool pressure from the concurrent offline translation fixtures.
[CollectionDefinition("Runtime log timing", DisableParallelization = true)]
public sealed class RuntimeLogTimingCollection { }

[Collection("Runtime log timing")]
public sealed class RuntimeLogRetentionTests
{
    [Fact]
    public void DefaultRetentionUsesThreeHundredEntriesWithoutTimedErasure()
    {
        Assert.Equal(Timeout.InfiniteTimeSpan, TranslationTimeline.DefaultCleanupInterval);
        Assert.Equal(300, TranslationTimeline.DefaultMaximumEntries);
        Assert.Equal(4 * 1024 * 1024, TranslationTimeline.DefaultMaximumFileBytes);
        Assert.Equal(1024 * 1024, RuntimeDiagnosticLog.DefaultMaximumFileBytes);
    }

    [Fact]
    public void TimelineStartsCleanRemovesLegacyArchiveAndDoesNotTouchWorkData()
    {
        using var directory = new Temp();
        var path = directory.File("translation-timeline.jsonl");
        var archive = directory.File("translation-timeline.1.jsonl");
        File.WriteAllText(path, "old history");
        File.WriteAllText(archive, "old archive");
        var protectedFiles = new[] { "translations.json", "runtime-misses.tsv", "runtime-progress.tsv", "game-text-catalog.json" };
        foreach (var name in protectedFiles) File.WriteAllText(directory.File(name), name + " unchanged");
        using (var timeline = new TranslationTimeline(path))
        {
            timeline.Record("session_start");
            Assert.True(timeline.Flush());
        }
        Assert.False(File.Exists(archive));
        using var row = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("session_start", row.RootElement.GetProperty("event").GetString());
        foreach (var name in protectedFiles) Assert.Equal(name + " unchanged", File.ReadAllText(directory.File(name)));
    }

    [Fact]
    public async Task IdleTimelineClearsPhysicallyAndReaderResumesWithFreshRows()
    {
        using var directory = new Temp();
        var path = directory.File("translation-timeline.jsonl");
        using var timeline = new TranslationTimeline(path, cleanupInterval: TimeSpan.FromMilliseconds(600));
        await using var reader = new TranslationActivityReader(path);
        Assert.True(timeline.Record("capture", new(Text: "old capture")));
        Assert.True(timeline.Flush());
        Assert.Single((await reader.ReadAvailableAsync()).Entries);
        Assert.True(SpinWait.SpinUntil(() => new FileInfo(path).Length == 0, TimeSpan.FromSeconds(5)));
        Assert.True(timeline.Record("capture", new(Text: new string('x', 2000))));
        Assert.True(timeline.Flush());
        var next = await reader.ReadAvailableAsync();
        Assert.True(next.Reset);
        Assert.Single(next.Entries);
        Assert.Equal(2, next.Entries[0].Sequence);
        Assert.Equal(new string('x', 2000), next.Entries[0].Text);
    }

    [Fact]
    public void OversizedObservationIsDroppedWithoutRetainingItsPayload()
    {
        using var directory = new Temp();
        using var timeline = new TranslationTimeline(directory.File("translation-timeline.jsonl"));
        Assert.False(timeline.Record("capture", new(Text: new string('x', TranslationTimeline.MaximumEventCharacters + 1))));
        Assert.True(timeline.Record("provider_error", new(Detail: "still usable")));
        Assert.True(timeline.Flush());
    }

    [Fact]
    public async Task DebugLogDeduplicatesStableBodyAndClearsWhileIdle()
    {
        using var directory = new Temp();
        var path = directory.File("capture-debug.log");
        File.WriteAllText(path, "old debug log");
        await using var log = new RuntimeDiagnosticLog(path, cleanupInterval: TimeSpan.FromMilliseconds(600));
        for (var index = 0; index < 100; index++) log.WriteLine("same capture");
        Assert.True(SpinWait.SpinUntil(() => ReadShared(path).Contains("same capture"), TimeSpan.FromSeconds(5)));
        Assert.Equal(1, ReadShared(path).Split("same capture").Length - 1);
        Assert.DoesNotContain("old debug log", ReadShared(path));
        Assert.True(SpinWait.SpinUntil(() => new FileInfo(path).Length == 0, TimeSpan.FromSeconds(5)));
        log.WriteLine("new capture");
        await log.DisposeAsync();
        Assert.Contains("new capture", ReadShared(path));
        Assert.DoesNotContain("same capture", ReadShared(path));
    }

    [Fact]
    public async Task FirstTextAfterADeadlineStartsTheNewSegment()
    {
        using var directory = new Temp();
        var path = directory.File("debug-boundary.log");
        await using var log = new RuntimeDiagnosticLog(path, cleanupInterval: TimeSpan.FromTicks(1));
        // Exercise a text entry crossing the boundary, independently of
        // scheduler load or a timer tick clearing the result afterwards.
        var timer = (Timer)typeof(RuntimeDiagnosticLog).GetField("_timer",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(log)!;
        await timer.DisposeAsync();
        Assert.True(SpinWait.SpinUntil(() => File.Exists(path), TimeSpan.FromSeconds(5)));
        log.WriteLine("previous segment");
        var since = Stopwatch.GetTimestamp();
        SpinWait.SpinUntil(() => Stopwatch.GetElapsedTime(since) >= TimeSpan.FromTicks(1));
        log.WriteLine("new segment");
        await log.DisposeAsync();
        var text = ReadShared(path);
        Assert.DoesNotContain("previous segment", text);
        Assert.Contains("new segment", text);
    }

    [Fact]
    public async Task DebugBurstIsBoundedAndAsyncDisposalDrainsWithOnePrecedingSegment()
    {
        using var directory = new Temp();
        var path = directory.File("capture-debug.log");
        const long maximumBytes = 1024;
        var log = new RuntimeDiagnosticLog(path, maximumBytes);
        for (var index = 0; index < 4000; index++) log.WriteLine(index + new string('x', 250));
        await log.DisposeAsync();
        await log.DisposeAsync();
        log.WriteLine("late ignored");
        Assert.InRange(new FileInfo(path).Length, 1, maximumBytes);
        Assert.Equal(2, Directory.GetFiles(directory.Path).Length);
        Assert.InRange(new FileInfo(log.RotatedPath).Length, 1, maximumBytes);
        Assert.DoesNotContain("late ignored", ReadShared(path));
    }

    [Fact]
    public void TimelineKeepsThreeHundredRowsPerSegmentAndDoesNotExpireIdleEvidence()
    {
        using var directory = new Temp();
        var path = directory.File("translation-timeline.jsonl");
        using var timeline = new TranslationTimeline(path);
        for (var i = 1; i <= 300; i++) Assert.True(timeline.Record("capture", new(Text: "line " + i)));
        Assert.True(timeline.Flush());
        Assert.Equal(300, ReadShared(path).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.False(File.Exists(timeline.RotatedPath));
        // Advance the old cleanup clock without waiting 30 seconds.
        typeof(TranslationTimeline).GetField("_lastCleanupTimestamp", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(timeline, Stopwatch.GetTimestamp() - 60 * Stopwatch.Frequency);
        Assert.True(timeline.Flush());
        Assert.Equal(300, ReadShared(path).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.True(timeline.Record("provider_error", new(Detail: "latency evidence")));
        Assert.True(timeline.Flush());
        Assert.Equal(300, File.ReadAllLines(timeline.RotatedPath).Length);
        using var current = JsonDocument.Parse(ReadShared(path));
        Assert.Equal(301, current.RootElement.GetProperty("sequence").GetInt64());
        for (var i = 302; i <= 601; i++) Assert.True(timeline.Record("capture", new(Text: "line " + i)));
        Assert.True(timeline.Flush());
        using var prior = JsonDocument.Parse(File.ReadLines(timeline.RotatedPath).First());
        Assert.Equal(301, prior.RootElement.GetProperty("sequence").GetInt64());
        Assert.Equal(300, File.ReadAllLines(timeline.RotatedPath).Length);
        Assert.Single(ReadShared(path).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(2, Directory.GetFiles(directory.Path).Length);
    }

    [Fact]
    public async Task ReaderRecognizesCountRotationAndContinuesWithNextSequence()
    {
        using var directory = new Temp();
        var path = directory.File("translation-timeline.jsonl");
        using var timeline = new TranslationTimeline(path, maximumEntries: 3);
        await using var reader = new TranslationActivityReader(path);
        for (var i = 0; i < 3; i++) Assert.True(timeline.Record("capture", new(Text: "first segment")));
        Assert.True(timeline.Flush());
        Assert.Equal(3, (await reader.ReadAvailableAsync()).Entries.Count);
        Assert.True(timeline.Record("capture", new(Text: "after rotation")));
        Assert.True(timeline.Flush());
        var next = await reader.ReadAvailableAsync();
        Assert.True(next.Reset);
        Assert.Equal(4, Assert.Single(next.Entries).Sequence);
        Assert.Equal(3, File.ReadAllLines(timeline.RotatedPath).Length);
    }

    [Fact]
    public async Task DebugCountRotationKeepsPreviousEntriesAndEscapesEmbeddedNewlines()
    {
        using var directory = new Temp();
        var path = directory.File("capture-debug.log");
        await using var log = new RuntimeDiagnosticLog(path, maximumEntries: 3);
        log.WriteLine("one\ncontinued"); log.WriteLine("two"); log.WriteLine("three"); log.WriteLine("four");
        await log.DisposeAsync();
        Assert.Equal(3, File.ReadAllLines(log.RotatedPath).Length);
        Assert.Contains("one\\ncontinued", ReadShared(log.RotatedPath));
        Assert.Single(File.ReadAllLines(path));
        Assert.Contains("four", ReadShared(path));
    }

    [Fact]
    public async Task ReaderSkipDropsFutureDatedHistoryAndPartialState()
    {
        using var directory = new Temp();
        var path = directory.File("translation-timeline.jsonl");
        File.WriteAllText(path, Row(1, DateTimeOffset.UtcNow.AddYears(10), "old future log") + "{\"partial\":");
        await using var reader = new TranslationActivityReader(path);
        Assert.Single((await reader.ReadAvailableAsync()).Entries);
        await reader.SkipToEndAsync();
        File.AppendAllText(path, Row(2, DateTimeOffset.UtcNow, "fresh capture"));
        var result = await reader.ReadAvailableAsync();
        Assert.Single(result.Entries);
        Assert.Equal("fresh capture", result.Entries[0].Text);
        Assert.Equal(0, result.SkippedLines);
    }

    [Fact]
    public void TimelineRecoversAfterAnExternalFileLockWithoutBlockingRecord()
    {
        using var directory = new Temp();
        var path = directory.File("translation-timeline.jsonl");
        using var blocker = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var timeline = new TranslationTimeline(path);
        var duration = Stopwatch.StartNew();
        Assert.True(timeline.Record("provider_error", new(Detail: "observed while locked")));
        Assert.True(duration.Elapsed < TimeSpan.FromSeconds(1));
        Assert.True(SpinWait.SpinUntil(() => timeline.LastWriteError is not null, TimeSpan.FromSeconds(5)));
        Assert.False(timeline.Flush());
        blocker.Dispose();
        Assert.True(SpinWait.SpinUntil(timeline.Flush, TimeSpan.FromSeconds(5)));
        Assert.True(timeline.Record("capture", new(Text: "recovered")));
        Assert.True(timeline.Flush());
        Assert.Contains("recovered", ReadShared(path));
    }

    [Fact]
    public void TimelineReopensAnInvalidatedWriterHandleInsteadOfStoppingPermanently()
    {
        using var directory = new Temp();
        var path = directory.File("translation-timeline.jsonl");
        using var timeline = new TranslationTimeline(path);
        Assert.True(timeline.Record("capture", new(Text: "before handle failure")));
        Assert.True(timeline.Flush());
        var field = typeof(TranslationTimeline).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((FileStream)field.GetValue(timeline)!).Dispose();
        Assert.True(timeline.Record("capture", new(Text: "after handle failure")));
        Assert.True(SpinWait.SpinUntil(timeline.Flush, TimeSpan.FromSeconds(5)));
        Assert.Contains("after handle failure", ReadShared(path));
    }

    [Fact]
    public void LockedLegacyArchiveDoesNotStopCurrentLogAndIsRetriedAtCleanup()
    {
        using var directory = new Temp();
        var path = directory.File("translation-timeline.jsonl");
        var archive = directory.File("translation-timeline.1.jsonl");
        using var blocker = new FileStream(archive, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var timeline = new TranslationTimeline(path, cleanupInterval: TimeSpan.FromMilliseconds(600));
        Assert.True(timeline.Record("capture", new(Text: "current remains writable")));
        Assert.True(timeline.Flush());
        Assert.Contains("current remains writable", ReadShared(path));
        Assert.True(File.Exists(archive));
        blocker.Dispose();
        Assert.True(SpinWait.SpinUntil(() => !File.Exists(archive), TimeSpan.FromSeconds(5)));
    }

    private static string Row(long sequence, DateTimeOffset timestamp, string text) => JsonSerializer.Serialize(new
    {
        schemaVersion = 1, timestampUtc = timestamp.ToString("O"), sequence,
        sessionId = "session", @event = "capture", text,
    }) + "\n";

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private sealed class Temp : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "en-cn-log-retention-" + Guid.NewGuid().ToString("N"));
        public Temp() => Directory.CreateDirectory(Path);
        public string File(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
    }
}
