using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RpgMakerCatalogFilteringTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SystemAttributesAndNestedTermsKeepTheBridgesUiKind(bool nestedWww, bool mz)
    {
        using var fixture = new FixtureDirectory();
        var prefix = nestedWww ? "www/data/" : "data/";
        fixture.Write(prefix + "System.json", """
            {
              "terms":{
                "params":["Max Health","Magic Defense","M.Attack","M.Defense","store.player","S.Png"],
                "basic":["Health Points"],
                "commands":["Use Magic"],
                "messages":{"actorDamage":"%1 lost %2 points.","saveMessage":"Choose a save slot."}
              },
              "armorTypes":["","Light Armor"],
              "elements":["","Fire"],
              "equipTypes":["","Accessory"],
              "skillTypes":["","Healing Arts"],
              "weaponTypes":["","Short Sword"],
              "variables":["Internal counter"],
              "switches":["Private switch"]
            }
            """);
        fixture.Write(prefix + "Actors.json", """[null,{"name":"Morgan","profile":"A quiet traveler."}]""");
        fixture.Write(prefix + "Map001.json", Map("We leave at sunrise."));

        var entries = new GameTextCatalogScanner().ScanDirectory(fixture.Path, Engine(mz));
        var system = entries.Where(e => e.Source == prefix + "System.json").ToArray();
        Assert.Equal(13, system.Length);
        Assert.Contains(system, e => e.Text=="M.Attack");
        Assert.Contains(system, e => e.Text=="M.Defense");
        Assert.DoesNotContain(system, e => e.Text is "store.player" or "S.Png");
        Assert.All(system, entry =>
        {
            Assert.Equal("ui", entry.Kind);
            Assert.Equal("ui", CatalogSchedule.Role(entry));
        });
        Assert.Contains(system, e => e.Node == "$.terms.params[1]" && e.Text == "Magic Defense");
        Assert.Contains(system, e => e.Node == "$.terms.messages.actorDamage" && e.Text == "%1 lost %2 points.");
        Assert.DoesNotContain(entries, e => e.Text is "Private switch" or "Internal counter");
        Assert.Contains(entries, e => e.Kind == "name" && e.Text == "Morgan");
        Assert.Contains(entries, e => e.Kind == "description" && e.Text == "A quiet traveler.");
        Assert.Contains(entries, e => e.Kind == "dialogue" && e.Text == "We leave at sunrise.");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TilesetTablesAreExcludedButExternalTextAndPluginDataRemain(bool nestedWww, bool mz)
    {
        using var fixture = new FixtureDirectory();
        var prefix = nestedWww ? "www/" : "";
        fixture.Write(prefix + "data/System.json", "{}");
        fixture.Write(prefix + "img/tilesets/Dungeon_B.txt", "Transparent tile label.\nStone staircase label.");
        fixture.Write(prefix + "IMG/TILESETS/nested/Inside_A2.TXT", "Editor tile table description.");
        fixture.Write(prefix + "story/chapter.txt", "An external story continues here.");
        fixture.Write(prefix + "Credits/Credits.txt", "Created by the example team.");
        fixture.Write(prefix + "data/plugin/QuestData.json", JsonSerializer.Serialize(new { description = "Find the missing lantern." }));
        fixture.Write(prefix + "story/img/tilesets/chapter.txt", "A story folder may reuse these names.");
        fixture.Write(prefix + "img/tilesets-extra/story.txt", "A similarly named folder remains readable.");
        fixture.Write(prefix + "img/tilesets/story.csv", "text\nA plugin can keep structured subtitles here.");
        if (nestedWww)
        {
            fixture.Write("img/tilesets/external.txt", "This folder is outside the actual web root.");
        }

        var entries = new GameTextCatalogScanner().ScanDirectory(fixture.Path, Engine(mz));

        Assert.DoesNotContain(entries, entry => entry.Text.Contains("tile label", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry => entry.Text == "Stone staircase label.");
        Assert.DoesNotContain(entries, entry => entry.Text == "Editor tile table description.");
        foreach (var text in new[]
        {
            "An external story continues here.", "Created by the example team.", "Find the missing lantern.",
            "A story folder may reuse these names.", "A similarly named folder remains readable.",
            "A plugin can keep structured subtitles here.",
        })
        {
            Assert.Contains(entries, entry => entry.Text == text);
        }
        if (nestedWww)
        {
            Assert.Contains(entries, entry => entry.Text == "This folder is outside the actual web root.");
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void NumericMapCopiesAreExcludedWithoutTreatingPluginJsonAsMaps(bool nestedWww, bool mz)
    {
        using var fixture = new FixtureDirectory();
        var prefix = nestedWww ? "www/" : "";
        foreach (var name in new[] { "Map121 not working.json", "Map121corrupted.json", "Map121_copy.json", "map121 (1).JSON" })
        {
            fixture.Write(prefix + "data/" + name, Map("An editor backup must not be offered for translation."));
        }
        fixture.Write(prefix + "data/Map121.json", Map("The real map is still translated."));
        fixture.Write(prefix + "data/Map1000.json", Map("Maps beyond three digits remain supported."));
        foreach (var name in new[] { "MapInfos.json", "MapNames.json", "MapQuests.json", "plugin/Map121_routes.json" })
        {
            fixture.Write(prefix + "data/" + name, JsonSerializer.Serialize(new { description = "Plugin data remains available: " + name }));
        }
        fixture.Write(prefix + "data/CommonEvents.json", Map("A common event still appears."));
        fixture.Write(prefix + "data/Troops.json", Map("A battle event still appears."));

        var entries = new GameTextCatalogScanner().ScanDirectory(fixture.Path, Engine(mz));

        Assert.DoesNotContain(entries, entry => entry.Text == "An editor backup must not be offered for translation.");
        Assert.Contains(entries, entry => entry.Text == "The real map is still translated.");
        Assert.Contains(entries, entry => entry.Text == "Maps beyond three digits remain supported.");
        Assert.Equal(4, entries.Count(entry => entry.Text.StartsWith("Plugin data remains available:", StringComparison.Ordinal)));
        Assert.Contains(entries, entry => entry.Text == "A common event still appears.");
        Assert.Contains(entries, entry => entry.Text == "A battle event still appears.");
    }

    [Theory]
    [InlineData("RenPy")]
    [InlineData("UnityMono")]
    public void RpgMakerFiltersDoNotChangeOtherEngines(string engineName)
    {
        using var fixture = new FixtureDirectory();
        fixture.Write("img/tilesets/story.txt", "Another engine stores actual story text here.");
        fixture.Write("data/Map121 notes.json", JsonSerializer.Serialize(new { description = "Another engine has unrelated map data." }));

        var entries = new GameTextCatalogScanner().ScanDirectory(fixture.Path, Enum.Parse<GameEngineKind>(engineName));

        Assert.Contains(entries, entry => entry.Text == "Another engine stores actual story text here.");
        Assert.Contains(entries, entry => entry.Text == "Another engine has unrelated map data.");
    }

    [Fact]
    public void FilteringPreservesRepeatedRuntimeOccurrencesAndTheirSourceNodes()
    {
        using var fixture = new FixtureDirectory();
        fixture.Write("data/Map001.json", Map("A repeated sentence.", "A repeated sentence."));
        fixture.Write("data/Map002.json", Map("A repeated sentence."));
        fixture.Write("data/Map001 backup.json", Map("A repeated sentence."));

        var entries = new GameTextCatalogScanner().ScanDirectory(fixture.Path, GameEngineKind.RpgMakerMv);
        var occurrences = entries.Where(entry => entry.Text == "A repeated sentence.").ToArray();

        Assert.Equal(3, occurrences.Length);
        Assert.Equal(3, occurrences.Select(entry => (entry.Source, entry.Node)).Distinct().Count());
        Assert.Equal(2, occurrences.Count(entry => entry.Source == "data/Map001.json"));
        Assert.All(occurrences, entry => Assert.Equal("dialogue", entry.Kind));
        Assert.DoesNotContain(occurrences, entry => entry.Source.Contains("backup", StringComparison.Ordinal));
    }

    private static GameEngineKind Engine(bool mz) => mz ? GameEngineKind.RpgMakerMz : GameEngineKind.RpgMakerMv;

    private static string Map(params string[] lines) => JsonSerializer.Serialize(new
    {
        events = new[] { new { pages = new[] { new { list = lines.Select(text => new { code = 401, parameters = new[] { text } }).ToArray() } } } },
    });

    private sealed class FixtureDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rpgmaker-filter-tests-" + Guid.NewGuid().ToString("N"));

        public FixtureDirectory() => Directory.CreateDirectory(Path);

        public void Write(string relativePath, string text)
        {
            var path = System.IO.Path.Combine(Path, relativePath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}
