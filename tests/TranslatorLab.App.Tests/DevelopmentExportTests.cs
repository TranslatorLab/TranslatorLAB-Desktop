using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class DevelopmentExportTests
{
    private const string Proof = "PASS: screen creation, modal timer expiry, dismiss input";
    private const string Store = """
        {"languages":{"english":{"app[content][about]":"Learn about the game.",
        "app[content][short_description]":"A short introduction.",
        "app[content][sysreqs][mac][min][graphics]":"Graphics requirements",
        "app[content][earlyaccess][story]":"Keep this plot.",
        "message":"This character is speaking."}}}
        """;

    [Fact]
    public void FreshScanRequiresBothFileAndContentAndKeepsUnrecognizedFields()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            void Write(string path, string text)
            {
                var file = Path.Combine(root.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
            }
            const string backup = "default ready = False\nlabel intro:\nscene sunset\nCome this way.";
            Write("artifacts/check/intro.before.rpy.txt", backup);
            Write("artifacts/check/continuity-audit.txt", "Continuity audit\nCanonical source files: 34\n- Game episode files: 9\nFor review only.");
            Write("artifacts/modal-check/passed.txt", Proof + "\nKeep this memo.");
            Write("artifacts/startup-build-check.json", """
                {"build":{"renpy_patterns":[["Renpy source"]],"base_patterns":[["Base source"]],
                "packages":[{"file_lists":["Core files"],"description":"Packaging notes"}]},"story":"Keep this scene."}
                """);
            Write("artifacts/storepage_413_revised.json", Store);
            Write("artifacts/tools/translator_v42_config.json", """
                {"dialogue_context":{"helper":{"addressee":"Their friend","notes":"Editorial notes","text":"Keep this answer."}},
                "speaker_gender":{"helper":"Unknown gender"},"terminology_rules":[{"guidance":"Translate this carefully."}]}
                """);
            Write("artifacts/tools/original_hashes.json", JsonSerializer.Serialize(new Dictionary<string,string>
            {
                ["tool.py"] = new string('a',64), ["notes.md"] = new string('b',64), ["other.json"] = "Keep this message."
            }));
            Write("artifacts/intro.before.rpy.txt", "label intro:\njump next\nAn ordinary note.");
            Write("artifacts/continuity-audit.txt", "Continuity audit\nKeep this diary.");
            Write("artifacts/other-check/passed.txt", "PASS: Keep this report.");
            Write("artifacts/story.txt", backup);
            Write("artifacts/shop.json", Store);
            Write("game/artifacts/storepage_413_revised.json", Store);
            Write("game/story.rpy", "label start:\n    \"Come this way.\"\n    return\n");
            var actual = new GameTextCatalogScanner().ScanDirectory(root.FullName, GameEngineKind.RenPy);
            Assert.DoesNotContain(actual, e => e.Source.StartsWith("artifacts/check/"));
            void Expect(string file, params string[] expected) =>
                Assert.Equal(expected.Order(), actual.Where(e => e.Source == file).Select(e => e.Text).Order());
            Expect("artifacts/modal-check/passed.txt", "Keep this memo.");
            Expect("artifacts/startup-build-check.json", "Keep this scene.");
            Expect("artifacts/storepage_413_revised.json", "Keep this plot.", "This character is speaking.");
            Expect("artifacts/tools/translator_v42_config.json", "Keep this answer.");
            Expect("artifacts/tools/original_hashes.json", "Keep this message.");
            Assert.Contains(actual, e => e.Source == "artifacts/intro.before.rpy.txt" && e.Text == "An ordinary note.");
            Assert.Contains(actual, e => e.Source == "artifacts/continuity-audit.txt" && e.Text == "Keep this diary.");
            Assert.Contains(actual, e => e.Text == "PASS: Keep this report.");
            Assert.Contains(actual, e => e.Source == "artifacts/story.txt" && e.Text == "Come this way.");
            Assert.Contains(actual, e => e.Source == "game/story.rpy" && e.Text == "Come this way.");
            Assert.Contains(actual, e => e.Source == "artifacts/shop.json" && e.Text == "Learn about the game.");
            Assert.Contains(actual, e => e.Source == "game/artifacts/storepage_413_revised.json" && e.Text == "Learn about the game.");
            Assert.Equal(backup, File.ReadAllText(Path.Combine(root.FullName, "artifacts/check/intro.before.rpy.txt")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ReorderedCatalogProtectsScriptsRuntimeStoryAndAmbiguousSources()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var catalog = Path.Combine(root.FullName, "catalog.json");
            var first = new CatalogEntry("text", "label intro:", "file:demo.before.rpy.txt", @"artifacts\demo.before.rpy.txt", "line:1");
            var exported = new[] { first, first with { Text = "default hero = True", Node = "line:2" },
                first with { Text = "jump finish", Node = "line:3" }, first with { Text = "Take care.", Node = "line:4" } };
            var keep = new[]
            {
                first with { Context = "runtime:dialogue", Text = "Take care." },
                first with { Context = "event:show-text", Text = "A live event." },
                first with { Context = "file:other.txt", Text = "A different context." },
                first with { Node = "script:1", Text = "Script node." },
                first with { StoryChapter = -1, Text = "A compiled string." },
                first with { StorySequence = 12, Text = "A story line." },
                first with { ChoiceMenu = 3, Text = "Choose a route." },
                first with { ChoiceFlow = 4, Text = "Decision made." },
                first with { Kind = "script", Text = "A script." },
                first with { Kind = "dialogue", Text = "A dialogue." },
                first with { Kind = "menu", Text = "A choice." }
            };
            var traversal = exported.Select(e => e with { Source = "artifacts/../demo.before.rpy.txt" });
            var archive = exported.Select(e => e with { Source = "artifacts/archive.zip!/demo.before.rpy.txt" });
            var entries = keep.Concat(traversal).Concat(archive).Concat(exported.Reverse()).ToArray();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries });
            File.WriteAllBytes(catalog, bytes);
            var actual = await new GameTextCatalogScanner().LoadCatalogAsync(catalog);
            Assert.Equal(keep.Length + 8, actual.Count);
            foreach (var entry in keep) Assert.Contains(actual, e => e.Text == entry.Text && e.Context == entry.Context);
            Assert.Equal(bytes, File.ReadAllBytes(catalog));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("startup-build-check.json", "$.build.packages[0].name", "$.build.renpy_patterns[0].story", "$.build.base_patterns[0].story")]
    [InlineData("storepage_32.json", "$.languages.en['app[content][about]']", "$.languages.en['app[content][short_description]']", "$.languages.en['app[content][earlyaccess][story]']")]
    [InlineData("translator_v10_config.json", "$.dialogue_context.hero.notes", "$.speaker_gender.hero", "$.terminology_rules[0].story")]
    [InlineData("original_hashes.json", "$['notes.md']", "$['other.md']", "$['game.json']")]
    public async Task SimilarJsonWithoutSupportingFieldsIsEligible(string file, string first, string second, string third)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var catalog = Path.Combine(root.FullName, "catalog.json");
            var one = new CatalogEntry("text", new string('c',64), "file:" + file, "artifacts/" + file, first);
            var entries = new[] { one, one with { Text = "An introduction.", Node = second },
                one with { Text = "A story.", Node = third } };
            File.WriteAllBytes(catalog, JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries }));
            Assert.Equal(entries.Length, (await new GameTextCatalogScanner().LoadCatalogAsync(catalog)).Count);
        }
        finally { root.Delete(true); }
    }
}
