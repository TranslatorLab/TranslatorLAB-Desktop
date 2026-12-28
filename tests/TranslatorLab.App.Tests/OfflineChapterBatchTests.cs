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

    private static string Chapter(int index, params string[] texts) =>
        JsonSerializer.Serialize(new { type="chapter", id="g", index, texts });
    private static string Report(int index, int done) =>
        JsonSerializer.Serialize(new { type="progress", id="g", index, done });
    private static string Generation(int index, int seq) =>
        JsonSerializer.Serialize(new { type="generation", id="g", index, seq });

    [Fact]
    public async Task SingleChapterRenewsThirtyMinutesOnlyWhenTheValidatedWatermarkAdvances()
    {
        // Simulate the first pass and a long retry without wall-clock sleeps.
        int[] minutes = [1, 22, 26, 31, 38, 43, 46, 49, 52, 56];
        int[] reports = [0, 1, 1, 0, 2, 3, 1, 2, 4];
        var renewals = new List<int>();
        var visible = new List<int>();
        int index = -1;
        var deadline = TimeSpan.FromMinutes(30);
        Task<JsonDocument> Read()
        {
            index++;
            Assert.True(TimeSpan.FromMinutes(minutes[index]) < deadline);
            return Task.FromResult(index < reports.Length
                ? JsonSerializer.SerializeToDocument(new { id="g", type="progress", done=reports[index] })
                : JsonSerializer.SerializeToDocument(new { id="g", texts=new[] { "甲", "乙", "丙", "丁" } }));
        }
        var result = await OfflineWorkerClient.ReadTranslationsAsync("g", 4, Read, null, default,
            visible.Add, renewChapter: delay =>
            {
                Assert.Equal(TimeSpan.FromMinutes(30), delay);
                renewals.Add(minutes[index]);
                deadline = TimeSpan.FromMinutes(minutes[index]) + delay;
            });
        Assert.Equal(new[] { 22, 38, 43 }, renewals);
        Assert.Equal(reports, visible);
        Assert.Equal(new[] { "甲", "乙", "丙", "丁" }, result);
    }

    [Theory]
    [InlineData("""{"id":"other","type":"progress","done":1}""")]
    [InlineData("""{"id":"g","type":"progress","done":-1}""")]
    [InlineData("""{"id":"g","type":"progress","done":3}""")]
    [InlineData("""{"id":"g","type":"progress"}""")]
    public async Task InvalidSingleChapterProgressCannotRenewTheDeadline(string invalid)
    {
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadTranslationsAsync(
            "g", 2, Frames(invalid), null, default, _ => Assert.Fail(), renewChapter: _ => Assert.Fail()));
    }

    [Fact]
    public async Task CancellationAndUnrelatedFramesDoNotExtendSingleChapterTime()
    {
        using var stop = new CancellationTokenSource();
        var read = Frames("""{"id":"g","type":"progress","done":1}""",
            """{"id":"g","type":"progress","done":2}""",
            """{"id":"g","cancelled":true}""");
        int renewals = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OfflineWorkerClient.ReadTranslationsAsync(
            "g", 3, read, null, stop.Token, _ => stop.Cancel(), renewChapter: _ => renewals++));
        Assert.Equal(1, renewals);

        await OfflineWorkerClient.ReadTranslationsAsync("g", 2, Frames(
            """{"id":"g","type":"progress","done":1,"index":0}""",
            """{"id":"g","texts":["甲","乙"]}"""), null, default, _ => { }, renewChapter: _ => Assert.Fail());
        await OfflineWorkerClient.ReadTranslationsAsync("g", 2, Frames(
            """{"id":"g","type":"item","index":0,"text":"甲"}""",
            """{"id":"g","texts":["甲","乙"]}"""), null, default, renewChapter: _ => Assert.Fail());
    }

    [Fact]
    public async Task RollingGenerationRenewsActivityWithoutRepeatingProgressOrConsumingASlot()
    {
        using var request = JsonDocument.Parse(OfflineWorkerClient.EncodeChapters("g",
            [new OfflineChapterInput(["One", "Two"], "")], new(), live:false, rolling:true));
        Assert.True(request.RootElement.GetProperty("report_generation").GetBoolean());
        int generation = 0, refills = 0;
        var progress = new List<int>();
        var completed = new List<int>();
        var count = await OfflineWorkerClient.ReadChaptersAsync("g", [2],
            Frames(Progress, Generation(0, 1), Generation(0, 2), Success, Generation(1, 1),
                Chapter(1, "丙"), Complete),
            (slot, _, _) => completed.Add(slot), default, progress:(_, n) => progress.Add(n),
            refill:_ => ++refills == 1 ? new OfflineChapterInput(["Three"], "") : null,
            write:_ => Task.CompletedTask, capacity:1, reportActivity:true, generated:() => generation++);
        Assert.Equal(3, generation);
        Assert.Equal(new[] { 1 }, progress);
        Assert.Equal(new[] { 0, 0 }, completed);
        Assert.Equal(2, count);
        Assert.Equal(2, refills);
    }

    [Fact]
    public async Task OnlyNegotiatedSequentialGenerationFromPendingJobsCanRenewActivity()
    {
        var first = Generation(0, 1);
        foreach (var invalid in new[] { Frames(Generation(0, 0)), Frames(Generation(0, 2)),
            Frames(Generation(1, 1)), Frames(first, first), Frames(first, Progress, first),
            Frames(Success, first), Frames(first, """{"id":"g","error":"INPUT_LIMIT"}""") })
            await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadChaptersAsync(
                "g", [2], invalid, (_, _, _) => { }, default, refill:_ => null,
                write:_ => Task.CompletedTask, reportActivity:true, generated:() => { }));
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadChaptersAsync(
            "g", [2], Frames(first), (_, _, _) => Assert.Fail(), default, live:true));
        using var stop = new CancellationTokenSource();
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OfflineWorkerClient.ReadChaptersAsync(
            "g", [2], Frames(first, Generation(0, 2), Success, Cancelled),
            (_, _, _) => Assert.Fail(), stop.Token, refill:_ => null, write:_ => Task.CompletedTask,
            reportActivity:true, generated:() => { calls++; stop.Cancel(); }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SingleInitialAndRefillFramesCarryKnownPositionsWithoutRemovingRows()
    {
        var item = new OfflineChapterInput(["Hello [V001]", "Bye", "Wait."], "", Known:[0, 2]);
        void Verify(JsonElement frame)
        {
            Assert.Equal(item.Known, frame.GetProperty("known").EnumerateArray().Select(e => e.GetInt32()));
            Assert.Equal(item.Texts, frame.GetProperty("texts").EnumerateArray().Select(e => e.GetString()));
        }
        Verify(JsonSerializer.SerializeToElement(OfflineWorkerClient.CreateChapterRequest(
            "g", item.Texts, new(), item.Terms, item.Known)));
        using var request = JsonDocument.Parse(OfflineWorkerClient.EncodeChapters("g",
            [item, item with { Known = null }], new(), live:true, rolling:true));
        var chapters = request.RootElement.GetProperty("chapters");
        Verify(chapters[0]);
        Assert.Equal(Encoding.UTF8.GetByteCount(chapters[0].GetRawText()), OfflineWorkerClient.ChapterWireBytes(item));
        Assert.False(chapters[1].TryGetProperty("known", out _));
        int extra = 0;
        await OfflineWorkerClient.ReadChaptersAsync("g", [2],
            Frames(Chapter(1, "Hello [V001]", "再见", "Wait."), Success, Complete), (_, _, _) => { }, default,
            refill:slot => slot == 1 ? item : null, write:line =>
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("chapter", out var frame)) { Verify(frame); extra++; }
                return Task.CompletedTask;
            });
        Assert.Equal(1, extra);
    }

    [Fact]
    public void KnownPositionsMustBeValidSparseAndCoveredByTheWireBudget()
    {
        var item = new OfflineChapterInput(["One", "Two", "Three"], "");
        void Reject(OfflineChapterInput input) =>
            Assert.Throws<TranslationProviderException>(() => OfflineWorkerClient.EncodeChapters(
                "g", [input], new(), live:false));
        int[][] invalid = [[0, 0], [2, 1], [0, 1, 2], [-1], [3]];
        foreach (var indices in invalid) Reject(item with { Known = indices });
        Reject(item with { Known = [0], Contexts = [new(), new(), new()] });
        var large = new OfflineChapterInput(Enumerable.Repeat("x", 39_000).ToArray(), "");
        Assert.True(OfflineWorkerClient.ChapterWireBytes(large) < 255 * 1024);
        Reject(large with { Known = Enumerable.Range(0, 38_999).ToArray() });
    }

    [Fact]
    public async Task RollingPrimesUnusedSlotsAndSendsFinishBeforeReadingWhenWorkRunsOut()
    {
        var first = new OfflineChapterInput(["Hello [V001]", "Bye"], "Gate=门");
        var request = OfflineWorkerClient.EncodeChapters("g", [first], new(), live:true, rolling:true);
        using var envelope = JsonDocument.Parse(request);
        var root = envelope.RootElement;
        Assert.Equal("game-rolling-v1", root.GetProperty("prompt_profile").GetString());
        Assert.True(root.GetProperty("live").GetBoolean());
        Assert.Equal("Gate=门", root.GetProperty("chapters")[0].GetProperty("terms").GetString());
        var writes = new List<string>();
        var slots = new List<int>();
        var results = new List<int>();
        OfflineChapterInput? Refill(int slot)
        {
            slots.Add(slot);
            return slot == 1 ? new(["Back"], "", [new(Kind:"ui")]) : null;
        }
        var read = Frames(Chapter(1, "返回"), Success, Complete);
        var total = await OfflineWorkerClient.ReadChaptersAsync("g", [2], () =>
        {
            Assert.Equal(2, writes.Count);
            return read();
        }, (slot, _, _) => results.Add(slot), default, live:true, refill:Refill,
            write:line => { writes.Add(line); return Task.CompletedTask; });
        Assert.Equal(2, total);
        Assert.Equal(new[] { 1, 2 }, slots);
        Assert.Equal(new[] { 1, 0 }, results);
        using var extra = JsonDocument.Parse(writes[0]);
        var frame = extra.RootElement;
        Assert.Equal("refill", frame.GetProperty("type").GetString());
        Assert.Equal("g", frame.GetProperty("id").GetString());
        Assert.Equal(1, frame.GetProperty("index").GetInt32());
        Assert.Equal("ui", frame.GetProperty("chapter").GetProperty("contexts")[0].GetProperty("kind").GetString());
        Assert.Equal("""{"type":"finish","id":"g"}""", writes[1]);
    }

    [Fact]
    public async Task RollingReusesTheCompletedSlotButNeverItsWireIdOrProgress()
    {
        var pending = Enumerable.Repeat(2, 32).ToArray();
        string[] events = [Report(7, 1), Chapter(7, "甲", "乙"), Failed, Report(32, 1), Report(32, 2),
            Chapter(32, "一", "二", "三"), Chapter(33, "补位"),
            ..Enumerable.Range(0,32).Where(i => i is not (7 or 1)).Select(i => Chapter(i,"甲","乙")), Complete];
        var order = new List<string>();
        int refillCount = 0;
        var count = await OfflineWorkerClient.ReadChaptersAsync("g", pending, Frames(events),
            (slot, texts, error) => order.Add($"c{slot}:{error ?? texts![0]}"), default, live:true,
            progress:(slot, done) => order.Add($"p{slot}:{done}"),
            refill:slot =>
            {
                order.Add($"r{slot}");
                return ++refillCount switch
                {
                    1 => new OfflineChapterInput(["One", "Two", "Three"], ""),
                    2 => new OfflineChapterInput(["Next"], ""),
                    _ => null
                };
            },
            write:line =>
            {
                using var doc = JsonDocument.Parse(line);
                order.Add(doc.RootElement.TryGetProperty("index", out var index) ? "w" + index.GetInt32() : "finish");
                return Task.CompletedTask;
            });
        Assert.Equal(34, count);
        Assert.Equal(new[] { "p7:1", "c7:甲", "r7", "w32", "c1:CHAPTER_ALIGNMENT", "r1", "w33",
            "p7:1", "p7:2", "c7:一", "r7", "finish", "c1:补位" }, order.Take(13));
        Assert.Equal(3, refillCount);
        Assert.Single(order, e => e == "finish");
    }

    [Theory]
    [InlineData("{}",32)]
    [InlineData("{\"chapter_slots\":8}",8)]
    [InlineData("{\"chapter_slots\":768}",768)]
    [InlineData("{\"chapter_slots\":4096}",4096)]
    public void CapacityIsAdvertisedByTheActualLoadedWorker(string frame,int slots)
    {
        using var doc = JsonDocument.Parse(frame);
        Assert.Equal(slots,OfflineWorkerClient.RollingCapacity(doc.RootElement));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("true")]
    [InlineData("4097")]
    [InlineData("1.7")]
    public void InvalidCapacityIsNotAnAllocationRequest(string number)
    {
        using var doc = JsonDocument.Parse("{\"chapter_slots\":" + number + "}");
        Assert.Throws<TranslationProviderException>(() => OfflineWorkerClient.RollingCapacity(doc.RootElement));
    }

    [Fact]
    public async Task SmallDeviceDrainsInitialEnvelopeAndRetainsActivityWithoutPublishingPartialText()
    {
        int finished = 0, reserved = 0, activity = 0;
        List<string> messages = [];
        string[] frames = [Report(20,1), ..Enumerable.Range(0,32).Select(i=>Chapter(i,"一","二")),Chapter(32,"三"),Complete];
        int total = await OfflineWorkerClient.ReadChaptersAsync("g",Enumerable.Repeat(2,32).ToArray(),
            Frames(frames),(_,_,_)=>finished++,default,progress:(i,n)=>
            {
                Assert.Equal(20,i);
                Assert.Equal(1,n);
                Assert.Equal(0,finished);
                activity++;
            },refill:i=>
            {
                Assert.True(finished>=29);
                return reserved++==0 ? new(["More"],"") : null;
            },write:line=>{messages.Add(line); return Task.CompletedTask;},capacity:4,reportActivity:true);
        Assert.Equal(1,activity);
        Assert.Equal(33,total);
        Assert.Equal(2,messages.Count);
    }

    [Fact]
    public async Task BufferedIpcKeepsBackToBackAndSplitUnicodeFramesAndRejectsOverruns()
    {
        var reply = new string('字',23000);
        var reader = new OfflineWorkerClient.FrameReader(new StringReader(
            "\"首\"\r\n\"" + reply + "\"\n\"尾\"\n"+new string('x',256*1024+1)));
        foreach (var entry in new[] { "首",reply,"尾" })
        {
            using var doc = await reader.NextAsync(default);
            Assert.Equal(entry,doc.RootElement.GetString());
        }
        await Assert.ThrowsAsync<IOException>(()=>reader.NextAsync(default));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(32)]
    [InlineData(96)]
    [InlineData(768)]
    [InlineData(4096)]
    public async Task RollingCanProcessManyWindowsOutOfOrderWithinNegotiatedLimit(int capacity)
    {
        const int total = 2049;
        int issued = 1, finish = 0, completed = 0;
        var live = new Dictionary<int,int> { [0] = 0 };
        var available = new Queue<int>();
        var order = new Random(144);
        Task<JsonDocument> Read()
        {
            if (live.Count == 0)
            {
                Assert.Equal(1, finish);
                return Task.FromResult(JsonDocument.Parse(Complete));
            }
            var job = live.ElementAt(order.Next(live.Count));
            return Task.FromResult(JsonDocument.Parse(Chapter(job.Key, job.Key.ToString())));
        }
        Task Write(string line)
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.GetProperty("type").GetString() == "finish") finish++;
            else
            {
                var id = root.GetProperty("index").GetInt32();
                Assert.Equal(issued++, id);
                int slot = available.Dequeue();
                Assert.InRange(slot, 0, capacity-1);
                Assert.DoesNotContain(slot, live.Values);
                live.Add(id, slot);
                Assert.InRange(live.Count, 1, capacity);
            }
            return Task.CompletedTask;
        }
        int received = await OfflineWorkerClient.ReadChaptersAsync("g", [1], Read, (slot, texts, error) =>
        {
            int id = int.Parse(Assert.Single(texts!)!);
            Assert.True(live.Remove(id, out int expected));
            Assert.Equal(expected, slot);
            completed++;
        }, default, refill:slot =>
        {
            Assert.Equal(0, finish);
            if (issued >= total) return null;
            available.Enqueue(slot);
            return new(["Next"], "");
        }, write:Write, capacity:capacity);
        Assert.Equal(total, received);
        Assert.Equal(total, completed);
        Assert.Equal(1, finish);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("stale-progress")]
    [InlineData("future")]
    [InlineData("incomplete")]
    [InlineData("mismatch")]
    [InlineData("worker-cancelled")]
    public async Task RollingRejectsStaleOrUnsolicitedFramesAfterARefill(string problem)
    {
        var bad = problem switch
        {
            "duplicate" => Success,
            "stale-progress" => Progress,
            "future" => Chapter(33, "甲"),
            "incomplete" => Complete,
            "mismatch" => Chapter(32, "甲", "乙"),
            _ => Cancelled
        };
        int published = 0;
        var error = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            OfflineWorkerClient.ReadChaptersAsync("g", Enumerable.Repeat(2, 32).ToArray(), Frames(Success, bad),
                (_,_,_) => published++, default, live:true, refill:_ => new(["Only one"], ""),
                write:_ => Task.CompletedTask));
        Assert.Equal("OFFLINE_INVALID_RESPONSE", error.ErrorCode);
        Assert.Equal(1, published);
    }

    [Theory]
    [InlineData("too-large")]
    [InlineData("controls")]
    [InlineData("contexts")]
    public async Task RollingRejectsAnInvalidRefillBeforeSendingIt(string problem)
    {
        var value = problem switch
        {
            "too-large" => new OfflineChapterInput([new string('文', 90_000)], ""),
            "controls" => new OfflineChapterInput(["one\ntwo"], ""),
            _ => new OfflineChapterInput(["one", "two"], "", [new()])
        };
        await Assert.ThrowsAsync<TranslationProviderException>(() =>
            OfflineWorkerClient.ReadChaptersAsync("g", [2], Frames(), (_,_,_) => Assert.Fail(), default,
                refill:_ => value, write:_ => throw new InvalidOperationException("Unexpected write.")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RollingCancellationStopsRefillsAndDrainsWithoutLateCallbacks(bool cancelInRefill)
    {
        using var stop = new CancellationTokenSource();
        int callbacks = 0, refills = 0, writes = 0;
        var read = Frames(Success, Failed, Cancelled, """{"id":"next"}""");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OfflineWorkerClient.ReadChaptersAsync("g", Enumerable.Repeat(2, 32).ToArray(), read, (_,_,_) =>
            {
                callbacks++;
                if (!cancelInRefill) stop.Cancel();
            }, stop.Token, refill:_ =>
            {
                refills++;
                stop.Cancel();
                return new(["Late"], "");
            }, write:_ => { writes++; return Task.CompletedTask; }));
        Assert.Equal(1, callbacks);
        Assert.Equal(cancelInRefill ? 1 : 0, refills);
        Assert.Equal(0, writes);
        using var following = await read();
        Assert.Equal("next", following.RootElement.GetProperty("id").GetString());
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
        var rolling = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            provider.TranslateRollingAsync([big, big], new(), (_,_,_) => Assert.Fail(), default, false, null,
                _ => throw new InvalidOperationException("Invalid initial request cannot admit more work.")));
        Assert.Equal("OFFLINE_CHAPTER_LIMIT", rolling.ErrorCode);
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
            await tail.Task.ConfigureAwait(false);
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
