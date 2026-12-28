using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RpgMakerPluginDocumentTests
{
    private sealed class FixtureDirectory : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("rpgmaker-documents-");
        public string Path => root.FullName;
        public void Write(string relative, string content)
        {
            var file = new FileInfo(System.IO.Path.Combine(Path, relative));
            file.Directory!.Create();
            File.WriteAllText(file.FullName, content);
        }
        public void Dispose() => root.Delete(true);
    }

    private const string History = "js/AB_BuildPanel Version History.txt";
    private const string Terms = "js/AB_BuildPanel Terms of Use.txt";
    private const string Display = "Review the changes before continuing.";
    private static readonly string[] Releases = [
        "* v1.2.3.4 [10.2] (08-Mar-2022)",
        "* v1.2.3.5 [10.3] (09-Mar-2022)",
        "* v1.2.3.6 [10.4] (10-Mar-2022)"
    ];
    private static readonly string[] License = [
        "Terms & Conditions of Use", "This plugin is available under CC BY-NC 4.0.", "For RPG Maker MV projects."
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FreshScanSkipsOnlyConfirmedLoosePluginDocumentation(bool mv)
    {
        using var fixture = new FixtureDirectory();
        var prefix = mv ? "www/" : "";
        var history = string.Join("\n", new string('\n', 34), Display, string.Join("\n", Releases));
        var terms = string.Join("\n", License) + "\n" + Display;
        fixture.Write(prefix + History, history);
        fixture.Write(prefix + Terms, terms);
        fixture.Write(prefix + "Messages.txt", Display);
        fixture.Write(prefix + "data/CommonEvents.json", """
            [null,{"list":[{"code":401,"parameters":["Review the changes before continuing."]}]}]
            """);
        fixture.Write(prefix + "js/plugins.js", """
            var $plugins = [{"name":"AB_BuildPanel","status":true,"parameters":{"WindowTitle":"Terms of Use"}}];
            """);
        fixture.Write(prefix + "story/AB_BuildPanel Version History.txt", history);
        fixture.Write(prefix + "js/Terms of Use.txt", terms);
        fixture.Write(prefix + "js/CD_Story Version History.txt", string.Join("\n", Releases[..2]) + "\n" + Display);
        fixture.Write(prefix + "js/CD_Story Terms of Use.txt", License[0] + "\n" + Display);

        var rows = new GameTextCatalogScanner().ScanDirectory(fixture.Path,
            mv ? GameEngineKind.RpgMakerMv : GameEngineKind.RpgMakerMz);
        Assert.DoesNotContain(rows, r => r.Source == prefix + History || r.Source == prefix + Terms);
        Assert.Contains(rows, r => r.Text == Display && r.Context == "event:show-text");
        Assert.Contains(rows, r => r.Text == "Terms of Use" && r.Kind == "ui" && r.Context.StartsWith("plugin:"));
        foreach (var path in new[] { "Messages.txt", "story/AB_BuildPanel Version History.txt",
            "js/Terms of Use.txt", "js/CD_Story Version History.txt", "js/CD_Story Terms of Use.txt" })
            Assert.Contains(rows, r => r.Source == prefix + path && r.Text == Display);
    }

    [Fact]
    public async Task ReloadChecksPerFileEvidenceAndKeepsSameWordsAtOtherLocations()
    {
        using var fixture = new FixtureDirectory();
        static CatalogEntry Row(string path, string text, int line) =>
            new(path == History ? "dialogue" : "ui", text, "file:" + path[3..], "www/" + path, "line:" + line);
        var story = Row(History, Display, 3) with { Context = "event:show-text" };
        var button = Row(Terms, Display, 8) with { Context = "plugin:AB_BuildPanel" };
        var preserved = Row(History, Display, 2) with { StoryChapter = 2 };
        var other = Row(Terms, Display, 4) with { Node = "$.parameters.title" };
        var unrelated = Row(Terms, Display, 7) with { Context = "file:Panel.txt" };
        CatalogEntry[] entries = [
            Row(History, Display, 1), Row(Terms, Display, 5), story, button, preserved, other, unrelated,
            .. License.Select((text, i) => Row(Terms, text, i + 10)),
            .. Releases.Select((text, i) => Row(History, text, i + 40))
        ];
        var path = Path.Combine(fixture.Path, "catalog.json");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries = entries.Reverse() },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllBytes(path, bytes);
        var rows = await new GameTextCatalogScanner().LoadCatalogAsync(path);
        Assert.Equal(5, rows.Count);
        Assert.All(new[] { story, button, preserved, other, unrelated }, row => Assert.Contains(row, rows));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }
}
