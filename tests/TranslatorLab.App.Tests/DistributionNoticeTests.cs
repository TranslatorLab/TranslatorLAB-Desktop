using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class DistributionNoticeTests
{
    [Theory]
    [InlineData("game/licenses/Font_COPYRIGHT.txt", "Copyright (c) 2024 Font Authors")]
    [InlineData("game/licenses/Font_LICENSE.txt", "Apache License")]
    [InlineData("game/font_licenses/OFLBook.txt", "SIL OPEN FONT LICENSE Version 1.1")]
    [InlineData("game/fonts/renpy-LICENSE.txt", "Permission is hereby granted, free of charge, to any person")]
    public async Task RequiresBothHeaderAndFileAndKeepsVisibleOccurrences(string path, string header)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var location = Path.Combine(root.FullName, path);
            Directory.CreateDirectory(Path.GetDirectoryName(location)!);
            const string line = "Any further questions about this agreement?";
            File.WriteAllLines(location, ["", header, line]);
            var normal = Path.Combine(root.FullName, "game", "story.txt");
            File.WriteAllLines(normal, [header, line]);
            File.WriteAllText(Path.Combine(root.FullName, "game", "license.txt"), "May I see your license?");
            var scanner = new GameTextCatalogScanner();
            var actual = scanner.ScanDirectory(root.FullName, GameEngineKind.RenPy);
            Assert.DoesNotContain(actual, e => e.Source == path);
            Assert.Contains(actual, e => e.Text == line && e.Source == "game/story.txt");
            Assert.Contains(actual, e => e.Text == "May I see your license?");
            var catalog = Path.Combine(root.FullName, "legacy.json");
            var first = new CatalogEntry("text", header, "file:" + Path.GetFileName(path), path, "line:2");
            var shown = first with { Context = "event:show-text", Kind = "dialogue", Text = line };
            var entries = new[] { first with { Text = line, Node = "line:3" }, shown, first };
            File.WriteAllBytes(catalog, JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, entries }));
            Assert.Equal(shown, Assert.Single(await scanner.LoadCatalogAsync(catalog)));
            Assert.Equal(3, File.ReadAllLines(location).Length);
        }
        finally { root.Delete(true); }
    }
}
