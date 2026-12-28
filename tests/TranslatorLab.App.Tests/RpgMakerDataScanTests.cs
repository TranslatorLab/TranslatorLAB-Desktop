namespace TranslatorLab.App.Tests;

using System.Collections.ObjectModel;
using TranslatorLab.App;

public sealed class RpgMakerDataScanTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("translatorlab-json-");

    public void Dispose() => _root.Delete(recursive: true);

    private string Data => Path.Combine(_root.FullName, "data");
    private void Write(string file, string json, int padding = 0)
    {
        var path = Path.Combine(Data, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new string(' ', padding) + json);
    }

    private void Read(ICollection<CatalogEntry> rows, CatalogCachePlan plan, CancellationToken token = default) =>
        GameTextCatalogScanner.ScanRpgMakerData(_root.FullName, Data, rows, plan, token);

    private const string Event = """
        {"events":[null,{"pages":[{"list":[null,{"code":401,"parameters":["Wait here."]},
            {"code":102,"parameters":[["Go home","Stay here"]]}]}]}]}
        """;

    private sealed class OrderedRows(Action? added = null) : Collection<CatalogEntry>
    {
        private readonly int _caller = Environment.CurrentManagedThreadId;
        protected override void InsertItem(int index, CatalogEntry item)
        {
            Assert.Equal(_caller, Environment.CurrentManagedThreadId);
            base.InsertItem(index, item);
            added?.Invoke();
        }
    }

    [Fact]
    public void FileWindowsMergeByEnumerationOrderAndKeepRepeatedOccurrences()
    {
        for (int i = 1; i <= 39; ++i)
            if (i != 17) Write($"Map{i:000}.json", Event, i == 14 ? 600_000 : (i % 3 + 1) * 12_000);
        Write("Map006.copy.json", Event);
        Write("Map017.JSON", """{"code":401,"parameters":[}""");
        Write("misc/Map100.extra.json", Event);
        Write("readme.txt", Event);
        Write("System.json", """{"terms":{"commands":["Fight","Flee"]}}""");

        var serial = new OrderedRows();
        Read(serial, default);
        Assert.Equal(39, serial.Count(e => e.Kind == "dialogue"));
        Assert.Equal(78, serial.Count(e => e.Kind == "menu"));
        Assert.Equal(2, serial.Count(e => e.Kind == "ui"));
        Assert.DoesNotContain(serial, e => e.Source.EndsWith("Map006.copy.json"));
        Assert.Contains(serial, e => e.Source.EndsWith("misc/Map100.extra.json"));
        foreach (var plan in new[] { new CatalogCachePlan(1, 65536, 1048576),
                     new CatalogCachePlan(2, 65536, 1048576), new CatalogCachePlan(6, 262144, 24 << 20) })
        {
            var actual = new OrderedRows();
            Read(actual, plan);
            Assert.Equal<CatalogEntry>(serial, actual);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NumericAndHiddenCellsRetainContainerIndicesAndVisibleLeaves(bool mz)
    {
        var engine = mz ? GameEngineKind.RpgMakerMz : GameEngineKind.RpgMakerMv;
        Write("Map002.json", """
            {"data":[4,8,null,false,"Internal cell",{"displayName":"Hidden lake"}],
             "events":[null,1,{"pages":[null,{"list":[false,{"code":401,"parameters":["The boat is ready."]}]}]}]}
            """);
        Write("System.json", """{"terms":{"commands":["Gather","Go home"]}}""");
        Write("Quests.json", """[null,{"steps":[[],["Find the crossing.",100]]}]""");

        var rows = new GameTextCatalogScanner().ScanDirectory(_root.FullName, engine);
        Assert.Contains(rows, e => e.Text == "Hidden lake" && e.Node == "$.data[5].displayName");
        Assert.Contains(rows, e => e.Text == "The boat is ready."
            && e.Node == "$.events[2].pages[1].list[1].parameters[0]");
        Assert.Contains(rows, e => e.Text == "Go home" && e.Node == "$.terms.commands[1]");
        Assert.Contains(rows, e => e.Text == "Find the crossing." && e.Node == "$[1].steps[1][0]");
        Assert.DoesNotContain(rows, e => e.Text == "Internal cell");
    }

    [Fact]
    public void CancelBeforeReadOrDuringMergeStopsTheScannerOnItsCaller()
    {
        for (int i = 1; i <= 5; ++i)
            Write($"Map{i:000}.json", Event, 64 * 1024);
        using var cancellation = new CancellationTokenSource();
        var plan = new CatalogCachePlan(3, 65536, 8 << 20);
        var rows = new OrderedRows(() => cancellation.Cancel());
        var error = Assert.Throws<OperationCanceledException>(() => Read(rows, plan, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Single(rows);
        Assert.Throws<OperationCanceledException>(() => Read([], plan, cancellation.Token));
    }
}
