using System.Text;
using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class OfflineChapterBatchTests
{
    private const string Complete = """{"type":"complete","id":"g","cancelled":false}""";
    private const string Cancelled = """{"type":"complete","id":"g","cancelled":true}""";
    private const string Success = """{"type":"chapter","id":"g","index":0,"texts":["甲","乙"]}""";
    private const string Failed = """{"type":"chapter","id":"g","index":1,"error":"CHAPTER_ALIGNMENT"}""";
    private const string Progress = """{"type":"progress","id":"g","index":0,"done":1}""";

    private static Func<Task<JsonDocument>> Frames(params string[] lines)
    {
        var queue = new Queue<string>(lines);
        return () => Task.FromResult(JsonDocument.Parse(queue.Dequeue()));
    }

    [Fact]
    public void WirePreservesBoundariesTermsAndUiMetadataAndMatchesByteEstimate()
    {
        var story = new OfflineChapterInput(["Hi [V001]!", "Hi [V001]!", "“Wait…”"], "Gate=门");
        var ui = new OfflineChapterInput(["Start", "Back"], "",
            [new(Kind:"ui", Previous:"A\nB", NativeLanguage:"english"), new(Kind:"menu")]);
        var inputs = Enumerable.Repeat(story, 31).Append(ui).ToArray();
        var json = OfflineWorkerClient.EncodeChapters(new string('a', 32), inputs,
            new() { SourceLanguage = "auto", TargetLanguage = "zh-CN" }, live:true);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("translate", root.GetProperty("type").GetString());
        Assert.Equal("game-offline-v1", root.GetProperty("prompt_profile").GetString());
        Assert.True(root.GetProperty("live").GetBoolean());
        Assert.Equal("auto", root.GetProperty("source_language").GetString());
        Assert.Equal("zh-CN", root.GetProperty("target_language").GetString());
        Assert.False(root.TryGetProperty("texts", out _));
        Assert.False(root.TryGetProperty("contexts", out _));
        var tasks = root.GetProperty("chapters");
        Assert.Equal(32, tasks.GetArrayLength());
        Assert.False(tasks[0].TryGetProperty("contexts", out _));
        Assert.Equal(story.Texts, tasks[0].GetProperty("texts").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(story.Terms, tasks[0].GetProperty("terms").GetString());
        var references = tasks[31].GetProperty("contexts");
        Assert.Equal("A\nB", references[0].GetProperty("previous").GetString());
        Assert.Equal("english", references[0].GetProperty("native_language").GetString());
        Assert.Equal("menu", references[1].GetProperty("kind").GetString());
        for (int i = 0; i < inputs.Length; i++)
            Assert.Equal(Encoding.UTF8.GetByteCount(tasks[i].GetRawText()), OfflineWorkerClient.ChapterWireBytes(inputs[i]));
        Assert.InRange(Encoding.UTF8.GetByteCount(json + Environment.NewLine) -
            inputs.Sum(OfflineWorkerClient.ChapterWireBytes) - (inputs.Length - 1), 1, 256);
    }

    [Fact]
    public async Task InvalidOrOversizeGroupsFailBeforeStartingAWorker()
    {
        await using var provider = new OfflineTranslationProvider(Path.Combine(Path.GetTempPath(), "missing-hy-runtime"));
        var one = new OfflineChapterInput(["OK"], "");
        Task Send(params OfflineChapterInput[] chapters) =>
            provider.TranslateChaptersAsync(chapters, new(), (_, _, _) => Assert.Fail(), default);
        foreach (var input in new OfflineChapterInput[][]
        {
            [], Enumerable.Repeat(one,33).ToArray(), [new([], "")], [new([" "], "")],
            [new(["A\u2028B"], "")], [new(["OK"], new string('a',2049))],
            [new(["A","B"], "", [new()])], [new(["A\nB"], "", [new()])],
        })
        {
            var failure = await Assert.ThrowsAsync<TranslationProviderException>(() => Send(input));
            Assert.False(failure.IsTransient);
            Assert.NotEqual("OFFLINE_MISSING_FILES", failure.ErrorCode);
        }
        var big = new OfflineChapterInput([new string('文', 45_000)], "");
        Assert.True(OfflineWorkerClient.ChapterWireBytes(big) < 256 * 1024);
        Assert.Equal("OFFLINE_CHAPTER_LIMIT",
            (await Assert.ThrowsAsync<TranslationProviderException>(() => Send(big, big))).ErrorCode);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.TranslateChaptersAsync([one], new(), (_, _, _) => Assert.Fail(), new CancellationToken(true)));
    }

    [Fact]
    public void WireLimitIncludesEscapingAndThePhysicalNewline()
    {
        string Encode(string text) => OfflineWorkerClient.EncodeChapters("id", [new([text], "")], new(), false);
        const string sample = "文\"\\";
        int available = 256 * 1024 - Encoding.UTF8.GetByteCount(Encode(sample) + Environment.NewLine);
        var full = sample + new string('x', available);
        Assert.Equal(256 * 1024, Encoding.UTF8.GetByteCount(Encode(full) + Environment.NewLine));
        Assert.Throws<TranslationProviderException>(() => Encode(full + "x"));
    }

    [Fact]
    public void UiPlanRestoresProtectedLabelsVariablesAndRepeatedFragments()
    {
        var line = RenPyTextProtector.Protect("Ask [who] to wait.", renPySyntax:true);
        var whole = OfflineVariableSentence.Create("menu", line)!;
        var ui = OfflineTranslationProvider.PrepareOfflineUi([
            new("a","ui","Gate I.\nHelp"), new("b","menu",line.Text) { WholeSentence=whole },
            new("c","ui","Gate I.\nHelp")], new());
        Assert.Equal(new[] { "Gate QX71.", "Help", whole.Text }, ui.Input.Texts);
        Assert.Equal(new[] { "ui", "ui", "menu" }, ui.Input.Contexts!.Select(c => c.Kind));
        var results = ui.Restore(["QX71号门", "帮助", "让ZXVA等一会儿。"]);
        Assert.Equal("I号门\n帮助", results["a"]);
        Assert.Equal(results["a"], results["c"]);
        Assert.Equal("让[who]等一会儿。", RenPyTextProtector.Restore(results["b"], line));
        Assert.Throws<TranslationProviderException>(() => ui.Restore(["门","帮助","让ZXVA等一会儿。"]));
        Assert.Throws<TranslationProviderException>(() => ui.Restore(["QX71号门","帮助","让他等一会儿。"]));
        var literal = OfflineTranslationProvider.PrepareOfflineUi([new("n","ui","123")], new());
        Assert.Empty(literal.Input.Texts);
        Assert.Equal("123", literal.Restore([])["n"]);
    }

    [Fact]
    public async Task MixedResultsArriveInCompletionOrderWithLiveProgress()
    {
        var events = new List<string>();
        var count = await OfflineWorkerClient.ReadChaptersAsync("g", [2,1,1],
            Frames(Failed, Progress, """{"type":"chapter","id":"g","index":2,"texts":["丙"]}""", Success, Complete),
            (index, texts, error) =>
            {
                Assert.NotEqual(texts is null, error is null);
                events.Add($"{index}:{error ?? string.Join("", texts!)}");
            }, default, live:true, progress:(index, done) => events.Add($"p{index}:{done}"));
        Assert.Equal(3, count);
        Assert.Equal(new[] { "1:CHAPTER_ALIGNMENT", "p0:1", "2:丙", "0:甲乙" }, events);
    }

    [Fact]
    public async Task LiveProgressIsMonotoneAndBoundedPerChapterUntilItsOwnTerminal()
    {
        const string one = """{"type":"progress","id":"g","index":1,"done":1}""";
        const string two = """{"type":"progress","id":"g","index":1,"done":2}""";
        const string three = """{"type":"progress","id":"g","index":1,"done":3}""";
        var reported = new List<(int, int)>();
        await OfflineWorkerClient.ReadChaptersAsync("g", [2,3],
            Frames(one, Progress, Success, two, Failed, Complete), (_,_,_) => { }, default,
            live:true, progress:(index, done) => reported.Add((index, done)));
        Assert.Equal(new[] { (1,1), (0,1), (1,2) }, reported);
        foreach (var frames in new[] { Frames(one, one), Frames(two, one), Frames(three), Frames(Failed, one) })
        {
            await Assert.ThrowsAsync<TranslationProviderException>(() =>
                OfflineWorkerClient.ReadChaptersAsync("g", [2,3], frames, (_,_,_) => { }, default, live:true));
        }
    }

    [Theory]
    [InlineData("""{"id":"g","type":"chapter","index":0,"texts":["a"]}""")]
    [InlineData("""{"id":"g","type":"chapter","index":0,"texts":["a","b","c"]}""")]
    [InlineData("""{"id":"g","type":"chapter","index":0,"texts":["a",1]}""")]
    [InlineData("""{"id":"g","type":"chapter","index":0,"texts":["a"," "]}""")]
    [InlineData("""{"id":"g","type":"chapter","index":0,"texts":["a","b\nc"]}""")]
    [InlineData("""{"id":"g","type":"chapter","index":0,"texts":["a","b"],"error":"INPUT_LIMIT"}""")]
    [InlineData("""{"id":"g","type":"chapter","index":0,"error":"private diagnostic"}""")]
    [InlineData("""{"id":"g","type":"chapter","index":0,"index":0,"texts":["a","b"]}""")]
    [InlineData("""{"id":"g","type":"chapter","index":-1,"texts":["a","b"]}""")]
    [InlineData("""{"id":"g","type":"chapter","index":1,"texts":["a","b"]}""")]
    [InlineData("""{"id":"g","type":"chapter","index":"0","texts":["a","b"]}""")]
    [InlineData("""{"id":"other","type":"chapter","index":0,"texts":["a","b"]}""")]
    [InlineData("""{"id":"g","type":"item","index":0,"text":"a"}""")]
    [InlineData("""{"id":"g","type":"progress","index":0,"done":2}""")]
    [InlineData("""{"id":"g","type":"complete","cancelled":0}""")]
    [InlineData("""{"id":"g","type":"complete"}""")]
    [InlineData("""{"id":"g","texts":["a","b"]}""")]
    [InlineData("null")]
    [InlineData(Complete)]
    [InlineData(Cancelled)]
    public async Task MalformedOrPartialFramesNeverPublishAChapter(string frame)
    {
        var failure = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            OfflineWorkerClient.ReadChaptersAsync("g", [2], Frames(frame), (_,_,_) => Assert.Fail(), default, live:true));
        Assert.Equal("OFFLINE_INVALID_RESPONSE", failure.ErrorCode);
        Assert.DoesNotContain("private diagnostic", failure.Message);
    }

    [Fact]
    public async Task DuplicateOrStaleFramesCannotOverwriteACompletedSibling()
    {
        foreach (var repeated in new[] { Success, Progress, Complete, """{"id":"g","error":"INPUT_LIMIT"}""" })
        {
            int calls = 0;
            await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadChaptersAsync(
                "g", [2,1], Frames(Success, repeated), (_,_,_) => calls++, default, live:true,
                terminalRejection:() => Assert.Fail()));
            Assert.Equal(1, calls);
        }
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadChaptersAsync(
            "g", [2], Frames(Progress), (_,_,_) => Assert.Fail(), default));
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadChaptersAsync(
            "g", [2], Frames(Progress, Progress), (_,_,_) => Assert.Fail(), default, live:true));
    }

    [Theory]
    [InlineData(Cancelled)]
    [InlineData(Complete)]
    public async Task CancellationDrainsOnlyThisRequestEvenWhenRacingWithCompletion(string final)
    {
        using var cancellation = new CancellationTokenSource();
        var calls = new List<int>();
        var read = Frames(Failed, Progress, Success, final, """{"id":"next"}""");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OfflineWorkerClient.ReadChaptersAsync(
            "g", [2,1], read, (index,_,_) =>
            {
                calls.Add(index);
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }, cancellation.Token, live:true, progress:(_,_) => Assert.Fail()));
        Assert.Equal(1, Assert.Single(calls));
        using var next = await read();
        Assert.Equal("next", next.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task CancellationAcceptsAFinalSubsetButRejectsAnotherRequestsTerminal()
    {
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OfflineWorkerClient.ReadChaptersAsync(
            "g", [2,1], Frames(Failed, Cancelled), (_,_,_) => Assert.Fail(), cancelled));
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadChaptersAsync(
            "g", [2,1], Frames(Failed, Cancelled.Replace("\"g\"", "\"other\"")), (_,_,_) => Assert.Fail(), cancelled));
    }

    [Fact]
    public async Task GroupDoesNotReturnWhileTheCancelledReaderCanStillInvokeCallbacks()
    {
        using var stop = new CancellationTokenSource();
        var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callbacks = 0, interrupted = 0, reads = 0;
        async Task<JsonDocument> Read()
        {
            if (++reads == 1) return JsonDocument.Parse(Progress);
            await tail.Task;
            return JsonDocument.Parse(reads == 2 ? Success : Cancelled);
        }
        var request = OfflineWorkerClient.RunGroupAsync(_ =>
            OfflineWorkerClient.ReadChaptersAsync("g", [2], Read, (_,_,_) => callbacks++, stop.Token,
                live:true, progress:(_,_) => { callbacks++; stop.Cancel(); }),
            stop.Token, () => interrupted++, TimeSpan.FromSeconds(2));
        Assert.True(stop.IsCancellationRequested);
        Assert.False(request.IsCompleted);
        tail.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.Equal(3, reads);
        Assert.Equal(1, callbacks);
        Assert.Equal(0, interrupted);
    }

    [Fact]
    public async Task StalledPipeIsInterruptedOnceAndJoinedBeforeReportingCancellation()
    {
        using var stop = new CancellationTokenSource();
        var blocked = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int interrupts = 0;
        bool joined = false;
        var request = OfflineWorkerClient.RunGroupAsync(async _ =>
        {
            try { return await blocked.Task; } // Simulate a read ignoring its cancellation token.
            finally { joined = true; }
        }, stop.Token, () =>
        {
            Interlocked.Increment(ref interrupts);
            blocked.TrySetException(new IOException("Pipe closed"));
        }, TimeSpan.FromMilliseconds(30));
        stop.Cancel();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => request.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.Equal(stop.Token, cancelled.CancellationToken);
        Assert.True(joined);
        Assert.Equal(1, interrupts);
    }

    [Fact]
    public async Task ACancelledAdmissionNeverStartsOrInterruptsAnotherRequest()
    {
        int sent = 0, interrupted = 0;
        using var stop = new CancellationTokenSource();
        async Task<int> Send() => await OfflineWorkerClient.RunGroupAsync(
            _ => Task.FromResult(++sent), stop.Token, () => interrupted++, TimeSpan.Zero);
        Assert.Equal(1, await Send());
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(Send);
        Assert.Equal(1, sent);
        Assert.Equal(0, interrupted);
    }

    [Fact]
    public async Task MatchingGroupRejectionIsTerminalAndLegacyChapterProtocolStillWorks()
    {
        bool rejected = false;
        var failure = await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadChaptersAsync(
            "g", [1], Frames("""{"id":"g","error":"INPUT_LIMIT"}"""), (_,_,_) => Assert.Fail(), default,
            terminalRejection:() => rejected = true));
        Assert.True(rejected);
        Assert.Equal("OFFLINE_CHAPTER_LIMIT", failure.ErrorCode);
        int done = 0;
        var legacy = await OfflineWorkerClient.ReadTranslationsAsync("g", 2, Frames(
            """{"id":"g","type":"progress","done":1}""",
            """{"id":"g","texts":["甲","乙"],"cancelled":false}"""), null, default, n => done=n);
        Assert.Equal(1, done);
        Assert.Equal(new[]{"甲","乙"}, legacy);
    }
}
