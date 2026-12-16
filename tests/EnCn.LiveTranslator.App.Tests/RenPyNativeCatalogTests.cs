namespace EnCn.LiveTranslator.App.Tests;

public sealed class RenPyNativeCatalogTests
{
    [Theory]
    [InlineData("tl/chinese/script.rpy", true)]
    [InlineData("tl/live_translator_schinese/live_translator/strings.rpy", true)]
    [InlineData("game/tl/japanese/script.rpyc", true)]
    [InlineData("tl\\chinese\\script.rpyc", true)]
    [InlineData("zz_live_translator_languages.rpy", true)]
    [InlineData("zz_live_translator_languages.rpyc", true)]
    [InlineData("story/chapter1.rpy", false)]
    [InlineData("battle/tl_scene.rpy", false)]
    public void CatalogNeverTranslatesTranslationOutput(string path, bool ignored) =>
        Assert.Equal(ignored, GameTextCatalogScanner.IsRenPyTranslationOutput(path));

    [Fact]
    public void LooseNativeAndThirdPartyTranslationsAreExcludedFromRealScan()
    {
        var root = Path.Combine(Path.GetTempPath(), "native-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "game", "tl", "chinese"));
        try
        {
            File.WriteAllText(Path.Combine(root, "game", "story.rpy"), "label start:\n    \"The original story.\"\n");
            File.WriteAllText(Path.Combine(root, "game", "tl", "chinese", "script.rpy"), "translate chinese strings:\n    old \"Translation output must never be input.\"\n    new \"译文\"\n");
            File.WriteAllText(Path.Combine(root, "game", "zz_live_translator_languages.rpy"), "screen language_picker():\n    text \"Native picker label.\"\n");
            var entries = new GameTextCatalogScanner().ScanDirectory(root, GameEngineKind.RenPy);
            Assert.Contains(entries, item => item.Text == "The original story.");
            Assert.DoesNotContain(entries, item => item.Text.Contains("Translation output", StringComparison.Ordinal) || item.Text == "Native picker label.");
        }
        finally { Directory.Delete(root, true); }
    }
}
