using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RenPySentenceTemplateTests
{
    [Theory]
    [InlineData("{} is waiting...", "{}正在等候……")]
    [InlineData("Welcome aboard, {}. Enjoy the trip.", "欢迎登船，{}。祝旅途愉快。")]
    [InlineData("Hello, {}.", "你好，{}。")]
    [InlineData("{}! We're ready! 😃", "{}！我们准备好了！😃")]
    [InlineData("We made it. I'll call {}.", "我们到了。我会给{}打电话。")]
    [InlineData("I found it, Mr. {}, thank you!", "找到了，{}先生，谢谢您！")]
    [InlineData("{} {}. Are you there?", "{}{}。你在吗？")]
    [InlineData("I found {}, {}. Here it is.", "我找到了{}，{}。在这里。")]
    public void SentenceFieldsAreProtectedAndRestored(string source, string expected)
    {
        Assert.True(RenPyTextProtector.HasSameRenPyControls(source, source));
        var draft = RenPyTextProtector.Protect(source, renPySyntax: true);
        Assert.DoesNotContain("{", draft.Text);
        Assert.NotEmpty(draft.Tokens);
        Assert.All(draft.Tokens.Values, field => Assert.Equal("{}", field));
        var masked = RenPyTextProtector.Protect(expected, renPySyntax: true);
        Assert.Equal(expected, RenPyTextProtector.Restore(masked.Text, draft));
        Assert.Null(RenPyTextProtector.Restore(masked.Text.Replace("__RPT_0000__", ""), draft));
        Assert.Null(RenPyTextProtector.Restore(masked.Text.Replace("__RPT_0000__", "{}"), draft));
        Assert.Null(RenPyTextProtector.Restore(masked.Text + "__RPT_0000__", draft));
        if (draft.Tokens.Count == 2)
            Assert.Null(RenPyTextProtector.Restore("你好，__RPT_0001__ 和 __RPT_0000__。", draft));
    }

    [Theory]
    [InlineData("Hello, {}.", "你好。")]
    [InlineData("Hello, {}.", "{}。")]
    [InlineData("Hello, {}.", "你好，{0}。")]
    [InlineData("Hello, {}.", "你好，{name}。")]
    [InlineData("Hello, {}.", "你好，{!r}。")]
    [InlineData("Hello, {}.", "你好，{ }。")]
    [InlineData("Hello, {}.", "你好，{:02d}。")]
    [InlineData("Hello, {}.", "你好，{{}}。")]
    [InlineData("Hello, {}.", "你好，{}。}")]
    [InlineData("Hello, {}.", "你好，{}{}。")]
    [InlineData("Hello, {}.", "你好，{}。[name]")]
    [InlineData("Hello, {}.", "你好，{}。{nw}")]
    [InlineData("Hello, {}.", "你好，{}。%s")]
    [InlineData("Hello, {}.", "你好，«{}»。")]
    [InlineData("Hello, {}.", "你好，{}。\n")]
    [InlineData("{} {}. Are you there?", "{}。你在吗？")]
    [InlineData("{} {}. Are you there?", "{} {}。你在{}吗？")]
    [InlineData("Page {}", "这是第{}页。")]
    [InlineData("Go to {} page", "转到第{}页。")]
    [InlineData("Found {} items", "找到了{}件。")]
    [InlineData("Hello {}", "欢迎{}。")]
    [InlineData("Open {}.", "打开{}。")]
    [InlineData("Hello, {}, {0}.", "你好，{}、{0}。")]
    [InlineData("Hello, {}.format(name)", "你好，{}。")]
    [InlineData("Hello, {}{}.", "你好，{}{}。")]
    [InlineData("Foo.bar {}.", "你好，{}。")]
    [InlineData("log.notify:{}:{}", "你好，{}{}。")]
    [InlineData("Save_to_{}.", "保存到{}。")]
    [InlineData("Hello, {}. {nw}", "你好，{}。{nw}")]
    [InlineData("Hello, [you] {}.", "你好，[you]{}。")]
    [InlineData("Hello, «{}» and {}.", "你好，«{}»和{}。")]
    [InlineData("Hello, {} and «{}».", "你好，{}和«{}»。")]
    [InlineData("Hello, {} {} {}.", "你好，{}{}{}。")]
    public void NeverTreatUnrelatedEmptyTagsOrCorruptFieldsAsSentences(string source, string translation)
        => Assert.False(RenPyTextProtector.HasSameRenPyControls(source, translation));

    [Fact]
    public async Task GroupedUiKeepsOriginalKeyAndRejectsReorderedFields()
    {
        var dir = Directory.CreateTempSubdirectory("sentence-ui-");
        try
        {
            var rows = new[] { "Here are {}, {}. Welcome!", "There are {}, {}. Welcome!" }
                .Select((s, i) => new CatalogEntry("ui", s, "compiled-literal:sample.rpyc:",
                    "game/sample.rpyc", $"pickle@0x{i + 1:X}/literal:1")).ToArray();
            var settings = new AppSettings { WorkerParallelism = 1, SequentialTranslation = false };
            var cache = new TranslationCache(Path.Combine(dir.FullName, "cache.json"),
                new RenPyNativeTranslationStore(dir.FullName, "en", "zh-CN"));
            await using var coordinator = new TranslationCoordinator(cache, new ResilientTranslationProvider(
                new OfflineTranslationProvider(Path.Combine(dir.FullName, "no-runtime"))), settings);
            int calls = 0;
            coordinator.AttachChapters(rows, dir.FullName, GameEngineKind.RenPy, submitGroup: (inputs, _, finish, _, _, _) =>
            {
                calls++;
                var batch = Assert.Single(inputs);
                Assert.Equal(new[] { "Here are [V001], [V002]. Welcome!", "There are [V003], [V004]. Welcome!" }, batch.Texts);
                finish(0, ["这里是[V001]、[V002]。欢迎！", "那里是[V004]、[V003]。欢迎！"], null);
                return Task.CompletedTask;
            });
            await TranslationRuntime.PretranslateProjectAsync(rows, coordinator, cache, settings, null, default);
            Assert.Equal(1, calls);
            var layer = coordinator.NativeIdentityContext("dialogue");
            Assert.True(cache.TryGet("en", "zh-CN", "ui", layer, rows[0].Text, out var value));
            Assert.Equal("这里是{}、{}。欢迎！", value);
            Assert.False(cache.TryGet("en", "zh-CN", "ui", layer, rows[1].Text, out _));
        }
        finally { ChapterProgress.Clear(dir.FullName); dir.Delete(true); }
    }
}
