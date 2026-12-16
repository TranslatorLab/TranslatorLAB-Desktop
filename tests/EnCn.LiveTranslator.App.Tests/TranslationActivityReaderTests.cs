using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class TranslationActivityReaderTests
{
    [Fact]
    public async Task PreservesRealFieldsAndSessionScopedIdentity()
    {
        using var files = new Files();
        var timestamp = "2026-09-06T08:09:10.1234567+00:00";
        await File.WriteAllTextAsync(files.Path, Line(7, "provider_item_result", new()
        {
            ["timestampUtc"] = timestamp, ["sessionId"] = "session-a",
            ["text"] = "Alice，こんにちは 👋", ["translation"] = "艾莉丝，你好 👋",
            ["provider"] = "Microsoft Translator", ["quality"] = "MachineDraft",
            ["durationMs"] = 234L, ["queueWaitMs"] = 12L, ["traceId"] = "trace-1",
            ["relatedTraceId"] = "trace-0", ["textId"] = "text-1", ["batchNumber"] = 4L,
            ["lane"] = 2, ["outcome"] = "accepted", ["detail"] = "pass=1;attempt=1",
            ["kind"] = "dialogue", ["context"] = "scene-a", ["priority"] = "Live",
            ["elapsedMs"] = 345L, ["counts"] = new Dictionary<string, long> { ["items"] = 1 },
        }));
        await using var reader = new TranslationActivityReader(files.Path);
        var batch = await reader.ReadAvailableAsync();
        var entry = Assert.Single(batch.Entries);
        Assert.Equal(DateTimeOffset.Parse(timestamp), entry.TimestampUtc);
        Assert.Equal("session-a:7", entry.Key);
        Assert.Equal("provider_item_result", entry.Event);
        Assert.Equal("Alice，こんにちは 👋", entry.Text);
        Assert.Equal("艾莉丝，你好 👋", entry.Translation);
        Assert.Equal("Microsoft Translator", entry.Provider);
        Assert.Equal("MachineDraft", entry.Quality);
        Assert.Equal(234, entry.DurationMs);
        Assert.Equal(12, entry.QueueWaitMs);
        Assert.Equal("trace-1", entry.TraceId);
        Assert.Equal("trace-0", entry.RelatedTraceId);
        Assert.Equal("text-1", entry.TextId);
        Assert.Equal(4, entry.BatchNumber);
        Assert.Equal(2, entry.Lane);
        Assert.Equal("accepted", entry.Outcome);
        Assert.Equal("pass=1;attempt=1", entry.Detail);
        Assert.Equal("dialogue", entry.Kind);
        Assert.Equal("scene-a", entry.Context);
        Assert.Equal("Live", entry.Priority);
        Assert.Equal(345, entry.ElapsedMs);
        Assert.Equal(1, entry.Counts!["items"]);
        Assert.False(batch.HasMore);
        Assert.Empty((await reader.ReadAvailableAsync()).Entries);
    }

    [Theory]
    [InlineData("request_received", null, null, TranslationActivityCategory.Capture, "收到待处理文本")]
    [InlineData("provider_request_start", null, "started", TranslationActivityCategory.Request, "开始翻译请求")]
    [InlineData("provider_item_result", "MachineDraft", "accepted", TranslationActivityCategory.FastTranslation, "快译返回 · 已接受")]
    [InlineData("provider_item_result", "CodexFinal", "accepted", TranslationActivityCategory.Refinement, "成品返回 · 已接受")]
    [InlineData("provider_item_result", "MachineDraft", "placeholder_damage", TranslationActivityCategory.Failure, "返回结果未采用")]
    [InlineData("provider_item_result", "CodexFinal", "ignored_lower_or_equal_quality", TranslationActivityCategory.Diagnostic, "忽略同级或较低质量结果")]
    [InlineData("cache_hit", "MachineDraft", "draft_needs_refinement", TranslationActivityCategory.Cache, "读取已有译文")]
    [InlineData("cache_publish", "CodexFinal", "unchanged", TranslationActivityCategory.Cache, "缓存保持不变")]
    [InlineData("cache_publish", "CodexFinal", "quality_upgraded", TranslationActivityCategory.Cache, "提升缓存译文质量")]
    [InlineData("translation_ack", null, "stale", TranslationActivityCategory.Delivery, "收到游戏桥回执")]
    [InlineData("provider_error", null, "HTTP 429", TranslationActivityCategory.Failure, "翻译处理出现错误")]
    public async Task LabelsReflectRecordedStageRatherThanImplyingNetworkOrGameSuccess(
        string eventName, string? quality, string? outcome, object category, string title)
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Path, Line(1, eventName, new()
        {
            ["quality"] = quality, ["outcome"] = outcome,
        }));
        await using var reader = new TranslationActivityReader(files.Path);
        var entry = Assert.Single((await reader.ReadAvailableAsync()).Entries);
        Assert.Equal((TranslationActivityCategory)category, entry.Category);
        Assert.Equal(title, entry.Title);
        Assert.Null(entry.Translation);
    }

    [Fact]
    public async Task Utf8CodePointAndJsonLineMaySpanWritesAndReadBudgets()
    {
        using var files = new Files();
        var bytes = Encoding.UTF8.GetBytes(Line(1, "request_received", new() { ["text"] = "你好 👋" }));
        var firstChinese = Array.IndexOf(bytes, (byte)0xE4);
        Assert.True(firstChinese > 0);
        await File.WriteAllBytesAsync(files.Path, bytes[..(firstChinese + 1)]);
        await using var reader = new TranslationActivityReader(files.Path, new(MaximumReadBytes: 17));
        for (var index = 0; index < bytes.Length; index++)
        {
            var partial = await reader.ReadAvailableAsync();
            Assert.Empty(partial.Entries);
            if (!partial.HasMore) break;
        }
        await AppendBytes(files.Path, bytes[(firstChinese + 1)..^1]);
        Assert.Empty(await Drain(reader));
        await AppendBytes(files.Path, [(byte)'\n']);
        Assert.Equal("你好 👋", Assert.Single(await Drain(reader)).Text);
    }

    [Fact]
    public async Task EntryLimitDoesNotLoseAlreadyReadRemainder()
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Path, string.Concat(Enumerable.Range(1, 13).Select(i => Line(i))));
        await using var reader = new TranslationActivityReader(files.Path, new(MaximumEntries: 3));
        var first = await reader.ReadAvailableAsync();
        Assert.Equal(3, first.Entries.Count);
        Assert.True(first.HasMore);
        var rest = await Drain(reader);
        Assert.Equal(Enumerable.Range(1, 13).Select(i => (long)i), first.Entries.Concat(rest).Select(e => e.Sequence));
    }

    [Fact]
    public async Task MissingFileIsRetriedWithoutCreatingAnything()
    {
        using var files = new Files();
        await using var reader = new TranslationActivityReader(files.Path);
        var missing = await reader.ReadAvailableAsync();
        Assert.False(File.Exists(files.Path));
        Assert.False(missing.FileAvailable);
        Assert.Null(missing.Error);
        await File.WriteAllTextAsync(files.Path, Line(1));
        Assert.Single((await reader.ReadAvailableAsync()).Entries);
    }

    [Fact]
    public async Task SharingViolationIsReportedAndNextPollCanRecover()
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Path, Line(1));
        await using var reader = new TranslationActivityReader(files.Path);
        using (var exclusive = new FileStream(files.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var unavailable = await reader.ReadAvailableAsync();
            Assert.Empty(unavailable.Entries);
            Assert.NotNull(unavailable.Error);
        }
        Assert.Single((await reader.ReadAvailableAsync()).Entries);
    }

    [Fact]
    public async Task RotationDrainsOldHandleBeforeReadingNewCurrentFile()
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Path, Line(1) + Line(2) + Line(3));
        await using var reader = new TranslationActivityReader(files.Path, new(MaximumEntries: 1));
        Assert.Equal(1, Assert.Single((await reader.ReadAvailableAsync()).Entries).Sequence);
        File.Move(files.Path, files.Path + ".1");
        await File.WriteAllTextAsync(files.Path, Line(4) + Line(5));
        var rest = await Drain(reader);
        Assert.Equal(new long[] { 2, 3, 4, 5 }, rest.Select(e => e.Sequence));
    }

    [Fact]
    public async Task SameLengthReplacementIsDetectedEvenWhenTimestampsArePreserved()
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Path, Line(1));
        var created = File.GetCreationTimeUtc(files.Path);
        var written = File.GetLastWriteTimeUtc(files.Path);
        await using var reader = new TranslationActivityReader(files.Path);
        Assert.Single((await reader.ReadAvailableAsync()).Entries);
        await File.WriteAllTextAsync(files.Path + ".new", Line(2));
        File.SetCreationTimeUtc(files.Path + ".new", created);
        File.SetLastWriteTimeUtc(files.Path + ".new", written);
        File.Replace(files.Path + ".new", files.Path, destinationBackupFileName: null);
        var replaced = await reader.ReadAvailableAsync();
        Assert.True(replaced.Reset);
        Assert.Equal(2, Assert.Single(replaced.Entries).Sequence);
    }

    [Fact]
    public async Task TruncationClearsAnIncompleteLineBeforeTheNewSession()
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Path, Line(1) + "{\"incomplete\":" + new string('x', 400));
        await using var reader = new TranslationActivityReader(files.Path);
        Assert.Single((await reader.ReadAvailableAsync()).Entries);
        await File.WriteAllTextAsync(files.Path, Line(1, extra: new() { ["sessionId"] = "new-session" }));
        var reset = await reader.ReadAvailableAsync();
        Assert.True(reset.Reset);
        Assert.Equal(1, reset.SkippedLines);
        Assert.Equal("new-session:1", Assert.Single(reset.Entries).Key);
    }

    [Fact]
    public async Task InPlaceRewriteLongerThanPreviousLengthUsesPrefixCheckpoint()
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Path, Line(1));
        await using var reader = new TranslationActivityReader(files.Path);
        Assert.Single((await reader.ReadAvailableAsync()).Entries);
        await File.WriteAllTextAsync(files.Path, Line(8) + Line(9));
        var reset = await reader.ReadAvailableAsync();
        Assert.True(reset.Reset);
        Assert.Equal(new long[] { 8, 9 }, reset.Entries.Select(e => e.Sequence));
    }

    [Fact]
    public async Task RotationDiscardsUnfinishedOldLineWithoutJoiningFiles()
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Path, Line(1).TrimEnd('\n'));
        await using var reader = new TranslationActivityReader(files.Path);
        Assert.Empty((await reader.ReadAvailableAsync()).Entries);
        File.Move(files.Path, files.Path + ".1");
        await File.WriteAllTextAsync(files.Path, Line(2));
        var batch = await reader.ReadAvailableAsync();
        Assert.Equal(1, batch.SkippedLines);
        Assert.Equal(2, Assert.Single(batch.Entries).Sequence);
    }

    [Fact]
    public async Task InitialTailIsBoundedAndDoesNotParseACutFirstLine()
    {
        using var files = new Files();
        var first = Line(1, extra: new() { ["text"] = new string('a', 2000) });
        var second = Line(2);
        await File.WriteAllTextAsync(files.Path, first + second);
        await using var reader = new TranslationActivityReader(files.Path,
            new(InitialTailBytes: Encoding.UTF8.GetByteCount(second) + 20));
        var batch = await reader.ReadAvailableAsync();
        Assert.True(batch.HistoryTruncated);
        Assert.Equal(1, batch.SkippedLines);
        Assert.Equal(2, Assert.Single(batch.Entries).Sequence);
    }

    [Fact]
    public async Task OversizedAndMalformedLinesAreSkippedWithBoundedReads()
    {
        using var files = new Files();
        var invalidUtf8 = new byte[] { 0xFF, (byte)'\n' };
        await File.WriteAllBytesAsync(files.Path, Encoding.UTF8.GetBytes(
            new string('x', 1000) + "\n{bad json}\n" + Line(1)).Concat(invalidUtf8)
            .Concat(Encoding.UTF8.GetBytes(Line(2))).ToArray());
        await using var reader = new TranslationActivityReader(files.Path,
            new(MaximumReadBytes: 37, MaximumLineBytes: 256));
        var all = new List<TranslationActivityEntry>();
        var skipped = 0;
        for (var poll = 0; poll < 100; poll++)
        {
            var batch = await reader.ReadAvailableAsync();
            all.AddRange(batch.Entries);
            skipped += batch.SkippedLines;
            if (!batch.HasMore) break;
        }
        Assert.Equal(new long[] { 1, 2 }, all.Select(e => e.Sequence));
        Assert.Equal(3, skipped);
    }

    [Fact]
    public async Task InvalidRequiredAndOptionalFieldsDoNotInventAnEvent()
    {
        using var files = new Files();
        var malformed = new[]
        {
            Line(1, extra: new() { ["timestampUtc"] = "not a date" }),
            Line(2, extra: new() { ["sequence"] = null }),
            Line(3, extra: new() { ["event"] = null }),
            Line(4, extra: new() { ["sessionId"] = null }),
            Line(5, extra: new() { ["durationMs"] = "wrong type" }),
            Line(6, extra: new() { ["counts"] = new { items = "bad" } }),
            Line(7, extra: new() { ["schemaVersion"] = 2 }),
        };
        await File.WriteAllTextAsync(files.Path, string.Concat(malformed) + Line(8, "future_event"));
        await using var reader = new TranslationActivityReader(files.Path);
        var batch = await reader.ReadAvailableAsync();
        Assert.Equal(7, batch.SkippedLines);
        var entry = Assert.Single(batch.Entries);
        Assert.Equal("future_event", entry.Event);
        Assert.Equal(TranslationActivityCategory.Diagnostic, entry.Category);
    }

    [Fact]
    public async Task BomCrLfAndNullOptionalFieldsAreSupported()
    {
        using var files = new Files();
        await File.WriteAllBytesAsync(files.Path, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(
            Encoding.UTF8.GetBytes(Line(1, extra: new() { ["text"] = null }).Replace("\n", "\r\n"))).ToArray());
        await using var reader = new TranslationActivityReader(files.Path);
        var entry = Assert.Single((await reader.ReadAvailableAsync()).Entries);
        Assert.Null(entry.Text);
    }

    [Fact]
    public async Task ReopeningUsesStableKeysForUiDeduplication()
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Path, Line(1) + Line(2));
        string[] keys;
        await using (var first = new TranslationActivityReader(files.Path))
        {
            keys = (await first.ReadAvailableAsync()).Entries.Select(e => e.Key).ToArray();
        }
        await using var second = new TranslationActivityReader(files.Path);
        Assert.Equal(keys, (await second.ReadAvailableAsync()).Entries.Select(e => e.Key));
    }

    [Fact]
    public async Task ReadsCoexistWithActualTimelineWriterAndDoNotChangeItsBytes()
    {
        using var files = new Files();
        using var timeline = new TranslationTimeline(files.Path, "real-writer");
        Assert.True(timeline.Record("provider_request_start", new(Text: "Hello", TraceId: "t")));
        Assert.True(timeline.Flush());
        await using var reader = new TranslationActivityReader(files.Path);
        Assert.Single((await reader.ReadAvailableAsync()).Entries);
        Assert.True(timeline.Record("provider_item_result", new(Text: "Hello", Translation: "你好",
            Quality: TranslationResultQuality.MachineDraft, Outcome: "accepted", TraceId: "t")));
        Assert.True(timeline.Flush());
        var before = await ReadSharedBytes(files.Path);
        var entry = Assert.Single((await reader.ReadAvailableAsync()).Entries);
        Assert.Equal(TranslationActivityCategory.FastTranslation, entry.Category);
        Assert.Equal(before, await ReadSharedBytes(files.Path));
    }

    [Fact]
    public async Task CancellationAndDisposeReleaseReaderWithoutAWorkerLifetime()
    {
        using var files = new Files();
        await File.WriteAllTextAsync(files.Path, Line(1));
        var reader = new TranslationActivityReader(files.Path);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAvailableAsync(cancellation.Token));
        Assert.Single((await reader.ReadAvailableAsync()).Entries);
        await reader.DisposeAsync();
        await reader.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reader.ReadAvailableAsync());
        using var exclusive = new FileStream(files.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static string Line(long sequence, string eventName = "request_received", Dictionary<string, object?>? extra = null)
    {
        var value = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["timestampUtc"] = "2026-09-06T08:09:10.1234567+00:00",
            ["elapsedMs"] = sequence, ["sequence"] = sequence, ["sessionId"] = "session",
            ["event"] = eventName,
        };
        if (extra is not null) foreach (var field in extra) value[field.Key] = field.Value;
        return JsonSerializer.Serialize(value, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + "\n";
    }

    private static async Task AppendBytes(string path, byte[] bytes)
    {
        await using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        await writer.WriteAsync(bytes);
    }

    private static async Task<byte[]> ReadSharedBytes(string path)
    {
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private static async Task<List<TranslationActivityEntry>> Drain(TranslationActivityReader reader)
    {
        var entries = new List<TranslationActivityEntry>();
        for (var count = 0; count < 1000; count++)
        {
            var batch = await reader.ReadAvailableAsync();
            Assert.Null(batch.Error);
            entries.AddRange(batch.Entries);
            if (!batch.HasMore) return entries;
        }
        throw new InvalidOperationException("Reader did not exhaust bounded test input.");
    }

    private sealed class Files : IDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "activity-reader-tests-" + Guid.NewGuid().ToString("N"));
        public Files() => Directory.CreateDirectory(_directory);
        public string Path => System.IO.Path.Combine(_directory, "translation-timeline.jsonl");
        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}
