using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyEngineIsolationTests
{
    private const string Report = "File \"game/ui screens.rpy\", line 42: keyword argument 'xpos' is incompatible with 'xalign'.\n    xalign 1 xpos 10\n             ^";
    private const string Visible = "An error occurred while opening the map.";

    [Theory]
    [InlineData(Report)]
    [InlineData("File \"gui.rpy\", line {1}: a statement is required.\r\n   text _(\"Label\")\r\n   ^\r\n")]
    public void RecognizeDeferredParseReport(string text) => Assert.True(DiagnosticTextPolicy.IsDiagnosticText(text));

    [Theory]
    [InlineData(Visible)]
    [InlineData("File \"game/map.rpy\", line 2: This is a clue.")]
    [InlineData("File \"notes.txt\", line 2: Try again.\n   North\n   ^")]
    [InlineData("File \"game/map.rpy\", line 2: Go up!\n   North\n   ^ here")]
    [InlineData("I found this " + Report)]
    public void RejectWeakSignals(string text) => Assert.False(DiagnosticTextPolicy.IsDiagnosticText(text));

    [Theory]
    [InlineData("pause .05")]
    [InlineData("Frame (\"gui/bar/main.webp\")")]
    [InlineData("1 <= map_stage <= 8 and finished == 0")]
    [InlineData("event_step % 2 == 0")]
    [InlineData("path1 *-1 > route2")]
    [InlineData("f\"event_name_{map_stage}\"")]
    public void OnlyUnboundCompiledExpressionsAreControls(string text)
    {
        var row = new CatalogEntry("script", text, "compiled:map.rpyc", "data.rpa!map.rpyc", "pickle@0x28");
        Assert.True(RenPyCompiledMetadata.IsControl(row));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Context="compiled-marked" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Kind="menu" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { StoryChapter=2 }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Source="game/map.rpy" }));
        Assert.False(RenPyCompiledMetadata.IsControl(row with { Text="Choose " + text }));
    }

    [Fact]
    public async Task LintHeaderIsolatesTheWholeReportWithoutHidingOrdinaryFiles()
    {
        var root = Directory.CreateTempSubdirectory();
        const string header = "Ren'Py 8.3.0.123 lint report, generated at: Monday";
        const string line = "This image was never defined.";
        try
        {
            root.CreateSubdirectory("game");
            File.WriteAllLines(Path.Combine(root.FullName, "checks.txt"), [header, line], Encoding.UTF8);
            File.WriteAllText(Path.Combine(root.FullName, "lint.txt"), Visible);
            var reports = new List<GameTextCatalogScanner.EngineDiagnostic>();
            var scanner = new GameTextCatalogScanner { OnEngineDiagnostic = reports.Add };
            var rows = scanner.ScanDirectory(root.FullName, GameEngineKind.RenPy);
            Assert.Equal(Visible, Assert.Single(rows).Text);
            Assert.Equal(header, Assert.Single(reports).Text);
            var first = new CatalogEntry("text", header, "file:checks.txt", "checks.txt", "line:1");
            var entries = new[] { first with { Text=line, Node="line:2" }, rows[0], first };
            var path = Path.Combine(root.FullName, "old.json");
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion=1, entries }));
            Assert.Equal(Visible, Assert.Single(await scanner.LoadCatalogAsync(path)).Text);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task CatalogIsolatesReportsAndLeavesOldFilesIntact()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var data = root.CreateSubdirectory("game");
            var path = Path.Combine(root.FullName, "catalog.json");
            using (var output = File.Create(Path.Combine(data.FullName, "ui.rpyc")))
            using (var compressed = new ZLibStream(output, CompressionLevel.Fastest))
            using (var writer = new BinaryWriter(compressed))
            {
                writer.Write(new byte[] { 0x80, 2 });
                foreach (var text in new[] { Report, "pause .5", Visible })
                {
                    var bytes = Encoding.UTF8.GetBytes(text);
                    writer.Write((byte)'X');
                    writer.Write(bytes.Length);
                    writer.Write(bytes);
                }
                writer.Write((byte)'.');
            }
            var reports = new List<GameTextCatalogScanner.EngineDiagnostic>();
            var scanner = new GameTextCatalogScanner { OnEngineDiagnostic = reports.Add };
            var rows = scanner.ScanDirectory(root.FullName, GameEngineKind.RenPy);
            Assert.Equal(Visible, Assert.Single(rows).Text);
            Assert.Equal(Report, Assert.Single(reports).Text);
            await scanner.SaveCatalogAsync(path, rows, engineDiagnostics: reports);
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            Assert.Equal(Report, json.RootElement.GetProperty("engineDiagnostics")[0].GetProperty("text").GetString());
            Assert.Equal(Visible, Assert.Single(await scanner.LoadCatalogAsync(path)).Text);

            var old = new[] { rows[0], rows[0] with { Text=Report }, rows[0] with { Text="pause .5" } };
            var raw = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion=1, entries=old });
            File.WriteAllBytes(path, raw);
            Assert.Equal(Visible, Assert.Single(await scanner.LoadCatalogAsync(path)).Text);
            Assert.Equal(raw, File.ReadAllBytes(path));

            var store = new RenPyNativeTranslationStore(data.FullName, "en", "zh-CN");
            var cache = new TranslationCache(Path.Combine(root.FullName,"translations.json"), store);
            cache.Set("en", "zh-CN", "script", Report, "旧诊断");
            cache.Set("en", "zh-CN", "script", Visible, "打开地图时出错。");
            await cache.SavePendingAsync(default);
            var rendered = Encoding.UTF8.GetString(Assert.Single(await store.GetStandaloneFilesAsync()).Contents);
            Assert.DoesNotContain("xalign", rendered);
            Assert.Contains(Visible, rendered);
        }
        finally { root.Delete(true); }
    }
}
