using System.Text.Json;
using EnCn.LiveTranslator.Shared;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RpgMakerUiNumericCacheContractTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.Combine(Path.GetTempPath(),"TranslatorLab-"+nameof(Guid)), Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(@"\i[71]Available (4)", @"\i[{0}]Available ({1})", @"\i[{0}]可用中（{1})", @"\i[71]可用中（4)")]
    [InlineData(@"\i[219]Completed (1)", @"\i[{0}]Completed ({1})", @"\i[{0}]完成（{1})", @"\i[219]完成（1)")]
    [InlineData(@"\i[283]Failed (0)", @"\i[{0}]Failed ({1})", @"\i[{0}]失败了{1})", @"\i[283]失败了0)")]
    [InlineData(@"\i[216]All Quests (5)", @"\i[{0}]All Quests ({1})", @"\i[{0}]所有任务{1})", @"\i[216]所有任务5)")]
    [InlineData(@"- \c[17]Minor Quests (3)", @"- \c[{0}]Minor Quests ({1})", @"- \c[{0}]小任务{1})", @"- \c[17]小任务3)")]
    public void ActualClaireV5NumericEntriesParseAndRenderWithoutLosingControlValues(
        string actual, string expectedSource, string cachedValue, string expectedValue)
    {
        // These five rows are copied from the read-only v5 snapshot. The
        // assertions verify token restoration, not the old provider's wording.
        var context = "rpgm:runtime:ui:" + actual;
        var key = TranslationCache.Key("auto", "zh-CN", "ui", context, expectedSource);
        Directory.CreateDirectory(_root);
        var cachePath = Path.Combine(_root, "translations.json");
        File.WriteAllText(cachePath, JsonSerializer.Serialize(new
        {
            version = 5,
            revision = 24755,
            entries = new Dictionary<string, string> { [key] = cachedValue },
            rpgMakerTextSyntaxVersion = 1,
        }));
        var cache = new TranslationCache(cachePath, repairRpgMakerText: true);
        var source = RuntimeTextSource.Normalize("ui", actual);
        Assert.Equal(expectedSource, source);
        Assert.False(cache.TryGet("auto", "zh-CN", "ui", context, actual, out _));
        Assert.True(cache.TryGet("auto", "zh-CN", "ui", context, source, out var translated));
        Assert.True(RuntimeTextTemplate.TryApply(source, translated, actual, out var rendered));
        Assert.Equal(expectedValue, rendered);
        Assert.False(cache.TryGet("en", "zh-CN", "ui", context, source, out _));
        Assert.False(cache.TryGet("auto", "ja", "ui", context, source, out _));
        Assert.False(cache.TryGet("auto", "zh-CN", "dialogue", context, source, out _));
        Assert.False(cache.TryGet("auto", "zh-CN", "ui", context.Replace("rpgm:runtime:ui:", "another:"), source, out _));
    }

    [Theory]
    [InlineData("HP: -12.5/+3.75", "HP: -{0}.{1}/+{2}.{3}", "生命：-{0}.{1}/+{2}.{3}", "生命：-12.5/+3.75")]
    [InlineData("Available (0)", "Available ({0})", "可用（{0}）", "可用（0）")]
    [InlineData("Доступно (4)", "Доступно ({0})", "可用（{0}）", "可用（4）")]
    [InlineData("残り 16/30", "残り {0}/{1}", "剩余 {0}/{1}", "剩余 16/30")]
    [InlineData("剩余 3", "剩余 {0}", "剩余 {0}", "剩余 3")]
    public void NumericRoundTripPreservesSignsDecimalsAndSourceScripts(string actual, string expectedSource, string translated, string expected)
    {
        Assert.Equal(expectedSource, RuntimeTextSource.Normalize("ui", actual));
        Assert.True(RuntimeTextTemplate.TryApply(expectedSource, translated, actual, out var rendered));
        Assert.Equal(expected, rendered);
        Assert.Equal(actual, RuntimeTextSource.Normalize("dialogue", actual));
        Assert.Equal(actual, RuntimeTextSource.Normalize("menu", actual));
    }

    [Fact]
    public void CoreContextSeparatesDifferentIconsEvenWhenNumericSourceTemplateMatches()
    {
        const string first = @"\i[71]Available (4)";
        const string second = @"\i[219]Available (4)";
        var normalized = RuntimeTextSource.Normalize("ui", first);
        Assert.Equal(normalized, RuntimeTextSource.Normalize("ui", second));
        Assert.NotEqual(TranslationCache.Key("auto", "zh-CN", "ui", "rpgm:runtime:ui:" + first, normalized),
            TranslationCache.Key("auto", "zh-CN", "ui", "rpgm:runtime:ui:" + second, normalized));
        Assert.True(RuntimeTextTemplate.TryMatch(normalized, second, out var captures));
        Assert.Equal(["219", "4"], captures);
        // Template shape alone is deliberately insufficient for style identity.
        Assert.NotEqual(TranslationCache.IdentityContext("ui", "rpgm:runtime:ui:" + first),
            TranslationCache.IdentityContext("ui", "rpgm:runtime:ui:" + second));
    }

    [Fact]
    public void RuntimeControlTemplatesRemainProtectedDuringVisibleTranslation()
    {
        const string source = @"\i[{0}]\c[{1}]Available ({2})\c[0]";
        var protectedText = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.DoesNotContain(@"\i[", protectedText.Text);
        Assert.DoesNotContain(@"\c[", protectedText.Text);
        var restored = RenPyTextProtector.Restore(protectedText.Text.Replace("Available", "可用"), protectedText);
        Assert.Equal(@"\i[{0}]\c[{1}]可用 ({2})\c[0]", restored);
        Assert.True(RuntimeTextTemplate.TryApply(source, restored, @"\i[71]\c[17]Available (4)\c[0]", out var rendered));
        Assert.Equal(@"\i[71]\c[17]可用 (4)\c[0]", rendered);
    }

    [Fact]
    public void RepeatedAndReorderedTokensAreRestoredUsingOneConsistentCapture()
    {
        Assert.True(RuntimeTextTemplate.TryApply("HP {0}/{1}; current {0}", "上限 {1}，当前 {0}，再次 {0}",
            "HP 3/30; current 3", out var rendered));
        Assert.Equal("上限 30，当前 3，再次 3", rendered);
        Assert.False(RuntimeTextTemplate.TryApply("HP {0}/{1}; current {0}", "上限 {1}，当前 {0}",
            "HP 3/30; current 4", out _));
    }

    [Theory]
    [InlineData("可用 {00}")]
    [InlineData("可用 {1}")]
    [InlineData("可用 {0}{1}")]
    [InlineData("可用 {4096}")]
    [InlineData("可用 {name}")]
    [InlineData("可用 {0")]
    [InlineData("可用 4}")]
    public void MalformedOrIncompleteTemplatesNeverRender(string translated) =>
        Assert.False(RuntimeTextTemplate.TryApply("Available {0}", translated, "Available 4", out _));

    [Fact]
    public void SourceLiteralAndEscapedBracesRemainLiteralWithoutExpressionExecution()
    {
        const string source = "globalThis.bad() Available {0}";
        Assert.True(RuntimeTextTemplate.TryApply(source, "globalThis.bad() 可用 {0}",
            "globalThis.bad() Available 4", out var rendered));
        Assert.Equal("globalThis.bad() 可用 4", rendered);
        Assert.True(RuntimeTextTemplate.TryApply("Value {{raw}} {0}", "数值 {{raw}} {0}", "Value {raw} 4", out rendered));
        Assert.Equal("数值 {raw} 4", rendered);
        Assert.False(RuntimeTextTemplate.TryApply(source, "可用 {0}", "another() Available 4", out _));
    }

    public void Dispose()
    {
        var resolved = Path.GetFullPath(_root);
        var allowed = Path.GetFullPath(Path.Combine(Path.GetTempPath(),"TranslatorLab-"+nameof(Guid))) + Path.DirectorySeparatorChar;
        if (resolved.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) && Directory.Exists(resolved))
            Directory.Delete(resolved, recursive: true);
    }
}
