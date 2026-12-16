using System.Text.Json.Nodes;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed partial class RpgMakerScreenRuntimeTests
{
    [Theory]
    [InlineData(65)]
    [InlineData(95)]
    public async Task DefaultModeContinuesAConfirmedStraightListWhileThePlayerStaysOnItsFirstPage(int count)
    {
        var entries = Enumerable.Range(1, count).Select(i => Entry("Continuous story " + i, i))
            .Concat(new[] { new CatalogEntry("dialogue", "Unknown next event", "", "www/data/Map001.json",
                "$.events[2].pages[0].list[1].parameters[0]") }).ToArray();
        await using var fixture = new Fixture(entries);
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Continuous story 1", 1), Row("Continuous story 2", 2)));
        await fixture.WaitCached("Continuous story " + count);
        var story = fixture.Provider.Starts;
        Assert.Equal(["Continuous story 1", "Continuous story 2"], story.Take(2).OrderBy(text => text));
        Assert.Equal(Enumerable.Range(3, count - 2).Select(i => "Continuous story " + i), story.Skip(2));
        Assert.DoesNotContain("Unknown next event", story);
        fixture.SaveTrace("default-confirmed-straight-list-through-" + count + ".json");
    }

    [Fact]
    public async Task MovementInsideTheFinalCompletedPrefixRetainsItsActiveContinuation()
    {
        await using var fixture = new Fixture(Enumerable.Range(1, 95).Select(i => Entry("Retained story " + i, i)).ToArray(),
            blocked: "Retained story 40");
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Retained story 1", 1), Row("Retained story 2", 2)));
        await fixture.Provider.WaitStarted("Retained story 40");
        var generation = fixture.FocusGeneration;
        await fixture.Send(Page(2, 2, Row("Retained story 10", 10), Row("Retained story 11", 11)));
        await fixture.WaitResolved("Retained story 10");
        await fixture.SendHud("Retained continuation acknowledgement");
        await fixture.WaitRequested("Retained continuation acknowledgement");
        Assert.Equal(generation, fixture.FocusGeneration);
        Assert.False(fixture.Provider.HasCancelled("Retained story 40"));
        fixture.Provider.Release.TrySetResult();
        await fixture.WaitCached("Retained story 95");
        Assert.All(Enumerable.Range(1, 95), i => Assert.Equal(1, fixture.Provider.Starts.Count(text => text == "Retained story " + i)));
        fixture.SaveTrace("default-cached-prefix-movement-retains-continuation.json");
    }

    [Fact]
    public async Task JumpOutsideTheCompletedPrefixPreemptsTheOldContinuation()
    {
        await using var fixture = new Fixture(Enumerable.Range(1, 95).Select(i => Entry("Jump story " + i, i)).ToArray(),
            blocked: "Jump story 32");
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Jump story 1", 1), Row("Jump story 2", 2)));
        await fixture.Provider.WaitStarted("Jump story 32");
        await fixture.Send(Page(2, 2, Row("Jump story 80", 80), Row("Jump story 81", 81)));
        await fixture.Provider.WaitCancelled("Jump story 32");
        await fixture.WaitCached("Jump story 95");
        Assert.False(fixture.Cached("Jump story 32"));
        var current = Array.FindIndex(fixture.Provider.Starts, text => text is "Jump story 80" or "Jump story 81");
        var latest = fixture.Provider.Starts.Skip(current).ToArray();
        Assert.Equal(["Jump story 80", "Jump story 81"], latest.Take(2).OrderBy(text => text));
        Assert.Equal(Enumerable.Range(82, 14).Select(i => "Jump story " + i), latest.Skip(2));
        fixture.SaveTrace("default-untranslated-jump-preempts-old-continuation.json");
    }

    [Theory]
    [InlineData(102)]
    [InlineData(103)]
    [InlineData(104)]
    [InlineData(111)]
    [InlineData(112)]
    [InlineData(113)]
    [InlineData(115)]
    [InlineData(117)]
    [InlineData(119)]
    [InlineData(129)]
    [InlineData(122)]
    [InlineData(205)]
    [InlineData(777)]
    [InlineData(355)]
    [InlineData(356)]
    [InlineData(411)]
    [InlineData(412)]
    public async Task UnknownControlBoundaryStopsContinuationUntilRealProgressConfirmsTheOtherSide(int code)
    {
        var entries = Enumerable.Range(1, 20).Select(i => Entry("Fenced story " + i, i)).ToArray();
        await using var fixture = new Fixture(entries);
        var path = Path.Combine(fixture.GameRoot, "www/data/Map001.json");
        var document = JsonNode.Parse(File.ReadAllText(path))!;
        document["events"]![1]!["pages"]![0]!["list"]![10]!["code"] = code;
        File.WriteAllText(path, document.ToJsonString());
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Fenced story 1", 1), Row("Fenced story 2", 2)));
        await fixture.WaitCached("Fenced story 9");
        await fixture.SendHud("Control fence acknowledgement");
        await fixture.WaitRequested("Control fence acknowledgement");
        Assert.DoesNotContain("Fenced story 10", fixture.Provider.Starts);
        Assert.DoesNotContain("Fenced story 11", fixture.Provider.Starts);
        await fixture.Send(Page(2, 2, Row("Fenced story 11", 11), Row("Fenced story 12", 12)));
        await fixture.WaitCached("Fenced story 20");
        Assert.DoesNotContain("Fenced story 10", fixture.Provider.Starts);
        fixture.SaveTrace("default-control-fence-" + code + "-requires-real-progress.json");
    }

    [Theory]
    [InlineData(@"\CE[487]")]
    [InlineData(@"\EVAL[interpreter.jumpTo(80)]")]
    [InlineData(@"\JS[interpreter._index=80]")]
    [InlineData("\u001bCE[487]")]
    public async Task InlineMessageCodeStopsForecastButItsActualVisibleTextStillTranslates(string control)
    {
        var entries = Enumerable.Range(1, 20).Select(i => Entry("Inline story " + i + (i == 10 ? control : ""), i)).ToArray();
        await using var fixture = new Fixture(entries);
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row(entries[0].Text, 1), Row(entries[1].Text, 2)));
        await fixture.WaitCached(entries[8].Text);
        await fixture.SendHud("Inline fence acknowledgement");
        await fixture.WaitRequested("Inline fence acknowledgement");
        Assert.DoesNotContain(entries[9].Text, fixture.Provider.Starts);
        Assert.DoesNotContain(entries[10].Text, fixture.Provider.Starts);
        await fixture.Send(Page(2, 2, Row(entries[9].Text, 10)));
        await fixture.WaitCached(entries[9].Text);
        await fixture.SendHud("Inline current acknowledgement");
        await fixture.WaitRequested("Inline current acknowledgement");
        Assert.DoesNotContain(entries[10].Text, fixture.Provider.Starts);
        fixture.SaveTrace("default-inline-control-" + (control.Contains("EVAL") ? "eval" : control.Contains("JS") ? "js" : control.Contains('\u001b') ? "escaped-ce" : "ce") + ".json");
    }

    [Fact]
    public async Task AUniqueCatalogTextWithoutAnExactRuntimePositionRemainsCurrentOnly()
    {
        await using var fixture = new Fixture(Enumerable.Range(1, 65).Select(i => Entry("Unique story " + i, i)).ToArray());
        await fixture.Start();
        await fixture.Send(Page(1, 1, new WireRow("dialogue", "Unique story 1", "rpgm:runtime:dialogue:unique",
            "rpgm:runtime:dialogue:unique")));
        await fixture.WaitRequested("Unique story 1");
        await fixture.SendHud("Unknown position acknowledgement");
        await fixture.WaitRequested("Unknown position acknowledgement");
        Assert.DoesNotContain("Unique story 2", fixture.Provider.Starts);
        fixture.SaveTrace("default-unique-text-without-source-is-current-only.json");
    }

    [Fact]
    public async Task AnUntranslatedResolvedPageAtACachedCommandStillPreemptsTheOldContinuation()
    {
        await using var fixture = new Fixture(Enumerable.Range(1, 95).Select(i => Entry("Raw story " + i, i)).ToArray(),
            blocked: "Raw story 40");
        await fixture.Start();
        await fixture.Send(Page(1, 1, Row("Raw story 1", 1), Row("Raw story 2", 2)));
        await fixture.Provider.WaitStarted("Raw story 40");
        var generation = fixture.FocusGeneration;
        const string resolved = "Resolved body with a new variable value";
        await fixture.Send(Page(2, 2, Row(resolved, 10) with { context = "rpgm:runtime:dialogue:" + resolved }));
        await fixture.Provider.WaitCancelled("Raw story 40");
        await fixture.Provider.WaitStarted(resolved);
        Assert.True(fixture.FocusGeneration > generation);
        Assert.True(fixture.Cached("Raw story 10"));
        Assert.False(fixture.Cached("Raw story 40"));
        fixture.SaveTrace("default-resolved-body-at-cached-command-preempts.json");
    }
}
