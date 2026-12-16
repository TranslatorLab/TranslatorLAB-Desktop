using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed partial class RpgMakerScreenRuntimeTests
{
    [Fact]
    public async Task OnlyFinalQualityFreesTheTextContinuationCapacity()
    {
        var entries = Enumerable.Range(1, 95).Select(i => Entry("Quality story " + i, i)).ToArray();
        await using var fixture = new Fixture(entries);
        var index = new CatalogSourceBatchIndex(entries);
        Assert.True(index.TryResolveAnchor("dialogue", "Quality story 1", Row("Quality story 1", 1).location, out var anchor));
        var plan = new TranslationRuntime.RuntimeForegroundPlan(anchor.Batch, 1, 0);
        var candidates = new Dictionary<string, TranslationRuntime.RuntimeMissCandidate>();
        var completed = new HashSet<string>(); var catalogCompleted = new HashSet<string>(); long sequence = 0;
        Assert.Equal(31, fixture.Runtime.TopUpForegroundPlan(plan, candidates, completed, catalogCompleted, ref sequence));
        for (var i = 1; i <= 31; i++) fixture.Cache.Publish("en", "zh-CN", "dialogue", "", "Quality story " + i,
            "草稿 " + i, TranslationResultQuality.MachineDraft, true);
        Assert.Equal(0, fixture.Runtime.TopUpForegroundPlan(plan, candidates, completed, catalogCompleted, ref sequence));
        Assert.Equal(31, plan.NextWindowOrdinal);
        for (var i = 1; i <= 31; i++) fixture.Seed("Quality story " + i);
        fixture.Runtime.CompleteSatisfiedRuntimeCandidates(candidates, completed, catalogCompleted);
        Assert.Equal(31, fixture.Runtime.TopUpForegroundPlan(plan, candidates, completed, catalogCompleted, ref sequence));
        Assert.Equal(62, plan.NextWindowOrdinal);
        Assert.All(candidates.Values, value => Assert.InRange(value.Ordinal, 31, 61));
    }

    [Fact]
    public async Task ControlIndexFailsClosedForMissingMalformedOversizeAndEscapingSourceFiles()
    {
        var entries = new[] { Entry("Bounded story", 1) };
        await using var fixture = new Fixture(entries);
        Assert.True(new CatalogSourceBatchIndex(entries).TryResolveAnchor("dialogue", entries[0].Text,
            Row(entries[0].Text, 1).location, out var anchor));
        var batch = anchor.Batch;
        var index = new RpgMakerStraightLineIndex(fixture.GameRoot);
        var path = Path.Combine(fixture.GameRoot, "www/data/Map001.json");
        File.Delete(path);
        Assert.False(index.TryGetEnd(batch, 0, out _));
        File.WriteAllText(path, "not JSON");
        Assert.False(index.TryGetEnd(batch, 0, out _));
        using (var stream = new FileStream(path, FileMode.Create)) stream.SetLength(RpgMakerStraightLineIndex.MaximumFileBytes + 1);
        Assert.False(index.TryGetEnd(batch, 0, out _));
        var escape = new CatalogSourceBatch("../Map001.json", batch.PositionedEntries);
        Assert.False(index.TryGetEnd(escape, 0, out _));
        File.WriteAllText(path, "{\"events\":[null,{\"pages\":[{\"list\":[" + string.Join(',',
            Enumerable.Repeat("{\"code\":108}", RpgMakerStraightLineIndex.MaximumCommandsPerList + 1)) + "]}]}]}");
        Assert.False(index.TryGetEnd(batch, 0, out _));
    }

    [Fact]
    public async Task ControlIndexReloadsAChangedListRatherThanReusingThePreviousFence()
    {
        var entries = Enumerable.Range(1, 20).Select(i => Entry("Reloaded story " + i, i)).ToArray();
        await using var fixture = new Fixture(entries);
        Assert.True(new CatalogSourceBatchIndex(entries).TryResolveAnchor("dialogue", entries[0].Text,
            Row(entries[0].Text, 1).location, out var anchor));
        var batch = anchor.Batch;
        var index = new RpgMakerStraightLineIndex(fixture.GameRoot);
        Assert.True(index.TryGetEnd(batch, 0, out var initial));
        Assert.Equal(20, initial);
        var path = Path.Combine(fixture.GameRoot, "www/data/Map001.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        json["events"]![1]!["pages"]![0]!["list"]![5]!["code"] = 117;
        File.WriteAllText(path, json.ToJsonString());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(1));
        Assert.True(index.TryGetEnd(batch, 0, out var next));
        Assert.Equal(4, next);
    }
}
