using System.Text;
using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class OfflineChapterReasonTests
{
    [Theory]
    [InlineData("CHAPTER_ROW_IDS")]
    [InlineData("CHAPTER_ROW_LIMIT")]
    [InlineData("CHAPTER_SHIFT")]
    [InlineData("CHAPTER_REPEAT")]
    [InlineData("CHAPTER_COPY")]
    [InlineData("CHAPTER_NOTE")]
    public async Task SingleAndGroupFailuresRetainOnlyAnAgreedCode(string code)
    {
        bool terminal = false;
        var error = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            OfflineWorkerClient.ReadTranslationsAsync("id",1,() => Task.FromResult(
                JsonSerializer.SerializeToDocument(new {id="id",error=code})),null,default,
                chapterProgress:_=>{},terminalRejection:()=>terminal=true));
        Assert.True(terminal);
        var single = new OfflineChapterFailure(8,10,error.ErrorCode);
        Assert.Equal(code,single.Code);
        var frames = new Queue<JsonDocument>();
        frames.Enqueue(JsonSerializer.SerializeToDocument(new {type="chapter",id="id",index=0,error=code}));
        frames.Enqueue(JsonSerializer.SerializeToDocument(new {type="complete",id="id",cancelled=false}));
        string? reported = null;
        await OfflineWorkerClient.ReadChaptersAsync("id",[10],() => Task.FromResult(frames.Dequeue()),
            (_,result,reason)=>{ Assert.Null(result); reported=reason; },default);
        Assert.Empty(frames);
        var failure = new OfflineChapterFailure(8,10,reported);
        Assert.Equal(single,failure);
        var json = JsonSerializer.SerializeToElement(failure);
        Assert.Equal(3,json.EnumerateObject().Count());
        Assert.Equal(9,json.GetProperty("Chapter").GetInt32());
        Assert.Equal(code,json.GetProperty("Code").GetString());
    }

    [Theory]
    [InlineData("CHAPTER_SHIFT: private")]
    [InlineData("OFFLINE_CHAPTER_ROW_IDS/private.txt")]
    [InlineData("CHAPTER_NOTE\nsample")]
    public async Task ArbitrarySuffixesAreNeverPromotedToDiagnostics(string code)
    {
        Assert.Equal("CHAPTER_FAILED",new OfflineChapterFailure(0,2,code).Code);
        var error = await Assert.ThrowsAsync<TranslationProviderException>(() =>
            OfflineWorkerClient.ReadChaptersAsync("id",[2],() => Task.FromResult(
                JsonSerializer.SerializeToDocument(new {type="chapter",id="id",index=0,error=code})),
                (_,_,_)=>Assert.Fail("Untrusted detail accepted"),default));
        Assert.DoesNotContain(code,error.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"chapter_errors":null}""")]
    [InlineData("""{"chapter_errors":"2"}""")]
    [InlineData("""{"chapter_errors":true}""")]
    [InlineData("""{"chapter_errors":[2]}""")]
    [InlineData("""{"chapter_errors":2.0}""")]
    [InlineData("""{"chapter_errors":1}""")]
    [InlineData("""{"chapter_errors":3}""")]
    [InlineData("""{"chapter_errors":2147483648}""")]
    public async Task OnlyExplicitSupportOnTheCurrentWorkerEnablesV2(string olderReady)
    {
        const string marker = "文,\"report_chapter_errors\":true}";
        var frames = new List<string>();
        foreach (int[]? known in new int[]?[] { null, [0] })
        {
            frames.Add(JsonSerializer.Serialize(OfflineWorkerClient.CreateChapterRequest(
                "g", [marker, "Two"], new(), marker, known)));
            foreach (bool rolling in new[] { false, true })
                frames.Add(OfflineWorkerClient.EncodeChapters("g",
                    [new OfflineChapterInput([marker, "Two"], marker, Known: known)], new(), false, rolling));
        }

        await using var worker = new OfflineWorkerClient();
        void Check(bool v2)
        {
            foreach (var encoded in frames)
            {
                var wire = worker.NegotiateChapterErrors(encoded);
                Assert.Equal(Encoding.UTF8.GetByteCount(encoded), Encoding.UTF8.GetByteCount(wire));
                using var request = JsonDocument.Parse(wire);
                var root = request.RootElement;
                var reporting = root.GetProperty("report_chapter_errors");
                if (v2) Assert.Equal("v2", reporting.GetString());
                else Assert.True(reporting.GetBoolean());
                var job = root.TryGetProperty("chapters", out var chapters) ? chapters[0] : root;
                Assert.Equal(marker, job.GetProperty("texts")[0].GetString());
                Assert.Equal(marker, job.GetProperty("terms").GetString());
            }
        }
        Check(false);
        worker.SetWorkerCapabilities(JsonSerializer.SerializeToElement(new { chapter_errors = 2 }));
        Check(true);
        var other = JsonSerializer.Serialize(OfflineWorkerClient.CreateRequest("g", [marker], new(), null));
        Assert.Equal(other, worker.NegotiateChapterErrors(other));
        using var legacy = JsonDocument.Parse(olderReady);
        worker.SetWorkerCapabilities(legacy.RootElement);
        Check(false);
        worker.SetWorkerCapabilities(JsonSerializer.SerializeToElement(new { chapter_errors = 2 }));
        Check(true);
        worker.SetWorkerCapabilities();
        Check(false);
    }

    [Fact]
    public async Task NegotiatedRollingFrameFitsTheSamePhysicalLineLimit()
    {
        await using var worker = new OfflineWorkerClient();
        string Encode(string text) =>
            OfflineWorkerClient.EncodeChapters("id", [new([text], "")], new(), false, rolling:true);
        const string sample = "文\"\\";
        const int limit = 256 * 1024;
        var padding = limit - Encoding.UTF8.GetByteCount(Encode(sample) + Environment.NewLine);
        var full = sample + new string('x', padding);
        var encoded = Encode(full);
        Assert.Equal(limit, Encoding.UTF8.GetByteCount(encoded + Environment.NewLine));
        worker.SetWorkerCapabilities(JsonSerializer.SerializeToElement(new { chapter_errors = 2 }));
        var upgraded = worker.NegotiateChapterErrors(encoded);
        Assert.Equal(limit, Encoding.UTF8.GetByteCount(upgraded + Environment.NewLine));
        Assert.NotEqual(encoded, upgraded);
        Assert.Throws<TranslationProviderException>(() => Encode(full + "x"));
    }
}
