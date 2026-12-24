using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ChapterSlotTemplateTests
{
    private static ProtectedText Protect(string source) =>
        RenPyTextProtector.Protect(source, renPySyntax: true);

    private static ChapterSlotTemplate Template(string source) =>
        Assert.IsType<ChapterSlotTemplate>(ChapterSlotTemplate.Create(Protect(source)));

    [Fact]
    public void SameLiteralSentenceUsesTheTargetsOriginalVariable()
    {
        var from = Template("Hello [alice].");
        var to = Template("Hello [bob].");
        Assert.Equal(from.Key, to.Key);
        Assert.Equal("Draft: [bob]!", from.Bind("Draft: [alice]!", to));
        Assert.Equal("Draft: [alice]!", to.Bind("Draft: [bob]!", from));
    }

    [Theory]
    [InlineData("hello [bob].")]
    [InlineData("Hello [bob]!")]
    [InlineData("Hello  [bob].")]
    [InlineData("Hello [bob]. ")]
    [InlineData("Hello again [bob].")]
    [InlineData("Hello [bob] again.")]
    [InlineData("Hello [bob] and [eve].")]
    public void EveryLiteralAndSlotBoundaryIsSignificant(string other)
    {
        var from = Template("Hello [alice].");
        var to = Template(other);
        Assert.NotEqual(from.Key, to.Key);
        Assert.Null(from.Bind("Draft [alice].", to));
    }

    [Fact]
    public void RepeatedIdentityIsCaseSensitiveAndReplacementsCannotCascade()
    {
        var from = Template("[pilot] called [co_pilot] and [pilot].");
        var to = Template("[co_pilot] called [pilot] and [co_pilot].");
        const string draft = "Draft [pilot], [co_pilot], [pilot].";
        Assert.Equal("Draft [co_pilot], [pilot], [co_pilot].", from.Bind(draft, to));
        foreach (var other in new[] { "[x] called [x] and [y].", "[x] called [y] and [z].",
                                      "[x] called [y] and [X].", "[x] called [y] and [y]." })
            Assert.Null(from.Bind(draft, Template(other)));
    }

    [Fact]
    public void FormattingAloneCanVaryButMustPreserveItsKindAndNesting()
    {
        var from = Template("{color=#ABC}{size=24}Sample text{/size}{/color}");
        var to = Template("{color=#10a0FF}{size=+4}Sample text{/size}{/color}");
        const string draft = "{color=#ABC}{size=24}Draft{/size}{/color}";
        Assert.Equal("{color=#10a0FF}{size=+4}Draft{/size}{/color}", from.Bind(draft, to));
        Assert.Null(from.Bind(draft, Template("{size=24}{color=#ABC}Sample text{/color}{/size}")));
        Assert.Null(from.Bind("{color=#DEF}{size=24}Draft{/size}{/color}", to));
        Assert.Null(from.Bind("{color=#ABC}{size=24}Draft{/color}{/size}", to));
    }

    [Fact]
    public void OrderedTokensIncludeBothFormattingAndVariables()
    {
        var from = Template("Welcome {color=#FFAABB}[guest]{/color}.");
        var to = Template("Welcome {color=#334455}[host]{/color}.");
        var result = from.Bind("Draft{color=#FFAABB}[guest]{/color}!", to);
        Assert.Equal("Draft{color=#334455}[host]{/color}!", result);
        Assert.True(RenPyTextProtector.HasSameRenPyControls("Welcome {color=#334455}[host]{/color}.", result!));
        Assert.Null(from.Bind("Draft [guest]{color=#FFAABB}x{/color}!", to));
        Assert.Null(from.Bind("Draft {color=#FFAABB}x{/color}[guest]!", to));
    }

    [Theory]
    [InlineData("Draft [guest] only.")]
    [InlineData("Draft [host] before [guest].")]
    [InlineData("Draft [guest] and [host] and [host].")]
    [InlineData("Draft [guest] and [other].")]
    [InlineData("Draft [Guest] and [host].")]
    [InlineData("Draft [[guest] and [host].")]
    [InlineData("Draft [[other] [guest] and [host].")]
    [InlineData("Draft [guest.name] and [host].")]
    [InlineData("Draft [guest] and [host]{w}.")]
    [InlineData("Draft [guest] and [host] [")]
    [InlineData("Draft [guest] and [host] ［V001］")]
    [InlineData("Draft [guest] and [host] 【V001】")]
    [InlineData("Draft [guest] and [host] __RPT_0002__")]
    [InlineData("Draft [guest]\n[host]")]
    [InlineData("[guest] [host]!")]
    public void UnsafeRestoredDraftCannotSupplyAnotherRow(string draft)
    {
        var from = Template("[guest] called [host].");
        var to = Template("[pilot] called [friend].");
        Assert.Null(from.Bind(draft, to));
    }

    [Theory]
    [InlineData("Static only.")]
    [InlineData("[guest]!")]
    [InlineData("Hi [guest].")]
    [InlineData("{color=#fff}...{/color}")]
    [InlineData("Hello [0].")]
    [InlineData("Hello [V001].")]
    [InlineData("Hello [slot_2].")]
    [InlineData("Hello [stats.level].")]
    [InlineData("Hello [guest!t].")]
    [InlineData("Hello [who:04d].")]
    [InlineData("Hello [people[index]].")]
    [InlineData("Hello [guest if ok else host].")]
    [InlineData("Hello [func()].")]
    [InlineData("Hello [lambda].")]
    [InlineData("Hello [__name__].")]
    [InlineData("Hello [is_enabled].")]
    [InlineData("Hello [item_count].")]
    [InlineData("Hello [guest] {if flag}extra{/if}.")]
    [InlineData("Hello [guest]{w=1}.")]
    [InlineData("Hello [guest] {#context}.")]
    [InlineData("Hello {color=[shade]}[guest]{/color}.")]
    [InlineData("Hello {color=#xyz}world{/color}.")]
    [InlineData("Hello {size=large}world{/size}.")]
    [InlineData("Hello {size=12}world.")]
    [InlineData("Hello {size=12}world{/color}.")]
    [InlineData("Hello {/size}world.")]
    [InlineData("Hello [guest] %s.")]
    [InlineData("Hello [guest] <b>world</b>.")]
    [InlineData("Hello [[guest] [host].")]
    [InlineData("Hello [guest] __RPT_0000__.")]
    [InlineData("Hello [guest]\nnext.")]
    [InlineData("flag[guest]value")]
    [InlineData("return [guest]")]
    public void UnknownOrExecutableSyntaxDoesNotBecomeAReusableTemplate(string source) =>
        Assert.Null(ChapterSlotTemplate.Create(Protect(source)));

    [Fact]
    public void RequiresRealRenPyProtectionAndAnIntactOrderedMap()
    {
        const string source = "Hello [guest] and [host].";
        Assert.Null(ChapterSlotTemplate.Create(RenPyTextProtector.Protect(source)));
        Assert.Null(ChapterSlotTemplate.Create(RenPyTextProtector.Protect(source, rpgMakerSyntax: true)));
        var original = Protect(source);
        Assert.Null(ChapterSlotTemplate.Create(original with { Text = "Hello __RPT_0001__ and __RPT_0000__." }));
        Assert.Null(ChapterSlotTemplate.Create(original with { Text = "Hello __RPT_0000__ and __RPT_0000__." }));
    }
}
