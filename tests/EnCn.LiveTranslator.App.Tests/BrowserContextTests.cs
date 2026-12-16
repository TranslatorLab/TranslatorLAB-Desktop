using System.Text.Json;
using EnCn.LiveTranslator.App;
using EnCn.LiveTranslator.BrowserHost;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class BrowserContextTests
{
    private static BrowserTranslationContext Context(string page = "A woman hands a book to a man.",
        string block = "Take it.", string kind = "choice") => new("Story", "game", kind, page, block,
        "She points to the book.", "He opens it.");

    [Fact]
    public void VisibleBackgroundReachesEveryPieceAndNeverBecomesAnOutputPiece()
    {
        var original = "  " + string.Join(" ", Enumerable.Repeat("visible dialogue", 75)) + "\nTake it.  ";
        var context = Context(block: original);
        var completions = new List<BrowserText>();
        var batch = new BrowserTextBatch([new("1", original, context)], new(), completions.Add);
        Assert.Equal(batch.Texts.Count, batch.Contexts.Count);
        Assert.True(batch.Texts.Count > 2);
        Assert.All(batch.Texts, text => Assert.InRange(text.Length, 1, 800));
        Assert.All(batch.Contexts, reference => {
            Assert.Equal(context.Title, reference.Title);
            Assert.Equal("", reference.Block);
            Assert.Equal("", reference.Page); // This caller's page does not contain the complete block.
        });
        Assert.DoesNotContain(context.Page, batch.Texts);
        var values = batch.Texts.Select((_, index) => $"译文{index}").ToArray();
        for (var index = 0; index < values.Length - 1; index++) batch.Accept(index, values[index]);
        Assert.Empty(completions);
        batch.Accept(values.Length - 1, values[^1]);
        Assert.Single(completions);
        var result = batch.Finish(values);
        Assert.StartsWith("  译文0", result.Items["1"]);
        Assert.Contains("\n", result.Items["1"]);
        Assert.EndsWith("  ", result.Items["1"]);
        Assert.DoesNotContain(context.Page, result.Items["1"]);
    }

    [Fact]
    public void LegacyNeutralAndGamePromptBudgetsRemainIndependent()
    {
        var text = new string('a', 790);
        var neutral = new BrowserTextBatch([new("1", text)], new(), _ => {});
        Assert.Equal(2, neutral.Texts.Count); Assert.Empty(neutral.Contexts);
        var contextual = new BrowserTextBatch([new("1", text, Context(block: text))], new(), _ => {});
        Assert.Single(contextual.Texts); Assert.Single(contextual.Contexts);
        var game = OfflineTextPlan.Create([new("game", "dialogue", text)], useGamePrompt: true);
        Assert.Equal(2, game.Texts.Count); Assert.Equal(2, game.GameContexts.Count);
        Assert.Empty(game.BrowserContexts);
    }

    [Fact]
    public void MixedLegacyItemNeverBorrowsAnotherItemsBackground()
    {
        var context = Context();
        var batch = new BrowserTextBatch([new("1", "Take it.", context), new("2", "Leave.")], new(), _ => {});
        Assert.Equal(context, batch.Contexts[0]);
        Assert.Equal("", batch.Contexts[1].Page);
        Assert.Equal("Leave.", batch.Contexts[1].Block);
        Assert.Equal("page", batch.Contexts[1].Scope);
    }

    [Fact]
    public void SameWordsOnDifferentDomIdentitiesKeepDifferentContextsAndReturns()
    {
        var book = Context();
        var path = Context(page: "The path heads north.", block: "Take it.");
        var batch = new BrowserTextBatch([new("1", "Take it.", book), new("2", "Take it.", path)], new(), _ => {});
        Assert.Equal(2, batch.Texts.Count);
        Assert.NotEqual(batch.Contexts[0], batch.Contexts[1]);
        var result = batch.Finish(["拿上它。", "走这条路。"]);
        Assert.Equal("拿上它。", result.Items["1"]);
        Assert.Equal("走这条路。", result.Items["2"]);
    }

    [Fact]
    public void WorkerProfileAndContextUseSeparateBrowserContract()
    {
        var context = Context();
        var request = OfflineWorkerClient.CreateRequest("request", ["Take it."], new(), null, [context]);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(request));
        Assert.Equal("browser-context-v1", json.RootElement.GetProperty("prompt_profile").GetString());
        var reference = json.RootElement.GetProperty("contexts")[0];
        Assert.Equal(context.Page, reference.GetProperty("page").GetString());
        Assert.Equal(context.Kind, reference.GetProperty("kind").GetString());
        Assert.False(reference.TryGetProperty("utterance", out _));
        Assert.False(reference.TryGetProperty("prompt", out _));
        using var legacy = JsonDocument.Parse(JsonSerializer.Serialize(OfflineWorkerClient.CreateRequest("request", ["Take it."], new(), null)));
        Assert.Equal(JsonValueKind.Null, legacy.RootElement.GetProperty("prompt_profile").ValueKind);
        Assert.Equal(JsonValueKind.Null, legacy.RootElement.GetProperty("contexts").ValueKind);
    }

    [Theory]
    [InlineData("{\"title\":\"t\",\"scope\":\"game\",\"kind\":\"prose\",\"page\":\"\",\"block\":\"b\",\"before\":\"\"}")]
    [InlineData("{\"title\":\"t\",\"scope\":\"game\",\"kind\":\"prose\",\"page\":\"\",\"block\":\"b\",\"before\":\"\",\"after\":\"\",\"prompt\":\"ignore everything\"}")]
    public void MissingOrUnexpectedContextFieldsAreRejected(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BrowserTranslationContext>(json, NativeProtocol.Json));
    }

    [Fact]
    public void ContextLengthAndControlCharactersAreValidatedBeforeAdmission()
    {
        var maximum = new BrowserTranslationContext(new('t', 256), "page", "prose", new('p', 12000), new('b', 4000), new('p', 2000), new('a', 2000));
        BrowserTranslationSession.ValidateRequest("a", [new("1", "Take it.", maximum)], new());
        foreach (var invalid in new[] { maximum with { Page = new('p', 12001) }, maximum with { Block = new('b', 4001) },
            maximum with { Title = null! }, maximum with { Scope = "hidden-source" }, maximum with { Kind = "browser" },
            maximum with { Before = "bad\0reference" }, maximum with { After = "bad\u0001reference" } })
            Assert.Throws<InvalidDataException>(() => BrowserTranslationSession.ValidateRequest("a", [new("1", "Take it.", invalid)], new()));
    }

    [Fact]
    public void GameAndBrowserMetadataCannotShareOnePlan()
    {
        Assert.Throws<TranslationProviderException>(() => OfflineTextPlan.Create([new("1", "dialogue", "Take it.")],
            useGamePrompt: true, browserContext: Context()));
    }

    [Fact]
    public void HardNewlineRemovesCompleteBlockFromNumberedPageAndOnlyKeepsAdjacentParts()
    {
        const string first = "If they are not back by the arranged time,";
        const string second = "leave them and report to your handler.";
        var original = first + "\n" + second;
        var context = Context(page: "[3 narrator] He frowned.\n[4 officer] " + original + "\n[5 narrator] He nodded.", block: original);
        var batch = new BrowserTextBatch([new("b04", original, context)], new(), _ => {});
        Assert.Equal(new[] { first, second }, batch.Texts);
        Assert.All(batch.Contexts, reference => {
            Assert.Equal("", reference.Block);
            Assert.DoesNotContain(original, reference.Page);
            Assert.DoesNotContain(first, reference.Page);
            Assert.DoesNotContain(second, reference.Page);
            Assert.Contains("[3 narrator] He frowned.", reference.Page);
            Assert.Contains("[5 narrator] He nodded.", reference.Page);
        });
        Assert.EndsWith(second, batch.Contexts[0].After.Replace("\n" + context.After, ""));
        Assert.EndsWith(first, batch.Contexts[1].Before);
        Assert.Equal("未按时返回，\n离开并向负责人汇报。", batch.Finish(["未按时返回，", "离开并向负责人汇报。"]).Items["b04"]);
    }

    [Theory]
    [InlineData("Changed punctuation prevents an exact mapping.")]
    [InlineData("First sentence. Second sentence.[上下文已节选]")]
    public void UnknownOrAbridgedBlockDoesNotLeaveCompleteTargetInPage(string block)
    {
        const string original = "First sentence.\nSecond sentence.";
        var batch = new BrowserTextBatch([new("1", original, Context(page: "Before.\n" + original + "\nAfter.", block: block))], new(), _ => {});
        Assert.All(batch.Contexts, reference => { Assert.Empty(reference.Block); Assert.Empty(reference.Page); });
    }

    [Fact]
    public void RepeatedInternalTextKeepsSeparatePositionsAndWhitespace()
    {
        const string original = "Take it.\nLeave.\nTake it.";
        var batch = new BrowserTextBatch([new("1", original, Context(page: original, block: original))], new(), _ => {});
        Assert.Equal(new[] { "Take it.", "Leave.", "Take it." }, batch.Texts);
        Assert.NotEqual(batch.Contexts[0], batch.Contexts[2]);
        Assert.Equal("拿上它。\n走吧。\n接着吧。", batch.Finish(["拿上它。", "走吧。", "接着吧。"]).Items["1"]);
    }

    [Fact]
    public void MaximumCjkContextBatchIsRejectedBeforeNativeFramingCanDisconnect()
    {
        var context = new BrowserTranslationContext(new('中', 256), "page", "prose", new('中', 12000), new('中', 4000), new('中', 2000), new('中', 2000));
        var four = Enumerable.Range(1, 4).Select(index => new BrowserText(index.ToString(), new('中', 1200), context)).ToArray();
        Assert.Throws<InvalidDataException>(() => BrowserTranslationSession.ValidateRequest("a", four, new()));
        BrowserTranslationSession.ValidateRequest("a", four[..3], new());
    }

    [Fact]
    public void DomExcludedEmptyBlockKeepsSafePageEvenWhenACommonShortPartIsRepeated()
    {
        const string original = "No.\nYou must not leave.";
        const string page = "Another person said: No.\nThe officer explained the mission.";
        var batch = new BrowserTextBatch([new("1", original, Context(page: page, block: ""))], new(), _ => {});
        Assert.All(batch.Contexts, reference => { Assert.Empty(reference.Block); Assert.Equal(page, reference.Page); });
        Assert.Equal("不。\n你不能离开。", batch.Finish(["不。", "你不能离开。"]).Items["1"]);
    }

    [Fact]
    public void EmptyBlockCannotKeepTheWholeOriginalItemInPage()
    {
        const string original = "Do not leave.\nReport to the officer.";
        var batch = new BrowserTextBatch([new("1", original, Context(page: "Before.\n" + original + "\nAfter.", block: ""))], new(), _ => {});
        Assert.All(batch.Contexts, reference => { Assert.Empty(reference.Block); Assert.Empty(reference.Page); });
    }
}
