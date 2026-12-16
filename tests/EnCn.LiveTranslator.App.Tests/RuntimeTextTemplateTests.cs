using EnCn.LiveTranslator.Shared;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RuntimeTextTemplateTests
{
    [Fact]
    public void WitchingHourMissedDialogueKeepsItsOriginalRenPySourceIdentity()
    {
        const string source = "It could be. But if you mention this to the Queen please don't tell her what transpired there with [w2]. Because then she might be curious of other things.";
        Assert.False(RuntimeTextTemplate.TryCreate(source, out var template));
        Assert.Equal(string.Empty, template);

        Assert.True(RuntimeTextTemplate.TryCreate(source + " 42", out template));
        Assert.Equal(source + " {0}", template);
        Assert.True(RuntimeTextTemplate.TryMatch(template, source + " 73", out var captures));
        Assert.Equal(["73"], captures);
    }

    [Theory]
    [InlineData("[mapping['{0}']] score 2", "[mapping['{{0}}']] score {0}")]
    [InlineData("[mapping[\"{0}\"]] score 2", "[mapping[\"{{0}}\"]] score {0}")]
    [InlineData("[mapping['{4095}']] score 2", "[mapping['{{4095}}']] score {0}")]
    [InlineData("[mapping['''{7}''']] score 2", "[mapping['''{{7}}''']] score {0}")]
    [InlineData("[mapping[\"\"\"{7}\"\"\"]] score 2", "[mapping[\"\"\"{{7}}\"\"\"]] score {0}")]
    public void BracesInsideRenPyInterpolationAreLiteralAndDoNotConsumePlaceholderIndices(string source, string expected)
    {
        Assert.True(RuntimeTextTemplate.TryCreate(source, out var template));
        Assert.Equal(expected, template);
        Assert.True(RuntimeTextTemplate.TryMatch(template, source, out var captures));
        Assert.Equal(["2"], captures);
        Assert.True(RuntimeTextTemplate.TryApply(template, template, source, out var rendered));
        Assert.Equal(source, rendered);
        Assert.False(RuntimeTextTemplate.TryCreate(template, out var repeated));
        Assert.Equal(string.Empty, repeated);
    }

    [Fact]
    public void BracesInRenPyInterpolationDoNotDisruptExistingOuterPlaceholderNumbering()
    {
        const string source = "[mapping['{7}']] score {0}: 2";
        const string expected = "[mapping['{{7}}']] score {0}: {1}";
        Assert.True(RuntimeTextTemplate.TryCreate(source, out var template));
        Assert.Equal(expected, template);
        Assert.True(RuntimeTextTemplate.TryMatch(template, "[mapping['{7}']] score 42: 73", out var captures));
        Assert.Equal(["42", "73"], captures);
        Assert.True(RuntimeTextTemplate.TryRender("[mapping['{{7}}']] 得分 {0}：{1}", captures, out var rendered));
        Assert.Equal("[mapping['{7}']] 得分 42：73", rendered);
    }

    [Theory]
    [InlineData("[mapping['{0}']]")]
    [InlineData("[mapping['{4095}']]")]
    [InlineData("[mapping['''{7}''']]")]
    public void PureRenPyInterpolationWithQuotedBracesDoesNotCreateNumericTemplates(string source)
    {
        Assert.False(RuntimeTextTemplate.TryCreate(source, out var template));
        Assert.Equal(string.Empty, template);
    }

    [Theory]
    [InlineData("[w2]")]
    [InlineData("[items[2]]")]
    [InlineData("[items['slot2]']]")]
    [InlineData("[items[\"slot2]\\\"\"]]")]
    [InlineData("[w2!q]")]
    [InlineData("[w2:02d]")]
    [InlineData("[w2!q:08]")]
    [InlineData("[w2:08!q]")]
    [InlineData("[w2 != 2]")]
    [InlineData("[get2(']3')]")]
    [InlineData("[get2('''slot2]''')]")]
    [InlineData("[(items[2])]")]
    public void RenPyInterpolationDigitsAloneDoNotCreateNumericTemplates(string source)
    {
        Assert.False(RuntimeTextTemplate.TryCreate(source, out var template));
        Assert.Equal(string.Empty, template);
    }

    [Theory]
    [InlineData("[w2] has 42 points", "[w2] has {0} points")]
    [InlineData("[items[2]!q:02] has 42 points", "[items[2]!q:02] has {0} points")]
    [InlineData("[items['slot2]']] has 42 points", "[items['slot2]']] has {0} points")]
    [InlineData("[get2(\"\"\"slot2]\"\"\")] has 42 points", "[get2(\"\"\"slot2]\"\"\")] has {0} points")]
    [InlineData("[w2:'02] has 42 points", "[w2:'02] has {0} points")]
    public void RenPyInterpolationRemainsLiteralWhileVisibleNumbersAreTemplated(string source, string expected)
    {
        Assert.True(RuntimeTextTemplate.TryCreate(source, out var template));
        Assert.Equal(expected, template);
        Assert.True(RuntimeTextTemplate.TryMatch(template, source, out var captures));
        Assert.Equal(["42"], captures);
        Assert.True(RuntimeTextTemplate.TryRender(template, captures, out var rendered));
        Assert.Equal(source, rendered);
    }

    [Theory]
    [InlineData("[[w2] has 42 points", "[[w{0}] has {1} points")]
    [InlineData("[[12] and [w2]", "[[{0}] and [w2]")]
    [InlineData("[12] remaining", "[{0}] remaining")]
    [InlineData("[12/34] remaining", "[{0}/{1}] remaining")]
    public void EscapedInterpolationAndGenericNumericLabelsKeepVisibleNumericTemplates(string source, string expected)
    {
        Assert.True(RuntimeTextTemplate.TryCreate(source, out var template));
        Assert.Equal(expected, template);
        Assert.True(RuntimeTextTemplate.TryApply(template, template, source, out var rendered));
        Assert.Equal(source, rendered);
    }

    [Theory]
    [InlineData("Level 42 [w2")]
    [InlineData("Level 42 [items[2]")]
    [InlineData("Level 42 [items['slot2]]")]
    [InlineData("Level 42 [get2(3]")]
    [InlineData("Level 42 [w2)]")]
    [InlineData("Level 42 [w2\n]")]
    public void MalformedRenPyInterpolationDoesNotProduceADamagedNumericTemplate(string source)
    {
        Assert.False(RuntimeTextTemplate.TryCreate(source, out var template));
        Assert.Equal(string.Empty, template);
    }

    [Theory]
    [InlineData("{color=#04d936}Yes")]
    [InlineData("{color=#c20e2b}No")]
    [InlineData("{size=33}{font=font2.otf}Choice{/font}{/size}")]
    public void RenPyTagAttributesAloneDoNotCreateNumericTemplates(string source)
    {
        Assert.False(RuntimeTextTemplate.TryCreate(source, out _));
    }

    [Fact]
    public void RenPyTagAttributesSurviveNumericTextRoundTrip()
    {
        const string source = "{color=#04d936}Level 12{/color}{w=0.5}";
        Assert.True(RuntimeTextTemplate.TryCreate(source, out var template));
        Assert.Equal("{{color=#04d936}}Level {0}{{/color}}{{w=0.5}}", template);
        Assert.True(RuntimeTextTemplate.TryApply(template,
            "{{color=#04d936}}等级 {0}{{/color}}{{w=0.5}}", source, out var rendered));
        Assert.Equal("{color=#04d936}等级 12{/color}{w=0.5}", rendered);
    }

    [Fact]
    public void TryCreateReplacesNumberRunsButNotRichTextTagAttributes()
    {
        var actual = "Old Man takes <color=#E45656>24</color> damage; <size=12>3</size> hits.";

        var created = RuntimeTextTemplate.TryCreate(actual, out var template);

        Assert.True(created);
        Assert.Equal(
            "Old Man takes <color=#E45656>{0}</color> damage; <size=12>{1}</size> hits.",
            template);
    }

    [Fact]
    public void TryCreateEscapesLiteralBraces()
    {
        Assert.True(RuntimeTextTemplate.TryCreate("Value {raw}: 42", out var template));
        Assert.Equal("Value {{raw}}: {0}", template);
        Assert.True(RuntimeTextTemplate.TryMatch(template, "Value {raw}: 73", out var captures));
        Assert.Equal(["73"], captures);
    }

    [Fact]
    public void TryCreateReturnsFalseWhenThereAreNoNumbersOutsideTags()
    {
        Assert.False(RuntimeTextTemplate.TryCreate(
            "<color=#E45656>Damage</color>",
            out var template));
        Assert.Equal(string.Empty, template);
    }

    [Theory]
    [InlineData("Dynamic line {0}")]
    [InlineData("Value {{raw}}: {0}")]
    public void TryCreateReturnsFalseForAnExistingTemplateWithoutNewNumbers(
        string existingTemplate)
    {
        Assert.False(RuntimeTextTemplate.TryCreate(existingTemplate, out var template));
        Assert.Equal(string.Empty, template);
    }

    [Fact]
    public void TryCreatePreservesExistingTemplateTokensAndContinuesNumbering()
    {
        const string value = "42 then {0} {{raw}} and <size={1}>7</size>";

        Assert.True(RuntimeTextTemplate.TryCreate(value, out var template));
        Assert.Equal(
            "{2} then {0} {{raw}} and <size={1}>{3}</size>",
            template);
    }

    [Fact]
    public void TryCreateIsIdempotentAfterAddingANewPlaceholder()
    {
        Assert.True(RuntimeTextTemplate.TryCreate("Round {0}: 42", out var template));
        Assert.Equal("Round {0}: {1}", template);
        Assert.False(RuntimeTextTemplate.TryCreate(template, out var secondPass));
        Assert.Equal(string.Empty, secondPass);
    }

    [Fact]
    public void TryCreateRejectsGapsInExistingPlaceholderNumbers()
    {
        Assert.False(RuntimeTextTemplate.TryCreate("Round {1}: 42", out var template));
        Assert.Equal(string.Empty, template);
    }

    [Fact]
    public void TryCreateTreatsAnUnclosedTagMarkerAsLiteralText()
    {
        Assert.True(RuntimeTextTemplate.TryCreate("1 < broken 2", out var template));
        Assert.Equal("{0} < broken {1}", template);
    }

    [Fact]
    public void TryMatchIsAnchoredAndCapturesEveryValue()
    {
        const string template = "HP: {0}/{1} max";

        Assert.True(RuntimeTextTemplate.TryMatch(template, "HP: 84/120 max", out var captures));
        Assert.Equal(["84", "120"], captures);
        Assert.False(RuntimeTextTemplate.TryMatch(template, "xHP: 84/120 max", out _));
        Assert.False(RuntimeTextTemplate.TryMatch(template, "HP: 84/120 maxx", out _));
    }

    [Fact]
    public void TryApplyAllowsTranslatedPlaceholdersToBeReordered()
    {
        Assert.True(RuntimeTextTemplate.TryApply(
            "HP: {0}/{1}",
            "生命上限 {1}，当前生命 {0}",
            "HP: 84/120",
            out var translated));

        Assert.Equal("生命上限 120，当前生命 84", translated);
    }

    [Fact]
    public void TryMatchCapturesAnEnemyNameAndDamageValue()
    {
        const string template = "{0} takes <color=#E45656>{1}</color> damage!";

        Assert.True(RuntimeTextTemplate.TryMatch(
            template,
            "Old Man takes <color=#E45656>24</color> damage!",
            out var captures));
        Assert.Equal(["Old Man", "24"], captures);
    }

    [Fact]
    public void TryApplyCapturesRichTextSkillsAndReordersThem()
    {
        const string source = "Select target for {0}.\n{1} Cancel";
        const string translated = "{1} 取消\n为 {0} 选择目标";
        const string actual = "Select target for <color=#A6C8FF>Attack</color>.\n"
                              + "<color=#FFD839>Right Mouse Button:</color> Cancel";

        Assert.True(RuntimeTextTemplate.TryApply(
            source,
            translated,
            actual,
            out var result));
        Assert.Equal(
            "<color=#FFD839>Right Mouse Button:</color> 取消\n"
            + "为 <color=#A6C8FF>Attack</color> 选择目标",
            result);
    }

    [Fact]
    public void TryMatchUsesTheFirstFollowingLiteralAsANonGreedyBoundary()
    {
        Assert.True(RuntimeTextTemplate.TryMatch(
            "Log: {0} | Tail: {1}",
            "Log: alpha | Tail: beta | Tail: gamma",
            out var captures));
        Assert.Equal(["alpha", "beta | Tail: gamma"], captures);
    }

    [Fact]
    public void TryRenderUsesOneCapturedValueForEveryRepeatedPlaceholder()
    {
        Assert.True(RuntimeTextTemplate.TryRender(
            "数值 {0}，再次为 {0}",
            ["84"],
            out var rendered));
        Assert.Equal("数值 84，再次为 84", rendered);
    }

    [Theory]
    [InlineData("12/12", true)]
    [InlineData("12/13", false)]
    [InlineData("Old Man/Old Man", true)]
    [InlineData("Old Man/Young Man", false)]
    public void TryMatchRequiresRepeatedPlaceholdersToHaveTheSameValue(
        string actual,
        bool expected)
    {
        Assert.Equal(
            expected,
            RuntimeTextTemplate.TryMatch("{0}/{0}", actual, out _));
    }

    [Fact]
    public void TryMatchAcceptsAnArbitraryNonEmptyCapture()
    {
        Assert.True(RuntimeTextTemplate.TryMatch("State: {0}", "State: Ready!", out var captures));
        Assert.Equal(["Ready!"], captures);
        Assert.False(RuntimeTextTemplate.TryMatch("State: {0}", "State: ", out _));
    }

    [Theory]
    [InlineData("SP: 84 points")]
    [InlineData("HP: 84 mana")]
    public void TryMatchRejectsWrongLiterals(string actual)
    {
        Assert.False(RuntimeTextTemplate.TryMatch("HP: {0} points", actual, out _));
    }

    [Fact]
    public void AdjacentPlaceholdersAreRejectedWithoutALiteralBoundary()
    {
        Assert.False(RuntimeTextTemplate.TryMatch("{0}{1}", "Old Man", out _));
        Assert.False(RuntimeTextTemplate.TryRender("{0}{1}", ["Old", " Man"], out _));
    }

    [Theory]
    [InlineData("生命 {0}/{2}")]
    [InlineData("生命 {0}")]
    [InlineData("生命 {name}/{1}")]
    [InlineData("生命 {00}/{1}")]
    [InlineData("生命 {0}/{1")]
    public void TryRenderRejectsUnknownMissingOrMalformedPlaceholders(
        string translatedTemplate)
    {
        Assert.False(RuntimeTextTemplate.TryRender(
            translatedTemplate,
            ["84", "120"],
            out _));
    }

    [Fact]
    public void TryApplyRejectsAChangedSourceLiteral()
    {
        Assert.False(RuntimeTextTemplate.TryApply(
            "Gained {0} essence.",
            "获得了 {0} 点精华。",
            "Lost 250 essence.",
            out _));
    }

    [Fact]
    public void TryApplyPreservesRichTextAroundCapturedNumbers()
    {
        const string source = "Cibelle takes <color=#E45656>{0}</color> damage!";
        const string translated = "希贝尔受到 <color=#E45656>{0}</color> 点伤害！";

        Assert.True(RuntimeTextTemplate.TryApply(
            source,
            translated,
            "Cibelle takes <color=#E45656>24</color> damage!",
            out var result));
        Assert.Equal("希贝尔受到 <color=#E45656>24</color> 点伤害！", result);
    }
}
