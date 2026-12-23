using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ChapterQualityTests
{
    [Theory]
    [InlineData("I'm done with you...", "我和你没完……", "就到这里吧……")]
    [InlineData("I am done with you!", "我跟你还没完！", "就到这里吧！")]
    [InlineData("I owe you a tip.", "我得感谢你给的小费。", "我得给你小费。")]
    [InlineData("Guess we owe him that tip!", "看来我们得感谢他给的小费了！", "看来我们得给他小费！")]
    [InlineData("If I lose, you get a generous tip!", "如果我输了，你就得给丰厚小费！", "如果我输了，你就能拿到丰厚的小费！")]
    [InlineData("A big, juicy tip?", "又大又多汁的小费？", "丰厚的小费？")]
    [InlineData("I'll work double shifts.", "我会加倍工作。", "我会连上两班。")]
    [InlineData("I want to forget it ever happened.", "我想忘记它从未发生过。", "我想忘掉这件事。")]
    [InlineData("The fare is $7.50 today.", "今天车费是75美元。", "今天车费是7.50美元。")]
    [InlineData("A $1,200 fine!", "罚款$120！", "罚款$1,200！")]
    public void RepairsOnlyMatchedDraft(string source, string draft, string expected)
    {
        Assert.Equal(expected, ChapterQuality.Review(source, draft, "zh-CN"));
        Assert.Equal(expected, ChapterQuality.Review(source, expected, "zh-CN"));
        Assert.Equal(draft, ChapterQuality.Review(source, draft, "ja"));
    }

    [Theory]
    [InlineData("I will never forget it ever happened.", "我绝不会忘记它从未发生过。")]
    [InlineData("We owe her a tip for the tip.", "我们得感谢她给的小费。")]
    [InlineData("You get a tip.", "你就能拿到小费。")]
    [InlineData("I'm not done with you...", "我和你没完……")]
    [InlineData("I'm done with you and your excuses.", "我和你没完。")]
    [InlineData("I'm done with you.", "我受够你了。")]
    [InlineData("He gave me a juicy pear.", "他给了我多汁的梨。")]
    [InlineData("You owe me $30 for two.", "两份一共30美元。")]
    [InlineData("It's $30 or $31.", "31美元或30美元。")]
    [InlineData("You owe me $2 million.", "你欠我200万美元。")]
    [InlineData("Pay $10 for [name].", "为[name]支付了2美元。")]
    [InlineData("It's $1500!", "得花1,500美元！")]
    [InlineData("It was $10.", "价格是{size=35}1美元{/size}。")]
    [InlineData("It was $10.", "价格是1万元。")]
    [InlineData("I owe him a tip!", "我得给他小费！")]
    public void LeavesAmbiguousOrProtectedTextUntouched(string source, string draft) =>
        Assert.Equal(draft, ChapterQuality.Review(source, draft, "zh-CN"));

    [Fact]
    public void ReviewDoesNotPassRunawayProseOrRejectShortExclamations()
    {
        var broken = "这位艺术家" + string.Concat(Enumerable.Repeat("非常", 35)) + "出色。";
        Assert.True(TranslationCache.HasDefiniteDraftError("auto", "zh-CN", "dialogue",
            "She is a remarkable artist.", broken));
        Assert.False(TranslationCache.HasDefiniteDraftError("en", "zh-CN", "dialogue",
            "Look out for the falling rock!", new string('啊', 75)));
        Assert.False(TranslationCache.HasDefiniteDraftError("en", "zh-CN", "dialogue", "Boom!", broken));
    }

    [Fact]
    public void PreservesTraditionalScript() =>
        Assert.Equal("得連上兩班。", ChapterQuality.Review("Work a double shift.", "得加倍工作。", "zh-TW"));
}
