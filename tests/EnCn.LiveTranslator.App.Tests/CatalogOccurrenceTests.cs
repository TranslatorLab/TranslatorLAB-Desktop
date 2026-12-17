
using System.Reflection;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CatalogOccurrenceTests
{
    [Fact]
    public async Task SourceCatalogAndCreatorShareLogicalLinesWithoutPrivateArguments()
    {
        using var fixture=new FixtureDirectory();
        fixture.Write("game/story.rpy",""""
            define paths = (
                "This is a private configuration entry."
            )
            label start:
                "Speaker" "Meet me
                    at the gate."
                e """First paragraph.

                    Second paragraph."""
                show text "One month later.":
                    xalign 0.5
                show expression Text("Chapter two.", font="Never translate this")
                menu:
                    "Go ahead" if ready:
                        pass
            screen options():
                textbutton _("New game") action ShowMenu("Internal panel name")
                text "Total score: " + str(points)
            init python:
                thing = _("Do not send this string.")
            """");
        fixture.Write("game/zz_translatorlab_switch.rpy","label start:\n    \"Generated helper.\"\n");
        var scan=await CreatorRenPy.ScanProjectAsync(fixture.Path,default);
        var live=new GameTextCatalogScanner().ScanDirectory(fixture.Path,GameEngineKind.RenPy);
        string[] expected=["Meet me at the gate.","First paragraph.","Second paragraph.",
            "One month later.","Chapter two.","Go ahead","New game"];
        Assert.Equal(expected,scan.Lines.Keys);
        Assert.Equal(expected.Order(),live.Select(e=>e.Text).Order());
        Assert.Contains(live,e=>e.Node=="line:5" && e.Context=="label:start" && e.Text==expected[0]);
        Assert.Contains(live,e=>e.Kind=="menu" && e.Context=="screen:options" && e.Text=="New game");
        Assert.Contains(live,e=>e.Kind=="menu" && e.Text=="Go ahead");
    }

    [Fact]
    public void SourceLayerOffsetsAndQuotedNamesKeepTheActualDialogue()
    {
        var entries=new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines(["# comment","    \"Narrator\" \"The journey","        begins.\""],
            "game/tl/en/scene.rpy","translate:chapter",entries,default,41);
        var row=Assert.Single(entries);
        Assert.Equal("The journey begins.",row.Text);
        Assert.Equal("line:43",row.Node);
        Assert.Equal("translate:chapter",row.Context);
    }

    [Fact]
    public void SourceAndBytecodeWithRepeatedTextUseTheExactLineInTheLongestPath()
    {
        const string src="game/archive.rpa!chapter/story.rpy";
        var index=new CatalogSourceBatchIndex([
            Entry("dialogue","Repeated line.","game/story.rpy","line:77"),
            Entry("dialogue","Repeated line.",src+"c","pickle@0x10"),
            Entry("dialogue","Repeated line.",src,"line:77"),
            Entry("dialogue","Another paragraph.",src,"line:77"),
            Entry("dialogue","Repeated line.",src,"line:2"),
            Entry("dialogue","Last line.",src,"line:100")
        ]);
        Assert.True(index.TryResolveAnchor("dialogue","Repeated line.",@"C:\demo\game\chapter\story.rpy:77:start#say",out var result));
        Assert.True(result.SourceResolvedFromLocation);
        Assert.Equal(src,result.Batch.Source);
        Assert.Equal("line:77",result.Batch.Entries[result.Ordinal].Node);
        Assert.False(index.TryResolveAnchor("dialogue","Repeated line.","chapter/story.rpy:78#say",out _));
    }

    [Fact]
    public void TwoSourceCopiesWithTheSameOccurrenceStayAmbiguous()
    {
        var index=new CatalogSourceBatchIndex([
            Entry("dialogue","Same line.","game/one.rpa!story.rpy","line:21"),
            Entry("dialogue","Same line.","game/two.rpa!story.rpy","line:21")
        ]);
        Assert.False(index.TryResolveAnchor("dialogue","Same line.","game/story.rpy:21#say",out _));
    }

    [Fact]
    public async Task RenPyScanRetainsRepeatedOccurrencesAndAnchorsTheRealCurrentLine()
    {
        using var directory = new FixtureDirectory();
        var lines = Enumerable.Repeat("# unused", 101).ToArray();
        lines[0] = "label start:";
        lines[9] = "    \"Hello again.\"";
        for (var line = 11; line <= 50; line++) lines[line - 1] = "    \"Earlier scene line " + line + ".\"";
        lines[99] = "    \"Hello again.\"";
        lines[100] = "    \"Actual next dialogue.\"";
        directory.Write("game/script.rpy", string.Join("\n", lines));
        var scanner = new GameTextCatalogScanner();
        var entries = scanner.ScanDirectory(directory.Path, GameEngineKind.RenPy);
        Assert.Equal(new[] { "line:10", "line:100" }, entries.Where(e => e.Text == "Hello again.").Select(e => e.Node));
        var index = new CatalogSourceBatchIndex(entries);
        Assert.True(index.TryResolveAnchor("dialogue", "Hello again.", "script.rpy:100#say", out var current));
        Assert.Equal("line:100", current.Batch.Entries[current.Ordinal].Node);
        var window = index.CreateUniqueWindow(current.Batch, current.Ordinal, 33);
        Assert.Equal(new[] { "Hello again.", "Actual next dialogue." }, window.Entries.Select(e => e.Entry.Text));
        Assert.False(index.TryResolveAnchor("dialogue", "Hello again.", null, out _));

        var catalogPath = System.IO.Path.Combine(directory.Path, "catalog.json");
        await scanner.SaveCatalogAsync(catalogPath, entries.Concat(entries).ToArray());
        Assert.Equal(entries, await scanner.LoadCatalogAsync(catalogPath));
    }

    [Fact]
    public void CrossFileOccurrencesRemainDistinctEvenWhenTextAndContextAreIdentical()
    {
        using var directory = new FixtureDirectory();
        directory.Write("game/one.rpy", "label shared:\n    \"Same words.\"\n    \"First file next.\"");
        directory.Write("game/two.rpy", "label shared:\n    \"Same words.\"\n    \"Second file next.\"");
        var entries = new GameTextCatalogScanner().ScanDirectory(directory.Path, GameEngineKind.RenPy);
        Assert.Equal(2, entries.Count(e => e.Text == "Same words."));
        var index = new CatalogSourceBatchIndex(entries);
        Assert.False(index.TryResolveAnchor("dialogue", "Same words.", null, out _));
        Assert.True(index.TryResolveAnchor("dialogue", "Same words.", "game/two.rpy:2", out var anchor));
        Assert.Equal("game/two.rpy", anchor.Batch.Source);
        Assert.Equal("Second file next.", index.CreateUniqueWindow(anchor.Batch, anchor.Ordinal, 2).Entries[1].Entry.Text);
    }

    [Fact]
    public void RealRpgMakerScanPreservesTheSameSentenceInEveryEventPage()
    {
        using var directory = new FixtureDirectory();
        static object Page(string next) => new { list = new object[] {
            new { code = 401, parameters = new[] { "Same event words." } },
            new { code = 401, parameters = new[] { next } } } };
        var map = new { events = new object?[] { null,
            new { id = 1, pages = new[] { Page("Page zero next."), Page("Page one next.") } },
            new { id = 2, pages = new[] { Page("Event two next.") } } } };
        directory.Write("data/Map001.json", JsonSerializer.Serialize(map));
        var entries = new GameTextCatalogScanner().ScanDirectory(directory.Path, GameEngineKind.RpgMakerMv);
        Assert.Equal(3, entries.Count(e => e.Text == "Same event words."));
        var index = new CatalogSourceBatchIndex(entries);
        foreach (var (eventId, page, expectedNext) in new[] { (1, 0, "Page zero next."), (1, 1, "Page one next."), (2, 0, "Event two next.") })
        {
            Assert.True(index.TryResolveAnchor("dialogue", "Same event words.",
                $"rpgm:Map001.json:event/{eventId}/page/{page}/list/0:dialogue", out var anchor));
            Assert.Equal($"$.events[{eventId}].pages[{page}].list[0].parameters[0]", anchor.Batch.Entries[anchor.Ordinal].Node);
            var end = CatalogSourceBatchIndex.GetPredictionScopeEnd(anchor.Batch, anchor.Ordinal);
            var window = index.CreateUniqueWindow(anchor.Batch, anchor.Ordinal, 33, end);
            Assert.Equal(new[] { "Same event words.", expectedNext }, window.Entries.Select(e => e.Entry.Text));
            Assert.Empty(index.CreateUniqueWindow(anchor.Batch, window.EndOrdinalExclusive, 33, end).Entries);
        }
    }

    [Fact]
    public void TrustedRenPyLineWinsOverAnOlderCoincidentallyEqualRenderedText()
    {
        var index = new CatalogSourceBatchIndex(new[] {
            Entry("dialogue", "Hello Anna", "game/story.rpy", "line:10"),
            Entry("dialogue", "Hello [player]", "game/story.rpy", "line:100"),
            Entry("dialogue", "Next line", "game/story.rpy", "line:101") });
        Assert.True(index.TryResolveAnchor("dialogue", "Hello Anna", "story.rpy:100", out var anchor));
        Assert.Equal("line:100", anchor.Batch.Entries[anchor.Ordinal].Node);
        Assert.False(index.TryResolveAnchor("dialogue", "Hello Anna", "story.rpy:99", out _));
    }

    [Fact]
    public void CompiledTextWithoutSourceLinesKeepsOnlyItsUnambiguousFallback()
    {
        var index = new CatalogSourceBatchIndex(new[] {
            Entry("dialogue", "Unique compiled sentence", "game/archive.rpa!story.rpyc", "pickle@0x10"),
            Entry("dialogue", "Repeated compiled sentence", "game/archive.rpa!story.rpyc", "pickle@0x20"),
            Entry("dialogue", "Repeated compiled sentence", "game/archive.rpa!story.rpyc", "pickle@0x30") });
        Assert.True(index.TryResolveAnchor("dialogue", "Unique compiled sentence", "story.rpy:500", out var anchor));
        Assert.Equal("pickle@0x10", anchor.Batch.Entries[anchor.Ordinal].Node);
        Assert.False(index.TryResolveAnchor("dialogue", "Repeated compiled sentence", "story.rpy:501", out _));
    }

    [Theory]
    [InlineData("rpgm:Map001.json:event/2/page/0/list/0:dialogue")]
    [InlineData("rpgm:Map001.json:event/1/page/1/list/0:dialogue")]
    [InlineData("rpgm:Map001.json:event/1/page/0/list/50:dialogue")]
    public void RpgMakerMissingCursorDoesNotFallBackToAnotherEventOrAnEarlierOccurrence(string hint)
    {
        var index = new CatalogSourceBatchIndex(new[] {
            Entry("dialogue", "Only sentence", "data/Map001.json", "$.events[1].pages[0].list[1].parameters[0]"),
            Entry("dialogue", "Other event", "data/Map001.json", "$.events[9].pages[0].list[1].parameters[0]") });
        Assert.False(index.TryResolveAnchor("dialogue", "Only sentence", hint, out _));
    }

    [Theory]
    [InlineData("data/CommonEvents.json", "$[1].list[0].parameters[0]", "$[1].list[1].parameters[0]", "$[2].list[0].parameters[0]", "rpgm:CommonEvents.json:common/1/list/0:dialogue")]
    [InlineData("data/Troops.json", "$[1].pages[0].list[0].parameters[0]", "$[1].pages[0].list[1].parameters[0]", "$[1].pages[1].list[0].parameters[0]", "rpgm:Troops.json:troop/1/page/0/list/0:dialogue")]
    public void PredictionScopeEndPersistsAcrossMultipleWindows(string source, string first, string second, string foreign, string hint)
    {
        var index = new CatalogSourceBatchIndex(new[] {
            Entry("dialogue", "Start", source, first), Entry("dialogue", "Next", source, second), Entry("dialogue", "Foreign", source, foreign) });
        Assert.True(index.TryResolveAnchor("dialogue", "Start", hint, out var anchor));
        var end = CatalogSourceBatchIndex.GetPredictionScopeEnd(anchor.Batch, anchor.Ordinal);
        var one = index.CreateUniqueWindow(anchor.Batch, anchor.Ordinal, 1, end);
        var two = index.CreateUniqueWindow(anchor.Batch, one.EndOrdinalExclusive, 1, end);
        var three = index.CreateUniqueWindow(anchor.Batch, two.EndOrdinalExclusive, 1, end);
        Assert.Equal("Start", Assert.Single(one.Entries).Entry.Text);
        Assert.Equal("Next", Assert.Single(two.Entries).Entry.Text);
        Assert.Empty(three.Entries);
        Assert.Equal(end, three.EndOrdinalExclusive);
    }

    [Fact]
    public void UniqueWindowReusesSameKindTextButKeepsDifferentTranslationIdentities()
    {
        var index = new CatalogSourceBatchIndex(new[] {
            Entry("dialogue", "Same", "game/story.rpy", "line:1"),
            Entry("dialogue", "Same", "game/story.rpy", "line:2"),
            Entry("menu", "Same", "game/story.rpy", "line:3"),
            Entry("name", "Same", "game/story.rpy", "line:4") });
        Assert.True(index.TryResolveAnchor("dialogue", "Same", "story.rpy:1", out var anchor));
        var window = index.CreateUniqueWindow(anchor.Batch, 0, 33);
        Assert.Equal(new[] { "dialogue", "menu", "name" }, window.Entries.Select(e => e.Entry.Kind));
        Assert.Equal(4, CatalogSourceBatchIndex.GetPredictionScopeEnd(anchor.Batch, 0));
    }

    [Fact]
    public async Task RealCatalogPretranslationStillRequestsRepeatedOccurrencesOnlyOnce()
    {
        using var directory = new FixtureDirectory();
        directory.Write("game/one.rpy", "label shared:\n    \"Repeat this sentence.\"\n    \"Repeat this sentence.\"");
        directory.Write("game/two.rpy", "label shared:\n    \"Repeat this sentence.\"");
        var entries = new GameTextCatalogScanner().ScanDirectory(directory.Path, GameEngineKind.RenPy);
        Assert.Equal(3, entries.Count(e => e.Text == "Repeat this sentence."));
        var provider = new CountingProvider();
        var settings = new AppSettings { PrimaryTranslationEngine = "test",  SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 };
        var cache = new TranslationCache(System.IO.Path.Combine(directory.Path, "translations.json"));
        await using var coordinator = new TranslationCoordinator(cache, provider, settings, minimumRequestInterval: TimeSpan.Zero);
        var pretranslate = typeof(TranslationRuntime).GetMethod("PretranslateCatalogAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        await ((Task)pretranslate.Invoke(null, new object?[] { entries, coordinator, cache, settings, null, new Func<int>(() => 10), CancellationToken.None })!)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, provider.ItemCount);
        Assert.True(cache.TryGetEntry("en", "zh-CN", "dialogue", "Repeat this sentence.", out _));
        var progress = coordinator.ProgressSnapshot;
        Assert.True(progress.IsCatalogInitialized);
        Assert.Equal(1, progress.TotalKnownLines);
        Assert.Equal(1, progress.TranslatedLines);
        Assert.Equal(1, progress.RefinedLines);
        Assert.Equal(1, progress.SessionNewlyTranslatedLines);
    }

    private static CatalogEntry Entry(string kind, string text, string source, string node) => new(kind, text, "", source, node);

    private sealed class CountingProvider : ITranslationProvider
    {
        private int _items;
        public int ItemCount => Volatile.Read(ref _items);
        public string DisplayName => "offline occurrence probe";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
            Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        {
            Interlocked.Add(ref _items, items.Count);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(items.ToDictionary(item => item.Id, _ => "只翻译一次"));
        }
    }

    private sealed class FixtureDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "catalog-occurrence-tests-" + Guid.NewGuid().ToString("N"));
        public FixtureDirectory() => Directory.CreateDirectory(Path);
        public void Write(string relative, string text)
        {
            var path = System.IO.Path.Combine(Path, relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } }
    }
}

