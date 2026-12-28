namespace TranslatorLab.App.Tests;

public sealed class RenPyTupleAnchorTests
{
    private const string Script = "game/base.rpa!part/story.rpy";
    private const string Header = "part/story.rpyc:20:game/part/story.rpy:1661234567:0#menu:";
    private static CatalogEntry Say(int line, string text = "Once more.", string source = Script) =>
        new("dialogue", text, "label:start", source, $"line:{line}") { StoryChapter = 1, ChoiceFlow = 9 };
    private static CatalogEntry Choice(int line, int menu, string text = "Go", string source = Script) =>
        new("menu", text, "label:start", source, $"line:{line}")
            { StoryChapter = 1, ChoiceFlow = 9, ChoiceMenu = menu };

    [Theory]
    [InlineData("part/story.rpyc:20:game/part/story.rpy:1661234567:0#say")]
    [InlineData(@"game\part\story.rpy:20:part\story.rpyc:1661234567:12#say")]
    [InlineData("renpy:part/story.rpy:20:game/part/story.rpy:1661234567:12345#say")]
    [InlineData("part/story.rpyc:20:game/part/story.rpyc:1661234567:2")]
    [InlineData(@"C:\demo\game\part\story.rpy:20:start#say")]
    [InlineData("part/story.rpyc:20#say")]
    public void UsesTheRealLineWhenSourceAndBytecodeOverlap(string location)
    {
        var index = new CatalogSourceBatchIndex([
            Say(1), Say(20), Say(20, source: "game/story.rpy"),
            Say(20, source: Script+"c") with { Kind = "script", Node = "pickle@0x5" }
        ]);
        Assert.True(index.TryResolveAnchor("dialogue", "Once more.", location, out var anchor));
        Assert.True(anchor.SourceResolvedFromLocation);
        Assert.Equal(Script, anchor.Batch.Source);
        Assert.Equal("line:20", anchor.Batch.Entries[anchor.Ordinal].Node);
    }

    [Theory]
    [InlineData("part/story.rpyc:20:game/other/story.rpy:1661234567:7#say")]
    [InlineData("part/story.rpyc:20:game/part/story.rpy:18:7#say")]
    [InlineData("part/story.rpyc:20:game/part/story.rpy:1661234567:text#say")]
    [InlineData("part/story.rpyc:20:game/part/story.rpy:1661234567:7#menu:unknown")]
    [InlineData("part/story.rpyc:20:game/part/story.rpy:1661234567:7:9#say")]
    [InlineData("part/story.rpyc:20:../part/story.rpy:1661234567:7#say")]
    [InlineData("/part/story.rpyc:20:part/story.rpy:1661234567:7#say")]
    [InlineData("part/story.rpyc:20:story.rpy:1661234567:7#say")]
    public void DoesNotTreatAnotherPathOrArbitraryColonMetadataAsARepeatedFile(string location)
    {
        var index = new CatalogSourceBatchIndex([Say(1), Say(20)]);
        Assert.False(index.TryResolveAnchor("dialogue", "Once more.", location, out _));
    }

    [Fact]
    public void HeaderMatchesOnlyTheUniqueChoiceInThatMenuRegardlessOfItemOrder()
    {
        var index = new CatalogSourceBatchIndex([
            Choice(9, 8), Say(21), Choice(22, 20, "Wait"), Choice(36, 20), Choice(48, 47),
            Choice(36, 20, source: Script+"c") with { Kind = "ui", Node = "pickle@0x7" }
        ]);
        Assert.True(index.TryResolveAnchor("menu", "Go", Header+"0", out var anchor));
        Assert.True(anchor.SourceResolvedFromLocation);
        Assert.Equal("line:36", anchor.Batch.Entries[anchor.Ordinal].Node);
        Assert.True(index.TryResolveAnchor("dialogue", "Once more.", Header+"narration", out var prompt));
        Assert.True(prompt.SourceResolvedFromLocation);
        Assert.Equal("line:21", prompt.Batch.Entries[prompt.Ordinal].Node);
    }

    [Fact]
    public void DuplicateChoiceUnknownHeaderAndDifferentBranchNeverUseAGuessedOrdinal()
    {
        var index = new CatalogSourceBatchIndex([
            Say(21), Choice(22, 20) with { ChoiceFlow = 15 }, Choice(24, 20), Choice(26, 25, "Stop")
        ]);
        Assert.False(index.TryResolveAnchor("menu", "Go", Header+"1", out _));
        Assert.False(index.TryResolveAnchor("menu", "Stop", Header+"1", out _));
        Assert.False(index.TryResolveAnchor("dialogue", "Once more.", Header+"narration", out _));
        Assert.False(index.TryResolveAnchor("dialogue", "Once more.", Header+"1", out _));
        Assert.False(index.TryResolveAnchor("menu", "Go", Header+"narration", out _));
        var copies = new CatalogSourceBatchIndex([
            Choice(22, 20), Choice(22, 20, source: "game/another.rpa!part/story.rpy")
        ]);
        Assert.False(copies.TryResolveAnchor("menu", "Go", Header+"0", out _));
    }
}
