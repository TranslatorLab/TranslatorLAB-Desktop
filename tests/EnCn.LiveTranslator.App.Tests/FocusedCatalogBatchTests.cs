using System.Text;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class FocusedCatalogBatchTests
{
    [Fact]
    public void RuntimeLocationHintWinsAndMapsRpyToArchivedRpyc()
    {
        var index = new CatalogSourceBatchIndex(
        [
            Entry("ui", "Only in first", "game/archive.rpa!other.rpyc", "pickle@0x1"),
            Entry("ui", "Shared", "game/archive.rpa!other.rpyc", "pickle@0x2"),
            Entry("ui", "Shared", "game/archive.rpa!phone_sms.rpyc", "pickle@0x3"),
            Entry("ui", "Send", "game/archive.rpa!phone_sms.rpyc", "pickle@0x4"),
        ]);

        Assert.True(index.TryResolveAnchor(
            "ui",
            "Send",
            "game/phone_sms.rpy:412",
            out var anchor));
        Assert.Equal("game/archive.rpa!phone_sms.rpyc", anchor.Batch.Source);
        Assert.Equal(1, anchor.Ordinal);
        Assert.True(anchor.SourceResolvedFromLocation);
    }

    [Fact]
    public void SourceOrdinalsUseNumericLineOrderInsteadOfLexicalNodeOrder()
    {
        var source = "game/story.rpy";
        var index = new CatalogSourceBatchIndex(
        [
            Entry("dialogue", "Eleven", source, "line:11"),
            Entry("dialogue", "Two", source, "line:2"),
            Entry("dialogue", "One", source, "line:1"),
            Entry("dialogue", "Ten", source, "line:10"),
        ]);

        Assert.True(index.TryResolveAnchor(
            "dialogue",
            "Eleven",
            "game/story.rpy:11#say",
            out var anchor));

        Assert.Equal(3, anchor.Ordinal);
        Assert.Equal(
            ["One", "Two", "Ten", "Eleven"],
            anchor.Batch.Entries.Select(entry => entry.Text));
    }

    [Fact]
    public void DuplicateExactTextRequiresMatchingRuntimeAndCatalogLine()
    {
        var source = "game/story.rpy";
        var index = new CatalogSourceBatchIndex(
        [
            Entry("dialogue", "Again", source, "line:3"),
            Entry("dialogue", "Middle", source, "line:7"),
            Entry("dialogue", "Again", source, "line:11"),
        ]);

        Assert.True(index.TryResolveAnchor(
            "dialogue",
            "Again",
            "game/story.rpy:11#say",
            out var second));
        Assert.Equal(2, second.Ordinal);

        Assert.False(index.TryResolveAnchor(
            "dialogue",
            "Again",
            "renpy-visible-text",
            out _));
        Assert.False(index.TryResolveAnchor(
            "dialogue",
            "Again",
            "game/story.rpy:9#say",
            out _));
    }

    [Fact]
    public void ExactTextFallbackRequiresOneUniqueCatalogSource()
    {
        var index = new CatalogSourceBatchIndex(
        [
            Entry("ui", "Unique label", "game/archive.rpa!one.rpyc", "pickle@0x1"),
            Entry("ui", "Back", "game/archive.rpa!one.rpyc", "pickle@0x2"),
            Entry("ui", "Back", "game/archive.rpa!two.rpyc", "pickle@0x3"),
        ]);

        Assert.True(index.TryResolveAnchor("ui", "Unique label", null, out var unique));
        Assert.Equal("game/archive.rpa!one.rpyc", unique.Batch.Source);
        Assert.False(index.TryResolveAnchor("ui", "Back", null, out _));
        Assert.False(index.TryResolveAnchor("ui", "Not catalogued", null, out _));
    }

    [Fact]
    public void AmbiguousSameKindTextDoesNotFallBackToAnotherKindsMatchingLine()
    {
        var source = "game/story.rpy";
        var index = new CatalogSourceBatchIndex(
        [
            Entry("ui", "Shared", source, "line:3"),
            Entry("ui", "Shared", source, "line:7"),
            Entry("dialogue", "Shared", source, "line:11"),
        ]);

        Assert.False(index.TryResolveAnchor(
            "ui",
            "Shared",
            "game/story.rpy:11",
            out _));
    }

    [Fact]
    public void RpgMakerMapLocationUsesExactCommandAndNumericJsonOrder()
    {
        var source = "www/data/Map001.json";
        var index = new CatalogSourceBatchIndex(
        [
            Entry(
                "dialogue",
                "After",
                source,
                "$.events[1].pages[0].list[11].parameters[0]"),
            Entry(
                "dialogue",
                "Again",
                source,
                "$.events[1].pages[0].list[10].parameters[0]"),
            Entry(
                "dialogue",
                "Before",
                source,
                "$.events[1].pages[0].list[1].parameters[0]"),
            Entry(
                "dialogue",
                "Again",
                source,
                "$.events[1].pages[0].list[2].parameters[0]"),
        ]);

        Assert.True(index.TryResolveAnchor(
            "dialogue",
            "Again",
            "rpgm:Map001.json:event/1/page/0/list/10:dialogue",
            out var anchor));

        Assert.Equal(source, anchor.Batch.Source);
        Assert.Equal(2, anchor.Ordinal);
        Assert.True(anchor.SourceResolvedFromLocation);
        Assert.Equal(
            ["Before", "Again", "Again", "After"],
            anchor.Batch.Entries.Select(entry => entry.Text));
        var window = index.CreateUniqueWindow(anchor.Batch, anchor.Ordinal, 11);
        Assert.Equal(
            ["Again", "After"],
            window.Entries.Select(value => value.Entry.Text));
    }

    [Fact]
    public void RpgMakerChoiceLocationSelectsTheExactChoiceIndex()
    {
        var source = "www/data/Map001.json";
        var index = new CatalogSourceBatchIndex(
        [
            Entry(
                "menu",
                "Repeat",
                source,
                "$.events[1].pages[0].list[5].parameters[0][0]"),
            Entry(
                "menu",
                "Repeat",
                source,
                "$.events[1].pages[0].list[5].parameters[0][1]"),
        ]);

        Assert.True(index.TryResolveAnchor(
            "menu",
            "Repeat",
            "rpgm:Map001.json:event/1/page/0/list/5:choice/1",
            out var anchor));

        Assert.Equal(1, anchor.Ordinal);
        Assert.True(anchor.SourceResolvedFromLocation);
    }

    [Fact]
    public void RpgMakerLocationUsesCommandCursorWhenScannerDeduplicatedCurrentText()
    {
        var source = "www/data/Map001.json";
        var index = new CatalogSourceBatchIndex(
        [
            Entry(
                "dialogue",
                "Repeat",
                source,
                "$.events[1].pages[0].list[2].parameters[0]"),
            Entry(
                "dialogue",
                "Next unseen line",
                source,
                "$.events[1].pages[0].list[11].parameters[0]"),
        ]);

        Assert.True(index.TryResolveAnchor(
            "dialogue",
            "Repeat",
            "rpgm:Map001.json:event/1/page/0/list/10:dialogue",
            out var anchor));

        Assert.Equal(1, anchor.Ordinal);
        Assert.Equal("Next unseen line", anchor.Batch.Entries[anchor.Ordinal].Text);
        Assert.True(anchor.SourceResolvedFromLocation);
    }

    [Theory]
    [InlineData(
        "www/data/CommonEvents.json",
        "$[7].list[2].parameters[0]",
        "$[7].list[10].parameters[0]",
        "$[7].list[11].parameters[0]",
        "rpgm:CommonEvents.json:common/7/list/10:dialogue")]
    [InlineData(
        "www/data/Troops.json",
        "$[3].pages[1].list[2].parameters[0]",
        "$[3].pages[1].list[10].parameters[0]",
        "$[3].pages[1].list[11].parameters[0]",
        "rpgm:Troops.json:troop/3/page/1/list/10:dialogue")]
    public void RpgMakerSharedEventFilesMapRuntimePathToJsonNode(
        string source,
        string beforeNode,
        string currentNode,
        string afterNode,
        string runtimeLocation)
    {
        var index = new CatalogSourceBatchIndex(
        [
            Entry("dialogue", "After", source, afterNode),
            Entry("dialogue", "Current", source, currentNode),
            Entry("dialogue", "Before", source, beforeNode),
        ]);

        Assert.True(index.TryResolveAnchor(
            "dialogue",
            "Current",
            runtimeLocation,
            out var anchor));

        Assert.Equal(source, anchor.Batch.Source);
        Assert.Equal(1, anchor.Ordinal);
        Assert.True(anchor.SourceResolvedFromLocation);
        Assert.Equal(
            ["Before", "Current", "After"],
            anchor.Batch.Entries.Select(entry => entry.Text));
    }

    [Fact]
    public void UniqueWindowContainsAtMostElevenUniqueTextsAndAdvancesPastDuplicates()
    {
        var source = "game/story.rpy";
        var entries = new List<CatalogEntry>
        {
            Entry("dialogue", "Duplicate", source, "line:1"),
            Entry("dialogue", "Duplicate", source, "line:2"),
        };
        entries.AddRange(Enumerable.Range(3, 11).Select(line =>
            Entry("dialogue", "Line " + line, source, "line:" + line)));
        var index = new CatalogSourceBatchIndex(entries);
        Assert.True(index.TryResolveAnchor(
            "dialogue", "Duplicate", "game/story.rpy:1", out var anchor));

        var first = index.CreateUniqueWindow(
            anchor.Batch,
            anchor.Ordinal,
            maximumUniqueTexts: 11);
        var second = index.CreateUniqueWindow(
            anchor.Batch,
            first.EndOrdinalExclusive,
            maximumUniqueTexts: 11);

        Assert.Equal(11, first.Entries.Count);
        Assert.Equal(11, first.Entries.Select(value => value.Entry.Text).Distinct().Count());
        Assert.Equal(12, first.EndOrdinalExclusive);
        Assert.Equal("Line 12", first.Entries[^1].Entry.Text);
        Assert.Single(second.Entries);
        Assert.Equal("Line 13", second.Entries[0].Entry.Text);
    }

    [Theory]
    [InlineData(0, 9, false)]
    [InlineData(0, 10, true)]
    [InlineData(10, 19, false)]
    [InlineData(10, 20, true)]
    [InlineData(10, 0, false)]
    public void ForegroundResetThresholdIsInclusiveAtTen(
        int frontier,
        int screen,
        bool expected)
    {
        Assert.Equal(
            expected,
            TranslationRuntime.ShouldResetForegroundPlan(screen, frontier));
    }

    [Fact]
    public void ImmediateCandidatesPrecedeFocusedAndOnlyActiveGenerationIsSelected()
    {
        var now = DateTimeOffset.UtcNow;
        var candidates = Enumerable.Range(0, 20)
            .Select(index => Candidate(
                "focused-" + index,
                TranslationRuntime.RuntimeMissWorkPriority.Focused,
                index,
                generation: 2,
                ordinal: index))
            .Append(Candidate(
                "immediate-later",
                TranslationRuntime.RuntimeMissWorkPriority.Immediate,
                1000,
                generation: 2,
                ordinal: 5))
            .Append(Candidate(
                "obsolete-immediate",
                TranslationRuntime.RuntimeMissWorkPriority.Immediate,
                0,
                generation: 1,
                ordinal: 0))
            .ToArray();

        var selected = TranslationRuntime.SelectDueRuntimeMissCandidates(
            candidates,
            now,
            requestsInFlight: 0,
            focusedRequestsInFlight: 0,
            focusGeneration: 2);

        Assert.Equal("immediate-later", selected[0].SourceText);
        Assert.DoesNotContain(selected, value => value.Generation == 1);
        Assert.Equal(
            TranslationRuntime.MaximumFocusedCatalogRequestsInFlight,
            selected.Count(value =>
                value.Priority == TranslationRuntime.RuntimeMissWorkPriority.Focused));
        Assert.Equal(
            Enumerable.Range(0, TranslationRuntime.MaximumFocusedCatalogRequestsInFlight),
            selected
                .Where(value => value.Priority == TranslationRuntime.RuntimeMissWorkPriority.Focused)
                .Select(value => value.Ordinal));
    }

    [Fact]
    public void RuntimeProgressParserAcceptsOnlyStrictVersionedRows()
    {
        var valid = ProgressRow(
            "ui",
            "Open messages",
            "current-screen",
            "game/phone_sms.rpy:412");

        Assert.True(TranslationRuntime.TryParseRuntimeProgressLine(valid, out var parsed));
        Assert.Equal("ui", parsed.Kind);
        Assert.Equal("Open messages", parsed.Text);
        Assert.Equal("current-screen", parsed.Context);
        Assert.Equal("game/phone_sms.rpy:412", parsed.Location);

        Assert.False(TranslationRuntime.TryParseRuntimeProgressLine(
            valid.Replace("v1\t", "v2\t", StringComparison.Ordinal), out _));
        Assert.False(TranslationRuntime.TryParseRuntimeProgressLine(
            valid.Replace("v1\tui\t", "v1\tunknown\t", StringComparison.Ordinal), out _));
        Assert.True(TranslationRuntime.TryParseRuntimeProgressLine(
            valid.Replace("v1\tui\t", "v1\tscript\t", StringComparison.Ordinal), out var generic));
        Assert.Equal("script", generic.Kind);
        Assert.False(TranslationRuntime.TryParseRuntimeProgressLine(
            "v1\tui\tnot-base64\t\tZ2FtZS9hLnJweTox", out _));
        Assert.False(TranslationRuntime.TryParseRuntimeProgressLine(
            ProgressRow("ui", "Text", "", "game/bad.rpy\0:1"), out _));
        Assert.False(TranslationRuntime.TryParseRuntimeProgressLine(valid + "\textra", out _));
    }

    [Fact]
    public void RuntimeProgressTailKeepsBoundedHistoricalRowsThenConsumesAppends()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "runtime-progress.tsv");
        File.WriteAllText(
            path,
            ProgressRow("dialogue", "Old one", "", "game/story.rpy:1") + "\n" +
            "invalid\n" +
            ProgressRow("dialogue", "Latest historical", "", "game/story.rpy:2") + "\n",
            new UTF8Encoding(false));
        var state = new TranslationRuntime.RuntimeProgressTailState();

        var initial = TranslationRuntime.ReadRuntimeProgressUpdates(path, state);
        Assert.Equal(["Old one", "Latest historical"], initial.Select(value => value.Text));

        File.AppendAllText(
            path,
            ProgressRow("dialogue", "New append", "", "game/story.rpy:3") + "\n",
            new UTF8Encoding(false));
        var appended = TranslationRuntime.ReadRuntimeProgressUpdates(path, state);
        Assert.Equal("New append", Assert.Single(appended).Text);
        Assert.Empty(TranslationRuntime.ReadRuntimeProgressUpdates(path, state));

        File.AppendAllText(
            path,
            ProgressRow("dialogue", "Partial", "", "game/story.rpy:4"),
            new UTF8Encoding(false));
        Assert.Empty(TranslationRuntime.ReadRuntimeProgressUpdates(path, state));
        File.AppendAllText(path, "\n", new UTF8Encoding(false));
        Assert.Equal(
            "Partial",
            Assert.Single(TranslationRuntime.ReadRuntimeProgressUpdates(path, state)).Text);
    }

    [Fact]
    public void RuntimeSourceReaderRejectsInvalidRowsAndDeduplicatesHints()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "runtime-sources.tsv");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes("game/phone_sms.rpy:412"));
        var control = Convert.ToBase64String(Encoding.UTF8.GetBytes("game/bad.rpy\0:1"));
        using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true,
        };
        writer.WriteLine(encoded);
        writer.WriteLine("not-base64");
        writer.WriteLine(encoded);
        writer.WriteLine(control);

        var hints = TranslationRuntime.ReadRuntimeSourceHints(path);

        Assert.Equal(["game/phone_sms.rpy:412"], hints);
    }

    private static string ProgressRow(
        string kind,
        string text,
        string context,
        string location) =>
        string.Join(
            '\t',
            "v1",
            kind,
            Encode(text),
            Encode(context),
            Encode(location));

    private static string Encode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static CatalogEntry Entry(string kind, string text, string source, string node) =>
        new(kind, text, string.Empty, source, node);

    private static TranslationRuntime.RuntimeMissCandidate Candidate(
        string text,
        TranslationRuntime.RuntimeMissWorkPriority priority,
        long sequence,
        long generation,
        int ordinal) => new(
        generation + "\u001e" + text,
        text,
        "ui",
        text,
        string.Empty,
        "source",
        "node",
        DateTimeOffset.MinValue,
        priority,
        generation,
        ordinal,
        sequence);

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "en-cn-focused-catalog-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
            }
        }
    }
}
