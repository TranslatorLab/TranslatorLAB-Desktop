using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledScreenExpressionTests
{
    // Minimal inert protocol-2 graph. No engine types, pickle loader or script runtime.
    private static byte[] Screen(string widget, string expression,
        string module = "renpy.ast", string? action = null, string actionModule = "renpy.ast",
        bool reduceLabel = false, bool reduceAction = false, string labelType = "PyExpr")
    {
        using var data = new MemoryStream();
        using var output = new BinaryWriter(data);
        void Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            output.Write((byte)'X');
            output.Write(bytes.Length);
            output.Write(bytes);
        }
        void Symbol(string owner, string name) =>
            output.Write(Encoding.ASCII.GetBytes($"c{owner}\n{name}\n"));
        void Expr(string value, string owner, string type, bool reduce)
        {
            Symbol(owner,type);
            output.Write((byte)'(');
            Text(value);
            Text("game/statistics.rpy");
            output.Write("K\u0017K\u0003t"u8);
            if (reduce) output.Write((byte)'R');
            else
            {
                output.Write((byte)0x81);
                output.Write("N}"u8);
                output.Write((byte)0x86);
                output.Write((byte)'b');
            }
        }
        output.Write(new byte[]{0x80,2});
        Symbol("renpy.sl2.slast","SLDisplayable");
        output.Write((byte)')');
        output.Write((byte)0x81);
        output.Write("}("u8);
        Text("displayable");
        Symbol(widget == "Text" ? "renpy.text.text" : "renpy.ui",widget);
        Text("location");
        Text("game/statistics.rpy");
        output.Write("K\u0017"u8);
        output.Write((byte)0x86);
        Text("positional");
        output.Write((byte)']');
        Expr(expression,module,labelType,reduceLabel);
        output.Write((byte)'a');
        if (action != null)
        {
            Text("keyword");
            output.Write((byte)']');
            Text("action");
            Expr(action,actionModule,"PyExpr",reduceAction);
            output.Write((byte)0x86);
            output.Write((byte)'a');
        }
        output.Write("ub."u8);
        return data.ToArray();
    }

    [Theory]
    [InlineData("_text","renpy.ast","ui")]
    [InlineData("_label","renpy.python","ui")]
    [InlineData("Text","renpy.astsupport","ui")]
    [InlineData("_textbutton","renpy.ast","menu")]
    public void RecognizesNewObjectInBothReadersWithoutEnablingCharacterCollection(
        string widget,string module,string kind)
    {
        const string text = "Health: [player_hp]";
        var graph = Screen(widget,$"_('{text}')",module);
        foreach (var enabled in new[]{false,true})
        {
            var result = Assert.Single(RenPyCompiledDialogue.ReadVisible(graph,default,includeCharacters:enabled));
            Assert.Equal((kind,text,23),(result.Kind,result.Text,result.Line));
        }
        Assert.Equal(text,Assert.Single(RenPyCompiledDialogue.Read(graph,default)));
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public void MixedLabelAndActionSerializationNeverOffersNativeLanguageButtons(bool reduceLabel,bool reduceAction)
    {
        var graph = Screen("_textbutton","'Deutsch'",action:"[Hide('settings'), Language ('de')]",
            actionModule:"renpy.astsupport",reduceLabel:reduceLabel,reduceAction:reduceAction);
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(graph,default,includeCharacters:true));
        Assert.Empty(RenPyCompiledDialogue.Read(graph,default));
    }

    [Theory]
    [InlineData("Language(None)",false)]
    [InlineData("Language(\n'fr'\n)",false)]
    [InlineData("Jump('Language(')",true)]
    [InlineData("ChooseLanguage('de')",true)]
    [InlineData("Show('settings')",true)]
    public void NewObjectActionUsesThePlainReaderLanguageRules(string action,bool visible)
    {
        var graph = Screen("_textbutton","'Continue'",action:action);
        var rows = RenPyCompiledDialogue.ReadVisible(graph,default);
        if (visible) Assert.Equal("Continue",Assert.Single(rows).Text);
        else Assert.Empty(rows);
    }

    [Fact]
    public void ForeignModulesOtherTypesOpaqueActionsAndPartialGraphsAreNotTrusted()
    {
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(Screen("_text","'Score'","other"),default));
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(Screen("_text","'Score'",labelType:"Other"),default));
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(Screen("_text","build_label('Score')"),default));
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(
            Screen("_textbutton","'Continue'",action:"Show('settings')",actionModule:"other"),default));
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(
            Screen("_textbutton","'Continue'",action:new string(' ',16385)+"Language(None)"),default));
        var graph = Screen("_text","'Score'")[..^1];
        Assert.Throws<InvalidDataException>(() => RenPyCompiledDialogue.ReadVisible(graph,default));
    }
}
