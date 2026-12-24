using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledCharacterTests
{
    // Small inert AST records, built directly without importing Ren'Py or Python.
    private static byte[] Graph(string expression, string variable="a", string store="store",
        string op="=", byte index=(byte)'N', string module="renpy.ast", int count=1)
    {
        using var data=new MemoryStream();
        using var w=new BinaryWriter(data);
        void Text(string value)
        {
            var bytes=Encoding.UTF8.GetBytes(value);
            w.Write((byte)'X'); w.Write(bytes.Length); w.Write(bytes);
        }
        w.Write("]("u8);
        for(int i=0;i<count;i++)
        {
            w.Write("crenpy.ast\nDefine\n)"u8); w.Write((byte)0x81); w.Write("}("u8);
            Text("varname"); Text(variable+i);
            Text("linenumber"); w.Write((byte)'K'); w.Write((byte)(12+i));
            Text("store"); Text(store);
            Text("operator"); Text(op);
            Text("index"); w.Write(index);
            Text("code"); w.Write(Encoding.ASCII.GetBytes($"c{module}\nPyCode\n)")); w.Write((byte)0x81);
            w.Write("K\u0001"u8); Text(expression); w.Write((byte)0x86); w.Write("bub"u8);
        }
        w.Write("e."u8);
        return data.ToArray();
    }

    [Fact]
    public void NamesAreOptInAndIndependentOfChatDefinitionLimit()
    {
        var data=Graph("Character(_('Alice'), color='#ffaa00')",count:3);
        Assert.Empty(RenPyCompiledDialogue.Read(data,default));
        var rows=RenPyCompiledDialogue.ReadVisible(data,default,includeCharacters:true);
        Assert.Equal(new[]{12,13,14},rows.Select(r=>r.Line));
        Assert.All(rows,r=>
        {
            Assert.Equal("name",r.Kind);
            Assert.Equal("Alice",r.Text);
            Assert.Equal(0,r.StoryChapter);
        });
        Assert.Throws<InvalidDataException>(()=>
            RenPyCompiledDialogue.ReadVisible(data[..^1],default,includeCharacters:true));
    }

    [Theory]
    [InlineData("Character('Alice', dynamic=True)")]
    [InlineData("Character('[player]')")]
    [InlineData("Character('Alice') if flag else Character('Bob')")]
    [InlineData("Character('Alice')", "profile.user")]
    [InlineData("Character('Alice')", "a", "store.other")]
    [InlineData("Character('Alice')", "a", "store", "+=")]
    public void OnlyPlainStaticDefinitionsQualify(string expression, string variable="a",
        string store="store", string op="=") =>
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(Graph(expression,variable,store,op),
            default,includeCharacters:true));

    [Fact]
    public void UnsupportedIndexAndUntrustedCodeTypeCannotSupplyNames()
    {
        const string expression="Character('Alice')";
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(Graph(expression,index:0x89),default,includeCharacters:true));
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(Graph(expression,module:"other"),default,includeCharacters:true));
    }
}
