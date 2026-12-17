using System.Text.Json;
namespace EnCn.LiveTranslator.App.Tests;

public sealed class CaptionLookupTests
{
    private static CaptionLookup Create(Dictionary<string,string> entries)
    {
        return new(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new{
            format="TranslatorLAB-Captions-1",source="en",target="zh-CN",project="Demo",entries})));
    }

    [Fact]
    public void FullLinesWinAndUnmatchedTextStaysVisible()
    {
        var table=Create(new(){
            ["Open the gate"]="开门",["Open"]="打开",["Enter"]="进入",["Turn back"]="返回"});
        Assert.Equal("开门",table.Translate(" Open  the\ngate "));
        Assert.Equal("Unknown\n开门\n进入\n返回",table.Translate("Unknown\nOpen the\ngate\nEnter\nTurn back"));
        Assert.Equal("Doors are open.",table.Translate("Doors are open."));
        Assert.False(table.Exact("Open the gates",out _));
    }

    [Fact]
    public void AmbiguousLookalikesDoNotSelectTheWrongCaption()
    {
        var table=Create(new(){
            ["I will wait here"]="甲",["l will wait here"]="乙",["I can see the castle"]="丙"});
        Assert.Equal("| will wait here",table.Translate("| will wait here"));
        Assert.Equal("甲",table.Translate("I will wait here"));
        Assert.Equal("丙",table.Translate("| can see the castle"));
        Assert.False(table.Exact("| can see the castle",out _));
    }

    [Theory]
    [InlineData("","abc")]
    [InlineData("two  spaces","text")]
    [InlineData("Text","")]
    [InlineData("Text","bad\u001evalue")]
    public void InvalidDataRejected(string key,string value)=>
        Assert.Throws<InvalidDataException>(()=>Create(new(){{key,value}}));
}
