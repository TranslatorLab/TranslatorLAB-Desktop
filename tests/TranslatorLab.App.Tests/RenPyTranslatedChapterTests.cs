namespace TranslatorLab.App.Tests;

public sealed class RenPyTranslatedChapterTests
{
    private static CatalogEntry Row(string file, int line, string id) =>
        new("dialogue", $"Message {line}", "translate:" + id, file, $"line:{line}");

    [Theory]
    [InlineData("game/tl/english/story.rpy")]
    [InlineData("scripts.rpa!tl/japanese/story.rpyc")]
    [InlineData(@"game\tl\english\story.rpy")]
    public void UsesContiguousSourceLabelsWithDuplicateTranslationIds(string file)
    {
        CatalogEntry[] original = [
            Row(file, 15, "town_01_455abcd1_1"), Row(file, 5, "town_01_455abcd1"),
            Row(file, 45, "town_01_c0ffeeba"), Row(file, 25, "town_01_34567890"),
            Row(file, 35, "town_02_left_abcdefff"),
            Row(file, 50, "strings") with { Kind="ui" }];
        var groups = new StoryChapterIndex(original, GameEngineKind.RenPy).Chapters;
        Assert.Equal(new[] { 3, 1, 1 }, groups.Select(ch => ch.Count));
        Assert.Equal(new[] { 5, 15, 25, 35, 45 }, groups.SelectMany(g => g).Select(e => int.Parse(e.Node[5..])));
        Assert.Same(original[0], groups[0][1]);
        Assert.Equal("translate:town_01_455abcd1_1", groups[0][1].Context);
    }

    [Fact]
    public void PreservesExplicitBoundariesAndLeavesUnrecognizedScriptsAlone()
    {
        var file = "game/tl/english/story.rpy";
        CatalogEntry[] rows = [Row(file, 1, "custom_one"), Row(file, 2, "custom_two"),
            Row(file, 3, "start_12345678") with { StoryChapter = 1 },
            Row(file, 4, "next_76543210") with { StoryChapter = 1 }];
        Assert.Equal(new[] { 2, 2 }, new StoryChapterIndex(rows, GameEngineKind.RenPy).Chapters.Select(ch=>ch.Count));
        var baseRows = rows.Select(e=>e with { Source="game/story.rpy", StoryChapter=0 }).ToArray();
        Assert.Equal(4, Assert.Single(new StoryChapterIndex(baseRows, GameEngineKind.RenPy).Chapters).Count);
        Assert.Empty(new StoryChapterIndex(baseRows.Select(e=>e with {Source="game/story.rpyc"}).ToArray(),
            GameEngineKind.RenPy).Chapters);
    }

    [Theory]
    [InlineData("[[ambient]]!!")]
    [InlineData("[[ambient] [hero]")]
    [InlineData("[[[actor.name]]")]
    [InlineData("[[outer [[inner]]")]
    [InlineData("[[ambient]] [list[index]]")]
    public void EscapedBracketsRoundTripWithoutSendingBareControlCharacters(string input)
    {
        var p = RenPyTextProtector.Protect(input, renPySyntax: true);
        Assert.DoesNotContain('[', p.Text);
        Assert.DoesNotContain(']', p.Text);
        Assert.Equal(input, RenPyTextProtector.Restore(p.Text, p));
        Assert.Equal(input.Replace("ambient","环境"), RenPyTextProtector.Restore(p.Text.Replace("ambient","环境"), p));
    }
}
