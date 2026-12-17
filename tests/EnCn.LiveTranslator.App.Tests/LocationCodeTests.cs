namespace EnCn.LiveTranslator.App.Tests;

public sealed class LocationCodeTests
{
    [Theory]
    [InlineData("We walked along road I.","en","We walked along road QX71.","沿着QX71路走。","沿着I路走。")]
    [InlineData("Turn at Gate A!","auto","Turn at Gate QX71!","在qx71门转弯！","在A门转弯！")]
    [InlineData("From gate A to sector B.","en","From gate QX71 to sector QX72.","QX72区在QX71门后。","B区在A门后。")]
    [InlineData("Take route J","en","Take route QX71","QX71号路线","J号路线")]
    public void PreservesLetterAndTranslatedWordOrder(string text,string source,string masked,string reply,string expected)
    {
        var codes=Assert.IsType<LocationCodes>(LocationCodes.Create(text,source));
        Assert.Equal(masked,codes.Masked);
        Assert.Equal(expected,codes.Restore(reply));
        Assert.True(codes.PreservedIn(expected));
        Assert.False(codes.PreservedIn("沿这条路。"));
    }

    [Theory]
    [InlineData("The road I took was empty.")]
    [InlineData("This is the room I love.")]
    [InlineData("The hall A visitor entered was quiet.")]
    [InlineData("A gate with no sign.")]
    [InlineData("Go to gate A1.")]
    [InlineData("Road IV")]
    [InlineData("Broad I.")]
    [InlineData("Enter gate A-12.")]
    [InlineData("Room i.")]
    [InlineData("From QX71 to room A.")]
    [InlineData("Gate A is open.")]
    public void LeaveAmbiguousOrCompoundLabelsAlone(string text)
    {
        Assert.Null(LocationCodes.Create(text,"en"));
        Assert.Null(LocationCodes.Create("Read gate A.","fr"));
    }

    [Theory]
    [InlineData("只有QX71")]
    [InlineData("QX71门和QX71区")]
    [InlineData("QX71门和QX720区")]
    [InlineData("QX71门和QX72区，还有QX73")]
    [InlineData("AQX71门和QX72区")]
    public void BadTokensCannotEnterTheCache(string text)
    {
        var codes=LocationCodes.Create("Gate A to sector B.","en")!;
        Assert.Null(codes.Restore(text));
        var retry=OfflineTextPlan.Create([codes.Fallback],useGamePrompt:true,sourceLanguage:"en",targetLanguage:"zh-CN");
        Assert.Equal(new[]{"Gate","to sector"},retry.Texts);
        var reply=retry.Restore(["大门","前往区域"]);
        Assert.Equal("大门 A 前往区域 B.",codes.RestoreFallback(reply[codes.Fallback.Id]));
    }

    [Fact]
    public void OldPackNeedsAllLabelsAndWholeWords()
    {
        var codes=LocationCodes.Create("Room I, then road I.","auto")!;
        Assert.False(codes.PreservedIn("出口I。"));
        Assert.False(codes.PreservedIn("I房间和I27号路"));
        Assert.False(codes.PreservedIn("I房间和III号路"));
        Assert.True(codes.PreservedIn("I房间和I号路"));
    }
}
