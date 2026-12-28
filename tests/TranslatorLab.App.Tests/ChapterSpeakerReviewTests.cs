using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ChapterSpeakerReviewTests
{
    [Theory]
    [InlineData("{i}He smiled...{/i}", "{i}他笑了...... ◊ 的表情{/i}", true)]
    [InlineData("{i}He smiled...{/i}", "{i}他笑了…… ◊{/i}", false)]
    [InlineData("{i}Diamond ring...{/i}", "{i}钻戒…… ◊ 的样式{/i}", false)]
    [InlineData("{i}We crossed the bridge.{/i}", "{i}我们过桥了。◊ 从外面回来了。{/i}", true)]
    [InlineData("{b}We crossed the bridge.{/b}", "{b}我们过桥了。◎ 没有离开。{/b}", true)]
    [InlineData("{u}We crossed the bridge.{/u}", "{u}我们过桥了。\uF0B7{/u}", true)]
    [InlineData("{i}We crossed the bridge.{/i}", "{i}我们过桥了。{/i}", false)]
    [InlineData("{i}Turn left at ◊.{/i}", "{i}在 ◊ 处左转。{/i}", false)]
    [InlineData("{i}Hit the target below.{/i}", "{i}击中下方目标 ◎。{/i}", false)]
    [InlineData("{i}Find the diamond on the map.{/i}", "{i}在地图上寻找 ◊。{/i}", false)]
    [InlineData("{i}We saw [player] crossing the bridge.{/i}", "{i}我们看到了[player]。◊{/i}", false)]
    [InlineData("We crossed the bridge.", "我们过桥了。◊", false)]
    public void RejectsUnexpectedSlotGlyphOnlyInStyledMachineStory(string source,string value,bool bad)
    {
        Assert.Equal(bad,TranslationCache.HasImitationSlot(source,value));
        Assert.Equal(bad,TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",source,value));
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","zh-CN","ui",source,value));
    }

    [Theory]
    [InlineData("Did you get the map?", "拿到了吗？——当然了！——不行！——好啊！", true)]
    [InlineData("Did you get the map?", "拿到⦊了！——好啊！", true)]
    [InlineData("Did you get the map?", "好的⦊，行⦉。", true)]
    [InlineData("Did you get the map?", "拿到地图了吗？——我想想！——有了！", false)]
    [InlineData("Here ⦊ and there.", "这里⦊——那里。", false)]
    [InlineData("One -- two -- three!", "拿到了吗？——当然了！——不行！——好啊！", false)]
    [InlineData("Hi? Fine! Yes! Really?", "拿到了吗？——当然了！——不行！——好啊！", false)]
    public void ChecksExtraDialogueTurnsOnlyForMachineStory(string source,string value,bool rejected)
    {
        Assert.Equal(rejected,TranslationCache.HasSplicedDialogue(source,value));
        Assert.Equal(rejected,TranslationCache.HasDefiniteDraftError("en","zh-CN","dialogue",source,value));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","ui",source,value));
    }

    [Theory]
    [InlineData("I fixed it.", "我修好了。（注：原文末尾出现重复字符）", true)]
    [InlineData("I fixed it.", "修好了。註：原文有誤。", true)]
    [InlineData("Check my notes.", "注：原文末尾出现重复字符。", false)]
    [InlineData("Read the original.", "注：原文末尾出现重复字符。", false)]
    [InlineData("Check the transcript.", "注：原文有误。", false)]
    [InlineData("I fixed it.", "修好了。注：工具还给你。", false)]
    [InlineData("Go home.", "翻译结果：回家。", true)]
    [InlineData("Go home.", "回家吧。翻译结果如下：", true)]
    [InlineData("We saw [npc] and [friend] in town.", "我们在城里看到[npc]翻译结果[friend]。", true)]
    [InlineData("Keep IDs and tokens.", "保留编号和占位符。", false)]
    [InlineData("Use a place-holder here.", "此处填入占位符。", false)]
    [InlineData("Use a slot here.", "此处填入占位符。", false)]
    [InlineData("We are going home.", "我们回家吧。 翻译结果", true)]
    [InlineData("We are going home.", "我们回家吧。 翻译结果：", true)]
    [InlineData("We went home with [npc].", "我们回家了。（此处为占位符[npc]）", true)]
    [InlineData("It is only a placeholder.", "空着就好。此处为占位符。", false)]
    [InlineData("I called [name] earlier.", "我打过电话了。 翻译结果[name]", true)]
    [InlineData("We walked {i}together{/i}.", "我们{i}一起走。 翻譯結果{/i}", true)]
    [InlineData("I'll be back.", "保留编号和占位符。简体中文翻译结果如下：我会回来。", true)]
    [InlineData("Read the translation.", "仔细阅读。 翻译结果", false)]
    [InlineData("Could you check the language?", "看一下。 翻譯結果[name]", false)]
    [InlineData("What happened next?", "翻译结果会显示在下面。", false)]
    [InlineData("Do you want to see this?", "看看。 翻译结果不准确。", false)]
    public void RejectsInsertedModelHeadingsInMachineDialogue(string source,string result,bool rejected)
    {
        Assert.Equal(rejected,TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",source,result));
        foreach (string kind in new[] { "text", "ui", "menu", "script", "description", "other" })
            Assert.Equal(rejected,TranslationCache.HasDefiniteDraftError("auto","zh-CN",kind,source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","zh-CN","metadata",source,result));
    }

    [Theory]
    [InlineData("[npc] said she wanted to talk.", "[npc] 她说她想谈谈。", "[npc]说她想谈谈。", "zh-CN")]
    [InlineData("[one] can wait. [two] said he knows.", "[one]可以等。[two] 他說他知道。", "[one]可以等。[two]說他知道。", "zh-TW")]
    [InlineData("[npc] said 'Wait.'", "[npc]  他说“等一下。”", "[npc]说“等一下。”", "zh-CN")]
    public void RemovesOnlyTheExtraSubject(string source, string value, string expected, string target)
    {
        Assert.True(TranslationCache.HasDefiniteDraftError("auto",target,"dialogue",source,value));
        var result = ChapterQuality.ReviewSpeaker(source,value,target);
        Assert.Equal(expected,result);
        Assert.True(RenPyTextProtector.HasSameRenPyControls(source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("auto",target,"dialogue",source,result));
        Assert.Equal(expected,ChapterQuality.ReviewSpeaker(source,expected,target));
    }

    [Theory]
    [InlineData("[npc], she said hello.", "[npc] 她说你好。")]
    [InlineData("[npc] said hello.", "[npc]，她说你好。")]
    [InlineData("[npc] said hello.", "[npc] 她们说你好。")]
    [InlineData("[npc] said hello.", "[other] 她说你好。")]
    [InlineData("[npc] said hello.", "[NPC] 她说你好。")]
    [InlineData("[npc] said hello.", "[npc] “她说你好。”")]
    [InlineData("[npc] said hello.", "[npc]说她打了招呼。")]
    [InlineData("[npc] said hello to [npc].", "[npc] 她说你好。")]
    [InlineData("[npc] said hello.", "[npc] 她说你好。[npc]走了。")]
    [InlineData("[npc] walked away.", "[npc] 她说你好。")]
    [InlineData("[npc.name] said hello.", "[npc.name] 她说你好。")]
    public void LeavesAmbiguityToOrdinaryValidation(string source, string value)
    {
        Assert.Equal(value,ChapterQuality.ReviewSpeaker(source,value,"zh-CN"));
        Assert.Equal(value,ChapterQuality.ReviewSpeaker("[npc] said hello.",value,"ja"));
    }
}
