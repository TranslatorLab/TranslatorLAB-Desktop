using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class CatalogCachePlanTests
{
    private const int KiB = 1024, MiB = 1024 * KiB;

    [Theory]
    [InlineData(1024, 96, 16, 32768, 6, 256, 24)]
    [InlineData(512, 32, 16, 16384, 2, 128, 8)]
    [InlineData(2048, 256, 128, 65536, 6, 512, 32)]
    [InlineData(1024, 96, 16, 512, 1, 256, 4)]
    [InlineData(1024, 96, 2, 16384, 1, 256, 24)]
    [InlineData(1024, 96, 16, 0, 1, 256, 1)]
    [InlineData(0, 0, 16, 32768, 1, 64, 1)]
    public void PlanUsesOneCacheDomainAndRespectsCpuAndMemoryLimits(
        int l2KiB, int l3MiB, int processors, int memoryMiB, int workers, int blockKiB, int windowMiB)
    {
        var plan = CatalogCachePlan.Create(new(l2KiB * KiB, l3MiB * MiB), processors, (long)memoryMiB * MiB);
        Assert.Equal(new CatalogCachePlan(workers, blockKiB * KiB, windowMiB * MiB), plan);
        Assert.Equal(3, plan.Capacity(3, 256));
        Assert.Equal(windowMiB * MiB / 256, plan.Capacity(int.MaxValue, 256));
    }

    private static CatalogEntry[] MixedCatalog()
    {
        var entries = Enumerable.Range(1, 8700).Select(i =>
            new CatalogEntry(i % 7 == 0 ? "menu" : "dialogue", $"  Please check\r\nthe clock {i}. ",
                "label:\ttest", @"game\clock.rpy", $"line:{i}")
                { StoryChapter = 1, ChoiceFlow = i % 3, StorySequence = i }).ToArray();
        entries[1] = new(" UI ", "Resume", "screen:home", "game/home.rpy", "line:8") { ChoiceMenu = 11 };
        entries[2] = new("dialogue", "Start\u0001here.", "event:show-text", "data/Map001.json", "list:12");
        entries[3] = new("ui", "Broken\u0001input", "", "game/menu.rpy", "");
        entries[4] = new("name", "Finley", "", null!, null!);
        entries[5] = new("ui", "First", "label:p", "LiveTranslatorData/runtime-misses.tsv", "miss:3");
        entries[6] = null!;
        entries[7] = new("ui", new string('x', 900_000), "", "", "");
        entries[^1] = entries[1] with { Source = "GAME/HOME.RPY", ChoiceMenu = 22 };
        entries[^2] = entries[0] with { ChoiceFlow = 9 };
        return entries;
    }

    [Theory]
    [InlineData(4, 65536, 1048576)]
    [InlineData(6, 262144, 25165824)]
    [InlineData(2, 32, 0)]
    [InlineData(2, 0, 255)]
    [InlineData(3, 4096, -512)]
    public void WindowMergeIsStableAcrossDuplicatesInvalidRowsAndOversizeText(int workers, int block, int window)
    {
        var rows = MixedCatalog();
        var baseline = GameTextCatalogScanner.NormalizeCatalog(rows, new(1, 64 * KiB, MiB), default);
        var plan = new CatalogCachePlan(workers, block, window);
        var result = GameTextCatalogScanner.NormalizeCatalog(rows, plan, default);
        Assert.Equal(baseline.ToArray(), result.ToArray());
        Assert.Equal(baseline.ToArray(), GameTextCatalogScanner.NormalizeCatalog(rows.ToList(), plan, default).ToArray());
        Assert.Equal("First", result[0].Text);
        Assert.Equal("unknown", Assert.Single(result, row => row.Text == "Finley").Source);
        Assert.Contains(result, row => row.Text == "Start\u0001here.");
        Assert.DoesNotContain(result, row => row.Text == "Broken\u0001input");
        Assert.Equal(11, Assert.Single(result, row => row.Text == "Resume").ChoiceMenu);
        Assert.Equal(1, Assert.Single(result, row => row.Text == "Please check\nthe clock 1.").ChoiceFlow);
    }

    [Fact]
    public void FirstUsableRowDeterminesSourceOrderAndSpelling()
    {
        CatalogEntry[] rows = [
            new("ui", " ", "ignored", "game/a.rpy", "line:1"),
            new("ui", "Wake up", "ignored", "game/b.rpy", "line:1"),
            new("name", "Bo", "", "game/A.rpy", "line:4"),
            new("ui", "Wake up", "", "game/a.rpy", "line:2"),
            new("ui", "Old label", "", "LiveTranslatorData/runtime-misses.tsv", "miss:3")
        ];
        var index = new CatalogSourceBatchIndex(rows);
        Assert.Equal(new[] { "game/b.rpy", "game/A.rpy" }, index.Sources.Select(s => s.Source));
        Assert.Equal(new[] { "Wake up", "Bo" }, index.Sources.Last().Entries.Select(e => e.Text));
        Assert.All(index.Sources.SelectMany(s => s.Entries), e => Assert.Equal("", e.Context));
    }

    [Fact]
    public async Task CancelledScanCannotReplaceAnExistingCatalogOrPublishAnIndex()
    {
        var rows = MixedCatalog();
        using var source = new CancellationTokenSource();
        source.Cancel();
        var plan = new CatalogCachePlan(4, 64 * KiB, MiB);
        Assert.Throws<OperationCanceledException>(() =>
            GameTextCatalogScanner.NormalizeCatalog(rows, plan, source.Token));
        Assert.Throws<OperationCanceledException>(() => new CatalogSourceBatchIndex(rows, source.Token));
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "intact");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new GameTextCatalogScanner().SaveCatalogAsync(path, rows, source.Token));
            Assert.Equal("intact", await File.ReadAllTextAsync(path));
        }
        finally { File.Delete(path); }
    }
}
