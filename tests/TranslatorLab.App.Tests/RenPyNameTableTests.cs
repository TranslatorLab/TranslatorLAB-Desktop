namespace TranslatorLab.App.Tests;

public sealed class RenPyNameTableTests
{
    private const string LocaleTable = """
        LABELS = {
            "english": {"guide": "navigator", "host": "presenter"},
            "other": {"guide": "guide"},
        }
        """;

    private const string Lookup = """
        def read_label(key):
            if current_language() in LABELS:
                local = current_language()
            else:
                local = "english"
            return LABELS[local][key]

        def guide():
            return read_label("guide")
        """;

    private const string RoleTypes = """
        NAMES = {
            "helper": _("assistant{#support}"),
            "second": _("observer{#role}"),
        }
        class DefaultRole(object):
            def __init__(self, which):
                self.saved = which

            def __str__(self):
                return __(NAMES[self.saved]).split("{#", 1)[0]
        class CustomRole(str):
            pass
        def ask_role(which, prompt):
            value = renpy.input(prompt).strip()
            return CustomRole(value) if value else DefaultRole(which)
        """;

    private const string RoleCall = """speaker = ask_role("helper", _("Please enter a title"))""";

    private static string[] Names(string template,params string[] blocks)
    {
        var scope = new RenPySourceReader.CharacterDefinitions();
        scope.UseTemplate(template,"dialogue.rpy","line:3");
        foreach (var block in blocks)
            scope.InspectNameTable(block,"definitions.rpy","line:5");
        scope.ResolveNameTables(default);
        var names = new List<string>();
        scope.Resolve((_,_,_)=>Assert.Fail("A table fallback must never be an authoritative speaker."),default,
            (text,_,_)=>names.Add(text));
        return names.ToArray();
    }

    [Fact]
    public void LiteralWrapperAndLocaleIndexPublishOnlyTheUsedFallback()
    {
        var names=Names("[guide()!c] Wilson",Lookup,LocaleTable);
        Assert.Equal(new[]{"navigator","Navigator Wilson"},names);
        Assert.Empty(Names("[unused()]",LocaleTable,Lookup));
        Assert.Empty(Names("[guide]",LocaleTable,Lookup));
    }

    [Fact]
    public void DirectAssignmentUsesTheRoleKeyAndRequiresARealFormattingPath()
    {
        Assert.Equal("assistant",Assert.Single(Names("[speaker]",RoleCall,RoleTypes)));
        Assert.Empty(Names("[helper]",RoleCall,RoleTypes));
        Assert.Empty(Names("[speaker]",RoleTypes));
        Assert.Empty(Names("[speaker]",RoleCall));
        Assert.Empty(Names("[speaker]",RoleCall,"# " + RoleTypes.Replace("\n","\n# ")));
    }

    [Theory]
    [InlineData("current_language() in LABELS", "other() in LABELS")]
    [InlineData("local = current_language()", "local = evaluate()")]
    [InlineData("return LABELS[local][key]", "return LABELS[local][wrong]")]
    [InlineData("return LABELS[local][key]", "return LABELS[key][local]")]
    [InlineData("return read_label(\"guide\")", "return read_label(dynamic())")]
    [InlineData("return read_label(\"guide\")", "return other(\"guide\")")]
    [InlineData("def guide():", "def guide(x):")]
    [InlineData("def guide():", "@replace\ndef guide():")]
    [InlineData("def guide():", "def guide():\n    run()")]
    public void RejectsBrokenOrExecutableLookupPaths(string original,string replacement)
    {
        Assert.Empty(Names("[guide()]",LocaleTable,Lookup.Replace(original,replacement)));
    }

    [Theory]
    [InlineData("navigator", "navigator[slot]")]
    [InlineData("\"navigator\"", "fetch(\"navigator\")")]
    [InlineData("\"navigator\"", "\"navigator\" + \"s\"")]
    [InlineData("\"host\"", "\"guide\"")]
    [InlineData("LABELS =", "other =")]
    [InlineData("LABELS =", "LABELS = import_table() or")]
    public void NoEvaluationOrAmbiguousDictionaryKeys(string original,string replacement)
    {
        Assert.Empty(Names("[guide()]",Lookup,LocaleTable.Replace(original,replacement)));
    }

    [Theory]
    [InlineData("self.saved = which","self.saved = elsewhere")]
    [InlineData("self.saved]", "self.other]")]
    [InlineData("NAMES[self.saved]", "OTHER[self.saved]")]
    [InlineData("split(\"{#\", 1)", "split(\"#\", 1)")]
    [InlineData("return CustomRole(value)", "return arbitrary(value)")]
    [InlineData("else DefaultRole(which)", "else DefaultRole(prompt)")]
    [InlineData("else DefaultRole(which)", "else DefaultRole(get_key())")]
    [InlineData("if value else", "if check else")]
    [InlineData("renpy.input(prompt)", "custom_input(prompt)")]
    [InlineData("assistant{#support}", "assistant{p}")]
    [InlineData("assistant{#support}", "assistant[variable]")]
    public void PartialClassOrMismatchedBindingIsInsufficient(string original,string replacement)
    {
        Assert.Empty(Names("[speaker]",RoleTypes.Replace(original,replacement),RoleCall));
    }

    [Fact]
    public void ConflictsUnknownArgumentsAndIncompleteExpressionsAreRejected()
    {
        Assert.Empty(Names("[guide()]",Lookup,LocaleTable,LocaleTable.Replace("navigator","pilot")));
        Assert.Empty(Names("[speaker]",RoleTypes,RoleCall,RoleCall.Replace("helper","second")));
        Assert.Empty(Names("[speaker]",RoleTypes,RoleCall.Replace("\"helper\"","choice()")));
        Assert.Empty(Names("[speaker]",RoleTypes,RoleCall+" or choose()"));
        Assert.Empty(Names("[speaker]",RoleTypes,RoleCall.Replace("Please enter a title","navigator")+"; run()"));
        Assert.Empty(Names("[speaker]",RoleTypes,new string(' ',262145)+RoleCall));
    }

    [Fact]
    public void TableCollectionAndResolutionObserveCancellation()
    {
        var scope=new RenPySourceReader.CharacterDefinitions();
        var aborted=new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(()=>scope.InspectNameTable(RoleTypes,"fixture","line:2",aborted));
        Assert.Throws<OperationCanceledException>(()=>scope.ResolveNameTables(aborted));
    }
}
