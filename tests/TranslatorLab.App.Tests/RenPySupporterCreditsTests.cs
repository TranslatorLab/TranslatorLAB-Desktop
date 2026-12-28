using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPySupporterCreditsTests
{
    private const string Heading = "Special thanks to our most dedicated supporters:";
    private const string Mixed = "{color=#92ab3F}\u0421apella{/color}";
    private const string Source = "game/chapters.rpa!screens.rpy";

    private static CatalogEntry Row(int line, string text) =>
        new("ui", text, "screen:about", Source, $"line:{line}");

    private static CatalogEntry[] ListRows() =>
    [
        Row(8, Heading), Row(10, "{color=#92ab3F}River91{/color}"), Row(11, Mixed),
        Row(12, "{color=#92ab3F}Silver Finch{/color}"), Row(13, "{color=#92ab3F}Skye23{/color}")
    ];

    [Fact]
    public void FreshScanLeavesHeadingAndEveryUnrelatedOccurrenceUnchanged()
    {
        var root = Directory.CreateTempSubdirectory("renpy-credits-");
        try
        {
            var path = Path.Combine(root.CreateSubdirectory("game").FullName, "screens.rpy");
            var source = $$"""
                screen about():
                    text "Read our notes."
                    text "{{Heading}}"

                    text "{color=#92ab3F}River91{/color}"
                    text "{{Mixed}}"
                    text "{color=#92ab3F}Silver Finch{/color}"
                    text "{color=#92ab3F}Skye23{/color}"
                screen details():
                    text "{{Mixed}}"
                    textbutton "{{Mixed}}" action Return()
                label start:
                    "{{Mixed}}"
                """;
            File.WriteAllText(path, source);
            var rows = new GameTextCatalogScanner().ScanDirectory(root.FullName, GameEngineKind.RenPy);
            Assert.Equal(new[] { "Read our notes.", Heading },
                rows.Where(row => row.Context == "screen:about").Select(row => row.Text));
            Assert.Contains(rows, row => row.Context == "screen:details" && row.Kind == "ui" && row.Text == Mixed);
            Assert.Contains(rows, row => row.Context == "screen:details" && row.Kind == "menu" && row.Text == Mixed);
            Assert.Contains(rows, row => row.Kind == "dialogue" && row.Text == Mixed);
            Assert.Equal(source, File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task LegacyArchiveListUsesNumericLinesAndKeepsDistinctSourcesAndRuntimeHistory()
    {
        var root = Directory.CreateTempSubdirectory("renpy-credits-");
        try
        {
            var list = ListRows();
            var marker = list[2];
            CatalogEntry[] keep = [
                marker with { Source = "game/another.rpa!screens.rpy" },
                marker with { Context = "screen:custom" },
                marker with { Source = "LiveTranslatorData/runtime-misses.tsv", Context = "renpy-visible-text" }];
            var path = Path.Combine(root.FullName, "catalog.json");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1,
                entries = list.Concat(keep).OrderBy(x => x.Node, StringComparer.Ordinal) },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            File.WriteAllBytes(path, bytes);
            var rows = await new GameTextCatalogScanner().LoadCatalogAsync(path);
            Assert.Equal(keep.Length + 1, rows.Count);
            Assert.Contains(list[0], rows);
            Assert.All(keep, item => Assert.Contains(item, rows));
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void AmbiguousGroupsDoNotSuppressEvenAPrefixOfTheList()
    {
        var rows = ListRows();
        var last = rows[^1];
        Assert.Null(RenPySupporterCredits.Find(rows[1..]));
        Assert.Null(RenPySupporterCredits.Find(rows[..3]));
        Assert.Null(RenPySupporterCredits.Find(rows.Select(r => r with { Source = "game/tl/en/screens.rpy" })));
        Assert.Null(RenPySupporterCredits.Find(rows.Select(r => r with { Context = "screen:settings" })));
        Assert.Null(RenPySupporterCredits.Find(rows.Select(r => r with { Source = "game/screens.rpyc" })));
        Assert.Null(RenPySupporterCredits.Find([rows[0] with { Text = "Special thanks!" }, .. rows[1..]]));
        Assert.Null(RenPySupporterCredits.Find([rows[0] with { Source = "game/second.rpa!screens.rpy" }, .. rows[1..]]));
        Assert.Null(RenPySupporterCredits.Find([.. rows, Row(12, "{color=#92ab3F}Storm42{/color}")]));
        Assert.Null(RenPySupporterCredits.Find([.. rows, Row(14, "Next page") with { Kind = "menu" }]));
        CatalogEntry[] ambiguous = [
            last with { Node = "line:14" }, last with { Node = "pickle@0x101" },
            last with { Kind = "menu" }, last with { StoryChapter = 1 }, last with { ChoiceMenu = 1 },
            last with { Text = rows[1].Text }, last with { Text = "{color=#92ab3F}Sky{/color}" },
            last with { Text = "{color=#123abc}Skye23{/color}" },
            last with { Text = "{color=#92ab3F}Check the map.{/color}" },
            last with { Text = "{color=#92ab3F}[player]{/color}" },
            last with { Text = "{color=#92ab3F}{i}Skye23{/i}{/color}" },
            last with { Text = "{color=#92ab3F}Skye23{/color} says hello." }];
        foreach (var replacement in ambiguous)
            Assert.Null(RenPySupporterCredits.Find([.. rows[..^1], replacement]));
    }
}
