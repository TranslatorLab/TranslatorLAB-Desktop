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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MessageRolesAndEscapesFollowVisibleSlots(bool mz)
    {
        using var f = new FixtureDirectory();
        f.Write("data/Map001.json", """
            {"events":[null,{"name":"EV004","pages":[{"list":[
              {"code":101,"parameters":["FaceAsset",1,1,2,"Hazel"]},
              {"code":401,"parameters":["\\N<Amber>"]},
              {"code":401,"parameters":["\\N<\\V[2]>"]},
              {"code":401,"parameters":["\\NC<\\C[2]Sora\\C[0]>Hello!"]},
              {"code":401,"parameters":["Wait\\!"]},
              {"code":401,"parameters":["\\SE[Door2]\\CE[501]Click."]},
              {"code":401,"parameters":["\\SE[Door2]\\CE[501]\\|"]},
              {"code":401,"parameters":["<WordWrap>"]},
              {"code":401,"parameters":["\\I[3]Assets/UI/file.png"]},
              {"code":102,"parameters":[["\\C[1]Stay\\C[0]","Leave"]]},
              {"code":402,"parameters":[0,"A stale choice"]},
              {"code":324,"parameters":[1,"Traveler"]},
              {"code":325,"parameters":[1,"Scout"]}
            ]}]}]}
            """);
        f.Write("data/Skills.json","""[null,{"name":"\\I[8]Heal","description":"Heal","message1":" restores %1 HP!"}]""");
        f.Write("data/States.json","""[null,{"name":"Poison","message4":" recovered."}]""");
        f.Write("data/Actors.json","""[null,{"name":"Amber","nickname":"Rose","profile":"Medic"}]""");
        f.Write("data/Items.json","""[null,{"name":"Amber","description":"\\C[1]Herb\\C[0]"}]""");
        f.Write("data/Quests.json","""[null,{"name":"Rescue","desc":"Search","steps":[["Find",true],["<Empty>"]]}]""");
        f.Write("data/MapInfos.json","""[null,{"name":"Editor Name"}]""");
        var rows = new GameTextCatalogScanner().ScanDirectory(f.Path, Engine(mz));
        var byKind = rows.ToLookup(e=>e.Kind, e=>e.Text);
        Assert.Equal(new[]{"Amber","Hazel","Rose","Sora","Traveler"}, byKind["name"].Distinct().Order());
        Assert.Equal(new[]{"Find","Heal","Medic","Scout","Search",@"\C[1]Herb\C[0]"}.Order(), byKind["description"].Order());
        Assert.Equal(new[]{"Amber","Poison","Rescue",@"\I[8]Heal","restores %1 HP!","recovered."}.Order(),byKind["ui"].Order());
        Assert.Equal(new[]{@"\NC<\C[2]Sora\C[0]>Hello!",@"Wait\!",@"\SE[Door2]\CE[501]Click."}.Order(),byKind["dialogue"].Order());
        Assert.Equal(new[]{@"\C[1]Stay\C[0]","Leave"}.Order(),byKind["menu"].Order());
        Assert.Equal(5, Assert.Single(new StoryChapterIndex(rows,Engine(mz)).Chapters).Count);
    }

    [Fact]
    public void PluginFieldsAreTypedNestedAndIgnoreEditorSettings()
    {
        using var f = new FixtureDirectory();
        f.Write("data/Custom.json","""[{"code":"item","text":"Go north."}]""");
        f.Write("data/CommonEvents.json","""
            [null,{"list":[{"code":357,"parameters":["PluginId","cmd","Editor Label",
              {"buttonText":"Save","speaker":"Sage","file":"sword","InternalId":"Shop","Text Color":"blue"}]}]}]
            """);
        f.Write("js/plugins.js","""
            var $plugins = [
             {"name":"Test","status":true,"parameters":{"HelpText":"Learn","WindowTitle":"Forest","VoiceFile":"Actor1",
              "Icon":"Arrow","img":"sun","ShowText":"true","skill":{"name":"Skill3","volume":90},
              "SpotList":"[\"{\\\"SpotName\\\":\\\"Beach\\\",\\\"Description\\\":\\\"Visit the coast.\\\"}\"]"}},
             {"name":"ItemDescription","status":true,"parameters":{"mev":"M.Evade","cri":"A.Png","mrf":"store.player"}},
             {"name":"Disabled","status":false,"parameters":{"WindowTitle":"Unused"}}
            ];
            """);
        f.Write("js/plugins/Disabled.js","this.drawText('Hidden',0,0);");
        f.Write("js/plugins/Unused.js","this.drawText('Unlisted',0,0);");
        f.Write("readme.txt","External instructions.");
        f.Write("story/page.txt","This story is external.");
        var rows = new GameTextCatalogScanner().ScanDirectory(f.Path, GameEngineKind.RpgMakerMz);
        Assert.Equal(new[]{"Sage","Learn","Forest","Beach","Visit the coast.","Save","M.Evade","Go north.","This story is external."}.Order(),rows.Select(e=>e.Text).Order());
        Assert.Equal("name",rows.Single(e=>e.Text=="Sage").Kind);
        Assert.All(rows.Where(e=>e.Text!="Sage" && !e.Source.EndsWith(".txt")),e=>Assert.Equal("ui",e.Kind));
    }

    [Fact]
    public void LiteralCommandsRespectCommentsControlValuesAndNonBreakingSpaces()
    {
        using var f = new FixtureDirectory();
        f.Write("data/CommonEvents.json","""
          [null,{"list":[
            {"code":356,"parameters":["ShowInfo Floor\u00a0\\V[42]"]},
            {"code":356,"parameters":["LL_InfoPopupWIndowMV showWindow Day\u00a0one 180 0 60 0"]},
            {"code":356,"parameters":["D_TEXT Long caption 32"]},
            {"code":356,"parameters":["D_TEXT_SETTING FONT Size"]},
            {"code":355,"parameters":["TickerManager.show('\\\\I[5]Done!', false);"]},
            {"code":655,"parameters":["$gameMessage.add('Welcome!')"]}
          ]}]
          """);
        f.Write("js/plugins/Display.js","""
            // this.drawText("Comment");
            /* this.addCommand("Disabled", "quit");
               this.drawText("Still commented"); */ this.drawTextEx("\\I[2]Herb",0,0);
            this.drawText("Incomplete" + n,0,0);
            const example = "this.setText('Quoted')";
            $gameMessage.setSpeakerName("Alex");
            $gameMessage.setChoices(["Yes", "No"],0,1);
            $gameMessage.setChoices(["Skip Part", dynamic],1);
            this.addCommand('Rest', 'internal');
            $gameMessage.addText('Good night.');
            """);
        var rows = new GameTextCatalogScanner().ScanDirectory(f.Path, GameEngineKind.RpgMakerMv);
        Assert.Equal(new[]{"Floor\u00a0\\V[42]","Day\u00a0one","Long caption",@"\I[5]Done!",@"\I[2]Herb","Rest"}.Order(),
            rows.Where(e=>e.Kind=="ui").Select(e=>e.Text).Order());
        Assert.Equal(new[]{"Welcome!","Good night."}.Order(),rows.Where(e=>e.Kind=="dialogue").Select(e=>e.Text).Order());
        Assert.Equal("Alex",Assert.Single(rows.Where(e=>e.Kind=="name")).Text);
        Assert.Equal(2,rows.Count(CatalogChoice.IsChoice));
        Assert.Equal(11,rows.Count);
    }

    [Fact]
    public void PopupSubstitutionTokensSurviveTranslation()
    {
        const string original = @"_actor gained \I[_icon]_name x _num. _desc1";
        var template = RenPyTextProtector.Protect(original,rpgMakerSyntax:true);
        Assert.DoesNotContain("_name",template.Text);
        Assert.DoesNotContain("_actor",template.Text);
        Assert.Equal(original.Replace("gained","获得"),RenPyTextProtector.Restore(template.Text.Replace("gained","获得"),template));
        Assert.Contains("item_name",RenPyTextProtector.Protect("item_name",rpgMakerSyntax:true).Text);
        Assert.Contains("_actor",RenPyTextProtector.Protect("_actor",renPySyntax:true).Text);
    }

    [Fact]
    public async Task ShortExclamationsAndControlBytesSurviveSaveAndRestore()
    {
        using var f = new FixtureDirectory();
        f.Write("data/Map002.json", Map(@"<Cheers!>\SE[Applause1]",@"Oh!///\CE[12]",
            "Almost! \u0001\\C[1]Ready.", @"\NAME<Hero>", @"\N<\C[2]Guide\C[0]>",
            @"<WordWrap>",@"\C[1]img/file.png///", @"\N<\V[2]>", "<mood:red>", "Reject\u0002"));
        var scanner = new GameTextCatalogScanner();
        var rows = scanner.ScanDirectory(f.Path, GameEngineKind.RpgMakerMv);
        Assert.Equal(5, rows.Count);
        Assert.Equal(new[]{"Guide","Hero"},rows.Where(e=>e.Kind=="name").Select(e=>e.Text).Order());
        var path = Path.Combine(f.Path,"test.json");
        await scanner.SaveCatalogAsync(path, rows);
        var saved = await scanner.LoadCatalogAsync(path);
        Assert.Equal(rows.ToArray(), saved.ToArray());
        foreach (var row in rows)
        {
            var p = RenPyTextProtector.Protect(row.Text, rpgMakerSyntax:true);
            Assert.DoesNotContain('\u0001',p.Text);
            Assert.Equal(row.Text.Replace("Cheers!","干杯！"),RenPyTextProtector.Restore(p.Text.Replace("Cheers!","干杯！"),p));
        }
        Assert.Equal("<mood:red>",Assert.Single(RenPyTextProtector.Protect("<mood:red>", rpgMakerSyntax:true).Tokens.Values));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedSpeechKeepsItsOriginalEventRoleAndControls(bool mz)
    {
        using var fixture = new FixtureDirectory();
        const string styled = @"\C[2]--Wait!\C[0]";
        fixture.Write("data/CommonEvents.json", """
            [null,{"id":1,"list":[
              {"code":101,"parameters":["",0,0,2,"--Speaker"]},
              {"code":401,"parameters":["--Wait for me!"]},
              {"code":401,"parameters":["\\C[2]--Wait!\\C[0]"]},
              {"code":105,"parameters":[2,false]},
              {"code":405,"parameters":["-- And so it ended."]},
              {"code":102,"parameters":[["--Wait for me!","--待って！"],-1,0]},
              {"code":402,"parameters":[0,"--Old choice!"]},
              {"code":0,"parameters":[]}
            ]}]
            """);
        var entries = new GameTextCatalogScanner().ScanDirectory(fixture.Path,Engine(mz));
        Assert.Equal(5,entries.Count);
        Assert.Contains(entries,e=>e is { Text:"--Wait for me!", Kind:"dialogue", Context:"event:show-text" });
        Assert.Contains(entries,e=>e is { Text:"-- And so it ended.", Kind:"dialogue", Context:"event:scrolling-text" });
        Assert.Contains(entries,e=>e is { Text:"--Wait for me!", Kind:"menu", Context:"event:show-choices" });
        Assert.Contains(entries,e=>e is { Text:"--待って！", Kind:"menu", Context:"event:show-choices" });
        var message = Assert.Single(entries,e=>e.Text==styled && e.Kind=="dialogue");
        var p=RenPyTextProtector.Protect(message.Text,rpgMakerSyntax:true);
        Assert.Equal(@"\C[2]--等等！\C[0]",RenPyTextProtector.Restore(p.Text.Replace("Wait!","等等！"),p));
        var admission = new CatalogAdmission(rpgMakerSyntax:true);
        Assert.All(entries,e=>Assert.True(admission.Admit(e,TextIdentity.Canonicalize(e.Text))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedSpeechDoesNotAdmitSeparatorsFlagsPathsOrOtherFields(bool mz)
    {
        using var fixture = new FixtureDirectory();
        fixture.Write("data/Map001.json", Map("--- Items ---","-- Tools --","--","--debug","--enable-audio",
            "--debug=true","--Assets/secret.png","--Main.png","--https://local.invalid/","--store.player",
            @"\C[1]--\C[0]","---Do not add this!","--user_name","--Info: Debug mode"));
        fixture.Write("data/Items.json","""[null,{"name":"--Wait for me!","description":"--A section heading."}]""");
        fixture.Write("data/CommonEvents.json","""[null,{"list":[{"code":356,"parameters":["D_TEXT --Banner text!"]}]}]""");
        Assert.Empty(new GameTextCatalogScanner().ScanDirectory(fixture.Path,Engine(mz)));
        Assert.False(GameTextCatalogScanner.IsPlayerVisibleCandidate("--Wait for me!"));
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
