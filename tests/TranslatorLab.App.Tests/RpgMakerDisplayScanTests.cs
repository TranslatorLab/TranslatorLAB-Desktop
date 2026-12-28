using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RpgMakerDisplayScanTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rpgmaker-display-");
    public void Dispose() => _root.Delete(recursive: true);

    private void Write(string relative, string content)
    {
        var file = new FileInfo(Path.Combine(_root.FullName, relative));
        file.Directory!.Create();
        File.WriteAllText(file.FullName, content);
    }

    private IReadOnlyList<CatalogEntry> Scan() =>
        new GameTextCatalogScanner().ScanDirectory(_root.FullName, GameEngineKind.RpgMakerMv);

    private const string Map = """
        {"events":[null,{"pages":[{"list":[
          {"code":108,"parameters":["comment　INFO：Old\u00a0Mill：18 infoMove:-4,8"]},
          {"code":408,"parameters":["info,Gate,20 info:Battle\u00a0Music=ON:16"]},
          {"code":401,"parameters":["Where are we?"]},
          {"code":108,"parameters":["info:TooLate"]}]},
         {"list":[{"code":108,"parameters":["info:X:20"]}]},
         {"list":[{"code":108,"parameters":["info:Gate:20"]}]}]}]}
        """;

    [Fact]
    public void EventInformationUsesOnlyLeadingPageCommentsAndRetainsOccurrences()
    {
        Write("www/js/plugins.js", """var $plugins = [{"name":"EventInformation","status":true}];""");
        Write("www/data/Map005.json", Map);
        Write("www/data/Map005.old.json", Map);
        Write("www/data/custom/Map005.json", Map);
        Write("www/data/Troops.json", Map);
        Write("www/data/Map006.json", """
            {"list":[{"code":108,"parameters":["info:Elsewhere"]}],
             "events":[{"pages":[{"list":[
               {"code":108,"parameters":["infoMove:12,5 info:♥2 info:\\V[2] info:actor.hp info:img/a.png"]},
               {"code":408,"parameters":["info:$gameActors.actor(2) info:alert(1) info:actor_id info:x=4"]},
               {"code":408,"parameters":["info:var\u00a0k=3 info:foo==4 info:this.x info:__id"]},
               {"code":408,"parameters":[]},{"code":408,"parameters":[true]},null,
               {"code":108,"parameters":["info:Late"]}]}]}]}
            """);
        var rows = Scan();
        var labels = rows.Where(r => r.Context == "plugin:EventInformation").ToArray();
        Assert.Equal(5, labels.Length);
        Assert.All(labels, row =>
        {
            Assert.Equal("ui", row.Kind);
            Assert.Equal("www/data/Map005.json", row.Source);
            Assert.StartsWith("$.events[1].pages[", row.Node);
        });
        Assert.Contains(labels, row => row.Text == "Old Mill" && row.Node.EndsWith(".list[0].parameters[0]:info[0]"));
        Assert.Contains(labels, row => row.Text == "Battle Music=ON" && row.Node.EndsWith(".list[1].parameters[0]:info[1]"));
        Assert.Contains(labels, row => row.Text == "X");
        Assert.Equal(2, labels.Count(row => row.Text == "Gate"));
        Assert.Contains(rows, row => row.Text == "Where are we?" && row.Kind == "dialogue");
    }

    [Fact]
    public void SoloMenuOnlyDrawsEnabledBattleParametersAndFreeTextNames()
    {
        static string Slot(string name, string width = "105") => JsonSerializer.Serialize(new { name, width });
        var parameters = new
        {
            menuMat = Slot("M.Attack"), menuMdf = Slot("M.Defense"), menuHit = Slot("Accuracy"),
            menuAgi = Slot("Engine.Property"), menuDef = Slot("X.Script"), menuLuc = Slot("this.actor()"),
            menuAtk = Slot("Invisible", "0"), menuCri = Slot("Internal", "NaN"), menuMev = Slot("Face.png"),
            menuStateRate = Slot("Unused list"), menuNickname = Slot("Spare caption"),
            freeText1 = Slot(@"\C[5]\}Equipment"), freeText2 = Slot(@"\V[3]"), freeText3 = Slot("hud_id"),
            freeText10 = Slot("Found: \\V[1]\tLeft: \\V[2]\nLevel: \\V[3]"), freeText11 = Slot("Out of range")
        };
        Write("www/js/plugins.js", "var $plugins = " + JsonSerializer.Serialize(new[] {
            new { name = "TMSoloMenu", status = true, parameters },
            new { name = "OtherMenu", status = true, parameters }
        }) + ";");
        Write("www/data/System.json", "{}");
        var rows = Scan();
        Assert.Equal(5, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal("plugin:TMSoloMenu", r.Context);
            Assert.Equal("ui", r.Kind);
        });
        Assert.Contains(rows, r => r.Text == "M.Attack" && r.Node == "$[0].parameters.menuMat:json.name");
        Assert.Contains(rows, r => r.Text == "M.Defense");
        Assert.Contains(rows, r => r.Text == "Accuracy");
        Assert.Contains(rows, r => r.Text == @"\C[5]\}Equipment");
        Assert.Contains(rows, r => r.Text == "Found: \\V[1]\tLeft: \\V[2]\nLevel: \\V[3]");
    }

    private const string Skills = """
        [null,{"name":"Wave","description":"Double hit\r\n\nCost: \\V[1] MP\n3,3,10\na.mat * 2\n\\C[2]"},
         {"description":"Damage: a.mat * 2 - b.mdf\nDouble hit","damage":{"formula":"a.atk * 3"}},
         {"description":"Basic attack"}]
        """;

    [Fact]
    public void SkillTreeAddsDrawnLinesAndKeepsExistingWholeDescriptions()
    {
        Write("www/js/plugins.js", """var $plugins = [{"name":"FTKR_SkillTreeSystem","status":true}];""");
        Write("www/data/Skills.json", Skills);
        Write("www/data/Items.json", Skills);
        Write("www/data/custom/Skills.json", Skills);
        var rows = Scan();
        var lines = rows.Where(r => r.Context == "plugin:FTKR_SkillTreeSystem").ToArray();
        Assert.Equal(4, lines.Length);
        Assert.All(lines, row =>
        {
            Assert.Equal("www/data/Skills.json", row.Source);
            Assert.Equal("ui", row.Kind);
        });
        Assert.Contains(lines, r => r.Text == @"Cost: \V[1] MP" && r.Node == "$[1].description:line[2]");
        Assert.Contains(lines, r => r.Text == "Damage: a.mat * 2 - b.mdf");
        Assert.Equal(2, lines.Count(r => r.Text == "Double hit"));
        Assert.Contains(rows, r => r.Kind == "description" && r.Context == "Skills:description"
            && r.Text.StartsWith("Double hit\n\nCost:"));
        Assert.Contains(rows, r => r.Context == "Skills:name" && r.Text == "Wave");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrDisabledManifestDoesNotGrantDisplayRoles(bool manifest)
    {
        if (manifest)
            Write("www/js/plugins.js", """
                var $plugins = [{"name":"EventInformation","status":false},
                  {"name":"TMSoloMenu","status":false,"parameters":{"menuMat":"{\"name\":\"M.Attack\",\"width\":90}"}},
                  {"name":"FTKR_SkillTreeSystem","status":false}];
                """);
        Write("www/data/Map001.json", Map);
        Write("www/data/Skills.json", Skills);
        Write("www/js/plugins/EventInformation.js", "// not enabled");
        var rows = Scan();
        Assert.DoesNotContain(rows, r => r.Context.StartsWith("plugin:"));
        Assert.Contains(rows, r => r.Text == "Where are we?");
        Assert.Contains(rows, r => r.Kind == "description" && r.Context == "Skills:description");
    }
}
