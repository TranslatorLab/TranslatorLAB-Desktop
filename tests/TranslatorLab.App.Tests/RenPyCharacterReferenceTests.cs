using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCharacterReferenceTests
{
    private static CatalogEntry[] Names(string script, string source = "game/script.rpy")
    {
        var rows = new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines(script.Split('\n'),source,"fixture",rows,default);
        return rows.Where(row => row.Kind=="name").ToArray();
    }

    [Fact]
    public void DeclaredNameAndNicknameResolveOnlyInsideTheValidatedCall()
    {
        var names = Names("""
            define captain = "Adeline"
            define nick = 'Ada'
            define unused = "Unrelated"
            define c = Character(captain, color="#ddee33",)
            define t = Character(
                _("[nick]'s Thoughts"), what_italic=True, who_bold=False, what_color="#ddee33",)
            label start:
                $ nick = renpy.input("Choose a nickname.")
                c "Meet [nick]."
            """);
        Assert.Equal(new[]{"Adeline","Ada","Ada's Thoughts"},names.Select(r => r.Text));
        Assert.Equal(new[]{"line:4","line:2","line:5"},names.Select(r => r.Node));
        Assert.All(names,r =>
        {
            Assert.Equal("character",r.Context);
            Assert.Equal(0,r.StoryChapter);
        });
    }

    [Theory]
    [InlineData("define x = 'Mary'\ndefine x = 'Noah'\ndefine actor = Character(x)")]
    [InlineData("define x = 'Mary'\ndefine x = lookup()\ndefine actor = Character(x)")]
    [InlineData("define x = renpy.input('Your name')\ndefine actor = Character(x)")]
    [InlineData("define x = 'Mary'\ndefine actor = Character(x, dynamic=True)")]
    [InlineData("define x = 'Mary'\ndefine actor = Character(x, callback=run())")]
    [InlineData("default x = 'none'\ndefine actor = Character('[x]')")]
    [InlineData("default x = renpy.input('Name')\ndefine actor = DynamicCharacter('x')")]
    [InlineData("default x = 'Mary'\ndefine actor = DynamicCharacter('x.name')")]
    [InlineData("define actor = Character(None, image='acting')")]
    [InlineData("define x = 'Mary'\ndefine actor = Character(x if ok else 'Another')")]
    [InlineData("define x = 'Mary'\ndefine actor = Character(_('[x!r]'))")]
    [InlineData("define x = 'Mary'\ndefine actor = Character(_('[x.name]'))")]
    [InlineData("define x = 'Mary'\ndefine actor = Character(_('[x] and [x]'))")]
    [InlineData("define x = 'Mary'\ndefine actor = Character(_('[x] {p}'))")]
    [InlineData("define x = 'Mary'\ndefine actor = Character(_('[x]'), color=bad())")]
    [InlineData("define x = 'Mary'\ndefine actor = Character(X)")]
    [InlineData("define x = 'Mary'\nif flag:\n    define actor = Character(x)")]
    [InlineData("init python:\n    x = 'Mary'\ndefine actor = Character(x)")]
    [InlineData("define x = '[hidden]'\ndefine actor = Character(x)")]
    public void UnsupportedExpressionsCannotSupplyStaticNames(string script) => Assert.Empty(Names(script));

    [Theory]
    [InlineData("define x = 'Mary'\ndefine actor = Character(x, callback=run)", "Mary")]
    [InlineData("default x = 'Joan'\ndefine actor = DynamicCharacter('x')", "Joan")]
    [InlineData("default x = 'Joan'\ndefine actor = Character('x',dynamic=True)", "Joan")]
    [InlineData("define x = 'Mary'\ndefault y = x\ndefine actor = Character('[y]')", "Mary")]
    [InlineData("define actor = Character(__('Watchman'),show_glow='#abc')", "Watchman")]
    [InlineData("define actor = Character('The Twins',what_transition=fade)", "The Twins")]
    public void StaticHintsFromDynamicNamesAndCustomStylesCanOnlyPopulateDisplay(string source,string expected)
    {
        var item = Assert.Single(Names(source));
        Assert.Equal(expected,item.Text);
        Assert.Equal("character-display",item.Context);
    }

    [Fact]
    public void DefaultAndCompositeLabelAreAdvisoryAndNeverMergeWithTrustedNames()
    {
        var names = Names("""
            default nick = "Joan"
            define t = Character(_("[nick] (thinking)"), dynamic=True, what_transition=fade)
            """);
        Assert.Equal(new[]{"Joan","Joan (thinking)"},names.Select(row => row.Text));
        Assert.All(names,row => Assert.Equal("character-display",row.Context));
    }

    [Theory]
    [InlineData("A")]
    [InlineData("Dr.Adams")]
    [InlineData("Lea/Helen")]
    [InlineData("Harbor_5_Watch")]
    [InlineData("??? (thinking)")]
    [InlineData("Young? Girl")]
    public void CharacterHandlesAndPairsAreDisplayLabelsOnly(string label)
    {
        var result = Assert.Single(Names($"define a = Character('{label}')"));
        Assert.Equal("character-display",result.Context);
        Assert.Equal(label,result.Text);
    }

    [Theory]
    [InlineData("Actors/sound.ogg")]
    [InlineData("Hero/Guest/Id")]
    [InlineData("Assets/Guest")]
    [InlineData("Game.Scene")]
    [InlineData("Hero_name")]
    [InlineData("Jill {color=#abc}Alice")]
    [InlineData("{color=#bad!}Kate{/color}")]
    [InlineData("{color=#ded}{image=icon}{/color}")]
    [InlineData("{color=#ded}Amy{p}{/color}")]
    [InlineData("{color=#ded}Amy{/color}{color=#eee}")]
    public void BroadIdentifierAndControlShortcutsStayOutOfTheCatalog(string label) =>
        Assert.Empty(Names($"define a = Character('{label}')"));

    [Fact]
    public void CompositeColorLabelPreservesItsKeyAndAllFourControls()
    {
        const string source = "Jill {color=#de1234}&{/color} {color=2244ee}Joy{/color}";
        var row = Assert.Single(Names($"define group = Character('{source}')"));
        Assert.Equal("character-display",row.Context);
        Assert.Equal(source,row.Text);
        var masked = RenPyTextProtector.Protect(row.Text,renPySyntax:true);
        Assert.Equal(4,masked.Tokens.Count);
        Assert.Equal(source,RenPyTextProtector.Restore(masked.Text,masked));
        var keys = masked.Tokens.Keys.ToArray();
        Assert.Null(RenPyTextProtector.Restore(masked.Text.Replace(keys[1],""),masked));
        var reversed = masked.Text.Replace(keys[0],"#TEMP#").Replace(keys[2],keys[0]).Replace("#TEMP#",keys[2]);
        Assert.Null(RenPyTextProtector.Restore(reversed,masked));
    }

    [Fact]
    public void OnlyDirectSelfNamedInitActorsCanSupplyAnAdvisoryName()
    {
        var rows = Names("""
            init python:
                Conductor = Character("Conductor",who_color="#eee")
                Alias = Character("Passenger")
                if option:
                    Runner = Character("Runner")
                Nested = Character("Nested",callback=run())
            """);
        var row = Assert.Single(rows);
        Assert.Equal("Conductor",row.Text);
        Assert.Equal("character-display",row.Context);
    }

    [Fact]
    public void QuotedPairsAreDirectionalDeduplicatedAndRequireTwoUnambiguousLiterals()
    {
        var scope = new RenPySourceReader.CharacterDefinitions();
        scope.QuotedPair("a"," and ","b","intro.rpy","line:3");
        scope.QuotedPair("a"," and ","b","intro.rpy","line:4");
        scope.QuotedPair("b"," and ","a","intro.rpy","line:5");
        scope.QuotedPair("a"," and ","c","intro.rpy","line:6");
        scope.QuotedPair("a"," and ","unknown","intro.rpy","line:7");
        scope.QuotedPair("a"," [other] ","b","intro.rpy","line:8");
        scope.Define("a","Rose","misc.rpy","line:1");
        scope.Define("b","Sage","misc.rpy","line:2",true);
        scope.Define("c","Violet","misc.rpy","line:3");
        scope.Define("c","Lily","misc.rpy","line:4");
        var names = new List<(string Text,string Node)>();
        scope.Resolve((_,_,_) => Assert.Fail(),default,(label,_,node) => names.Add((label,node)));
        Assert.Equal(new[]{("Rose and Sage","line:3"),("Sage and Rose","line:5")},names);
    }

    [Fact]
    public void OnlyTopLevelOrPlainInitBindingsBecomeTrustedSpeakers()
    {
        var rows = Names("""
            init -2:
                define guard = Character("Guard", who_xpos=35, window_top_padding=30)
                if flag:
                    define conditional = Character("Ignored")
            default captain = Character("Captain {image=badge}")
            define voice = Character("Agent #2", callback=audio_handler)
            define narrator = Character("Agent (thinking)", gender="unknown")
            label start:
                $ temp = Character("Station Master", color=('#ff0044'))
                define guest = Character("Visitor", who_drop_shadow=[(.5,.5)])
                $ other = Character(renpy.input("No anonymous input"))
            """);
        Assert.Equal(new[]{"Guard","Captain {image=badge}","Agent #2","Agent (thinking)","Station Master","Visitor"},
            rows.Select(row => row.Text));
        Assert.Equal("character",rows[0].Context);
        Assert.All(rows.Skip(1),row => Assert.Equal("character-display",row.Context));
        Assert.False(RenPySourceReader.TryReadCharacterExpression("Character('Guest', callback=custom)",default,out _));
        Assert.Equal("character-display",Assert.Single(Names("define a = Character('Guest', callback=custom)")).Context);
        Assert.Equal("character-display",Assert.Single(Names("default a = Character('Default')")).Context);
    }

    [Fact]
    public void CrossFileOrderAndArchiveAreIndependentAndTranslationOutputsAreExcluded()
    {
        var scope = new RenPySourceReader.CharacterDefinitions();
        var rows = new List<CatalogEntry>();
        void Read(string path, string code) =>
            GameTextCatalogScanner.ScanRenPyLines([code],path,"fixture",rows,default,characterScope:scope);
        Read("game/a.rpa!actors/cast.rpy","define hero = Character(hero_name)");
        Read("game/tl/foreign/names.rpy","define hero_name = 'Translated'");
        Read("game/z.rpy","define hero_name = _('Lucian')");
        var names = new List<(string Text,string Source,string Node)>();
        scope.Resolve((text,source,node) => names.Add((text,source,node)),default);
        Assert.Equal(("Lucian","game/a.rpa!actors/cast.rpy","line:1"),Assert.Single(names));
        Assert.Empty(Names("define hero = Character(hero_name)"));
    }

    // Data-only synthetic Define records. No script interpreter, loader or game.
    private static byte[] Graph(string variable,string expression,string store = "store",string? pyExprModule = null,
        string nodeType="Define")
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Text(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            writer.Write((byte)'X'); writer.Write(bytes.Length); writer.Write(bytes);
        }
        writer.Write(Encoding.ASCII.GetBytes($"](crenpy.ast\n{nodeType}\n)")); writer.Write((byte)0x81); writer.Write("}("u8);
        Text("varname"); Text(variable); Text("linenumber"); writer.Write("K\u0007"u8);
        Text("store"); Text(store); Text("operator"); Text("="); Text("index"); writer.Write((byte)'N');
        Text("code"); writer.Write("crenpy.ast\nPyCode\n)"u8); writer.Write((byte)0x81);
        writer.Write("K\u0001"u8);
        if (pyExprModule == null) Text(expression);
        else
        {
            writer.Write(Encoding.ASCII.GetBytes($"c{pyExprModule}\nPyExpr\n("));
            Text(expression); Text("game/station.rpy"); writer.Write("K\u0007K\u0003t"u8);
            writer.Write((byte)0x81);
            writer.Write("N}"u8); writer.Write((byte)0x86); writer.Write((byte)'b');
        }
        writer.Write((byte)0x86); writer.Write("bube."u8);
        return stream.ToArray();
    }

    [Theory]
    [InlineData("renpy.ast",true)]
    [InlineData("renpy.astsupport",true)]
    [InlineData("other",false)]
    public void NewObjPyExprOnlySuppliesInertConstructorTextFromKnownModules(string module,bool recognized)
    {
        var graph = Graph("guard","Character('Guard 2', color='#ffeecc')",pyExprModule:module);
        var result = RenPyCompiledDialogue.ReadVisible(graph,default,includeCharacters:true);
        if (recognized) Assert.Equal("Guard 2",Assert.Single(result).Text);
        else Assert.Empty(result);
        Assert.Empty(RenPyCompiledDialogue.Read(graph,default));
    }

    [Fact]
    public void CompiledCharacterNamespaceCanSupplyLiteralNamesWithoutLeakingBindings()
    {
        var graph = Graph("guard","Character('Guard')",store:"store.character");
        var row = Assert.Single(RenPyCompiledDialogue.ReadVisible(graph,default,includeCharacters:true));
        Assert.True(row.DisplayOnly);
        Assert.Equal("Guard",row.Text);
        var scope = new RenPySourceReader.CharacterDefinitions();
        RenPyCompiledDialogue.ReadVisible(Graph("role","'Private'","store.character"),default,includeCharacters:true,characterScope:scope);
        RenPyCompiledDialogue.ReadVisible(Graph("a","Character(role)"),default,includeCharacters:true,characterScope:scope);
        scope.Resolve((_,_,_) => Assert.Fail(),default,(_,_,_) => Assert.Fail());
    }

    [Fact]
    public void CompiledTitleNamespaceAndVariableMustExactlyMatchTheLabel()
    {
        const string expression = "Character(' Dr. Ray',color='#abc')";
        var row = Assert.Single(RenPyCompiledDialogue.ReadVisible(
            Graph("Ray",expression,store:"store.Dr"),default,includeCharacters:true));
        Assert.True(row.DisplayOnly);
        Assert.Equal("Dr. Ray",row.Text);
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(
            Graph("Jones",expression,store:"store.Dr"),default,includeCharacters:true));
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(
            Graph("Ray",expression,store:"store.other"),default,includeCharacters:true));
    }

    [Theory]
    [InlineData("if not hasattr(store, 'loaded'):\n    alias = 'Mabel'\n    unused = 'Not shown'",true)]
    [InlineData("if not hasattr(store, 'loaded'):\n    alias = 'Mabel'\n    notify()",false)]
    [InlineData("if not hasattr(store, 'loaded'):\n    alias = read_name()",false)]
    [InlineData("if not hasattr(lookup(), 'loaded'):\n    alias = 'Mabel'",false)]
    [InlineData("alias = 'Mabel'",false)]
    public void GuardedTableRequiresOnlyStringAssignmentsAndARealCharacterReference(string body,bool valid)
    {
        var scope = new RenPySourceReader.CharacterDefinitions();
        RenPyCompiledDialogue.ReadVisible(Graph("",body,nodeType:"Python"),default,
            includeCharacters:true,characterScope:scope);
        RenPyCompiledDialogue.ReadVisible(Graph("a","Character('[alias]')"),default,
            includeCharacters:true,characterScope:scope);
        var values = new List<string>();
        scope.Resolve((_,_,_) => Assert.Fail(),default,(label,_,_) => values.Add(label));
        if (valid) Assert.Equal("Mabel",Assert.Single(values));
        else Assert.Empty(values);
    }

    [Theory]
    [InlineData("Character(_('Daisy'),color=actor_color,what_color=actor_color,what_prefix='(',what_suffix=')')")]
    [InlineData("Character('Daisy',who_kerning=2.5,what_outlines=[(1,'#fff',-1,2),(4,'#aaa')])")]
    public void DialogueStyleDoesNotInvalidateAnOtherwiseStaticName(string expression)
    {
        Assert.Equal("Daisy",Assert.Single(Names("define d = "+expression)).Text);
        var result = RenPyCompiledDialogue.ReadVisible(Graph("d",expression),default,includeCharacters:true);
        Assert.Equal("Daisy",Assert.Single(result).Text);
    }

    [Fact]
    public void CompiledDeclarationsShareScopeOnlyAfterCompleteGraphValidation()
    {
        var scope = new RenPySourceReader.CharacterDefinitions();
        void Read(string source,byte[] bytes) =>
            RenPyCompiledDialogue.ReadVisible(bytes,default,includeCharacters:true,characterScope:scope,characterSource:source);
        Read("cast.rpyc",Graph("a","Character(nick, color='#ccc')"));
        Read("talk.rpyc",Graph("b","Character(_('[nick] speaking'))"));
        Read("untrusted.rpyc",Graph("nick","'Noah'","store.foreign"));
        Assert.Throws<InvalidDataException>(() => Read("incomplete.rpyc",Graph("nick","'Rejected'")[..^1]));
        Read("names.rpyc",Graph("nick","'Joan'"));
        var values = new List<(string Name,string Source,string Node)>();
        scope.Resolve((text,source,node) => values.Add((text,source,node)),default);
        Assert.Contains(("Joan","cast.rpyc","line:7"),values);
        Assert.Contains(("Joan speaking","talk.rpyc","line:7"),values);
        Assert.DoesNotContain(values,value => value.Name.Contains("Rejected",StringComparison.Ordinal));
    }
}
