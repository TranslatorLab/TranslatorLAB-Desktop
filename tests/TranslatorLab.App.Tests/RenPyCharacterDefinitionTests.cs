using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCharacterDefinitionTests
{
    private static List<CatalogEntry> Catalog(string script, string source = "game/people.rpy")
    {
        var rows = new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines(script.Split('\n'), source, "fixture", rows, default);
        return rows;
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void MultilineCharacterUsesPhysicalLineEndings(string ending)
    {
        var rows = Catalog(string.Join(ending, "define alice = Character(", "  _(\"Alice\"),", "  color=\"#333\")"));
        Assert.Equal("Alice", Assert.Single(rows).Text);
    }

    [Fact]
    public void StaticDefinitionsAreSeparateFromStoryAndRetainEachOccurrence()
    {
        var rows = Catalog("""
            define a = Character("Alice", color="#abc", image="portrait")
            define b = Character(
                _("Dr. Zoe"),  # first argument on another physical line
                voice_tag="voice",
                who_color="#aabbcc",
            )
            define copy = Character('Alice')
            label start:
                a "Fixture dialogue."
            """);
        var names = rows.Where(row => row.Kind == "name").ToArray();
        Assert.Equal(new[] { "Alice", "Dr. Zoe", "Alice" }, names.Select(row => row.Text));
        Assert.Equal(new[] { "line:1", "line:3", "line:7" }, names.Select(row => row.Node));
        Assert.All(names, row =>
        {
            Assert.Equal("character", row.Context);
            Assert.Equal("game/people.rpy", row.Source);
            Assert.Equal(0, row.StoryChapter);
            Assert.Equal(0, row.StorySequence);
        });
        Assert.Equal(4, rows.Count);
        var story = Assert.Single(new StoryChapterIndex(rows, GameEngineKind.RenPy).Chapters);
        var dialogue = Assert.Single(story);
        Assert.Equal("dialogue", dialogue.Kind);
        Assert.Equal("line:9", dialogue.Node);
        Assert.Equal("label:start", dialogue.Context);
    }

    [Theory]
    [InlineData("Character('Alice')", "Alice")]
    [InlineData("Character(_(\"Anne-Marie\"), kind=nvl)", "Anne-Marie")]
    [InlineData("Character ( _ ( 'D\\'Arcy' ), color = '#fff', ) # note", "D'Arcy")]
    [InlineData("Character(\n    'Renée',\n    dynamic=False, who_size=22)", "Renée")]
    public void ExpressionReaderAndPlainArchiveSourceAgree(string expression, string expected)
    {
        Assert.True(RenPySourceReader.TryReadCharacterExpression(expression, default, out var name));
        Assert.Equal(expected, name);
        var entry = Assert.Single(Catalog("define actor = " + expression, "game/script.rpa!people.rpy"));
        Assert.Equal("name", entry.Kind);
        Assert.Equal(expected, entry.Text);
    }

    [Theory]
    [InlineData("Character(None)")]
    [InlineData("Character('')")]
    [InlineData("Character('???')")]
    [InlineData("Character('player_name')")]
    [InlineData("Character('[player]')")]
    [InlineData("Character(_('Dr. [player]'))")]
    [InlineData("Character('{b}Alice{/b}')")]
    [InlineData("Character('%(username)s')")]
    [InlineData("Character('Name\\nValue')")]
    [InlineData("Character(r'Guest')")]
    [InlineData("Character(f'Guest')")]
    [InlineData("Character('''Guest''')")]
    [InlineData("Character('\u0060Guest\u0060')")]
    [InlineData("Character(\u0060Guest\u0060)")]
    [InlineData("Character(player_name)")]
    [InlineData("Character('Guest' + suffix)")]
    [InlineData("Character('Guest' if ready else 'Host')")]
    [InlineData("Character('Guest') if ready else Character('Host')")]
    [InlineData("Character('Guest', dynamic=True)")]
    [InlineData("Character('Guest', condition='show_name')")]
    [InlineData("Character('Guest', who_prefix='Dr. ')")]
    [InlineData("Character('Guest', callback=custom())")]
    [InlineData("Character('Guest', color=pick_color())")]
    [InlineData("Character('Guest', **opts)")]
    [InlineData("Character(renpy.input('Enter your name'))")]
    [InlineData("Character('Guest', callback=renpy.say(None, 'Internal.'))")]
    [InlineData("Character(name='Guest')")]
    [InlineData("Character('Guest').name")]
    [InlineData("Character('Guest'")]
    [InlineData("DynamicCharacter('guest')")]
    [InlineData("MyCharacter('Guest')")]
    [InlineData("store.Character('Guest')")]
    public void AmbiguousCallsDoNotProvideNamesOrDialogue(string expression)
    {
        Assert.False(RenPySourceReader.TryReadCharacterExpression(expression, default, out var name));
        Assert.Empty(name);
        Assert.Empty(Catalog("define actor = " + expression));
    }

    [Fact]
    public void IgnoreCommentsPythonBlocksDynamicDefaultsAndInheritedLanguageScripts()
    {
        Assert.Empty(Catalog(""""
            # define hidden = Character("Comment")
            default user = Character(renpy.input("Default"))
            if flag:
                define conditional = Character("Conditional")
            init python:
                actor = Character("Python")
                doc = """
            define embedded = Character("Embedded")
                """
            """"));
        const string line = "define a = Character('Alice')";
        Assert.Empty(Catalog(line, "game/tl/en/people.rpy"));
        Assert.Empty(Catalog(line, "game/data.rpa!tl/en/people.rpy"));
        using var reader = new StringReader(line);
        RenPySourceReader.Scan(reader.ReadLine, "creator", default, (_, _, _, _) => Assert.Fail());
    }

    [Fact]
    public void ExpressionRequiresOneBoundedRightHandSideAndHonorsCancellation()
    {
        const string call = "Character('Alice')";
        Assert.False(RenPySourceReader.TryReadCharacterExpression("define a = " + call, default, out _));
        Assert.False(RenPySourceReader.TryReadCharacterExpression(call + "\n" + call, default, out _));
        Assert.False(RenPySourceReader.TryReadCharacterExpression(call + new string(' ', 17000), default, out _));
        Assert.Throws<OperationCanceledException>(() =>
            RenPySourceReader.TryReadCharacterExpression(call, new CancellationToken(true), out _));
    }
}
