using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class OfflineTranslationTests
{
    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly string _root=System.IO.Path.GetFullPath(System.IO.Path.GetTempPath());
        public string Path { get; }
        public TemporaryDirectory()
        {
            Path=System.IO.Path.Combine(_root,"offline-mt-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }
        public void Dispose()
        {
            if (!System.IO.Path.GetFullPath(Path).StartsWith(_root,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Temporary test path escaped its root.");
            Directory.Delete(Path,true);
        }
    }
    [Theory]
    [InlineData("hy-mt2", "auto")]
    
    [InlineData("hy-mt2", "cpu")]
    [InlineData("hy-mt2", "cuda")]
    public void OfflineSettingsNeedNoKeysOrCodex(string model, string device)
    {
        var settings = new AppSettings { PrimaryTranslationEngine = "offline", OfflineTranslationModel = model,
            OfflineTranslationDevice = device };
        OfflineTranslationProvider.ValidateSettings(settings, checkFiles:false);
    }

    [Theory]
    [InlineData("opus-en-zh", "auto", "ja", "zh-CN")]
    [InlineData("opus-en-zh", "auto", "ru", "zh-CN")]
    [InlineData("opus-en-zh", "auto", "auto", "zh-CN")]
    [InlineData("hy-mt2", "auto", "en", "auto")]
    [InlineData("opus-en-zh", "remote", "en", "zh-CN")]
    [InlineData("unknown", "auto", "en", "zh-CN")]
    public void UnsupportedSelectionsFailBeforeStarting(string model, string device, string source, string target)
    {
        var settings=new AppSettings { OfflineTranslationModel=model, OfflineTranslationDevice=device,
            SourceLanguage=source, TargetLanguage=target };
        var error=Assert.Throws<TranslationProviderException>(()=>OfflineTranslationProvider.ValidateSettings(settings,false));
        Assert.True(error.IsConfigurationError);
        Assert.True(UiStrings.Contains(error.Message));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ru")]
    [InlineData("ru-RU")]
    [InlineData("auto")]
    public void HyMtAllowsRussianAndMixedSourceSelection(string source)
        => OfflineTranslationProvider.ValidateSettings(new AppSettings {
            OfflineTranslationModel="hy-mt2", SourceLanguage=source, TargetLanguage="zh-CN" }, false);

    [Fact]
    public void HyMtSubmitsRussianAndEnglishWhileKeepingChineseAndFormattingLocal()
    {
        var original = "  {b}Тренировать ловкость{/b}\r\nTrain strength\r\nПривет, [player]!\n已有中文\n123 ";
        var protectedText = RenPyTextProtector.Protect(original);
        var plan = OfflineTextPlan.Create([new("ui-1", "ui", protectedText.Text,
            ProtectedPlaceholderPrefix: protectedText.PlaceholderPrefix)], multilingual: true);
        Assert.Equal(new[] { "Тренировать ловкость", "Train strength", "Привет," }, plan.Texts);
        var restored = RenPyTextProtector.Restore(plan.Restore(["训练敏捷", "训练力量", "你好，"])["ui-1"], protectedText);
        Assert.Equal("  {b}训练敏捷{/b}\r\n训练力量\r\n你好， [player]!\n已有中文\n123 ", restored);
    }

    [Fact]
    public void HyMtDoesNotBypassBatchDeduplicationOrResponseValidationForRussian()
    {
        var items = new[] {new TranslationRequestItem("a", "ui", "Тренировать ловкость"),
            new TranslationRequestItem("b", "menu", "Тренировать ловкость")};
        var plan = OfflineTextPlan.Create(items, multilingual: true);
        Assert.Equal(new[] { "Тренировать ловкость" }, plan.Texts);
        Assert.Throws<TranslationProviderException>(() => plan.Restore([]));
        var restored = plan.Restore(["训练敏捷"]);
        Assert.Equal("训练敏捷", restored["a"]);
        Assert.Equal("训练敏捷", restored["b"]);
        var error = Assert.Throws<TranslationProviderException>(() => plan.Restore(["Тренировать ловкость"]));
        Assert.Equal("OFFLINE_TARGET_LANGUAGE", error.ErrorCode);
        Assert.True(UiStrings.Contains(error.Message));
    }

    [Theory]
    [InlineData("Тренировать ловкость")]
    [InlineData("Train ловкость")]
    public void HyAcceptsRussianAndMixedLanguageText(string text)
    {
        var plan = OfflineTextPlan.Create([new("a", "ui", text)]);
        Assert.Equal(text, Assert.Single(plan.Texts));
        Assert.Equal("训练敏捷", plan.Restore(["训练敏捷"])["a"]);
    }

    [Fact]
    public void VisibleTextOnlyIsSentAndOriginalStructureIsRestored()
    {
        var original="  Hello, [player]!\r\n\r\n{color=#ff0000}Take care.{/color} ";
        var protectedText=RenPyTextProtector.Protect(original);
        var plan=OfflineTextPlan.Create([new("a","dialogue",protectedText.Text,ProtectedPlaceholderPrefix:protectedText.PlaceholderPrefix)]);
        Assert.Equal(new[]{"Hello,","Take care."},plan.Texts);
        var result=plan.Restore(["你好，","小心。"]) ["a"];
        Assert.Equal("  你好， [player]!\r\n\r\n{color=#ff0000}小心。{/color} ",RenPyTextProtector.Restore(result,protectedText));
    }

    [Theory]
    [InlineData("  {i}Before [player] after.{/i}  ")]
    [InlineData("Before {i}inside{/i} after.")]
    [InlineData("First line.\r\nSecond line.")]
    [InlineData("{i}(And I don't really know [cousin_friend_name] that well... I've never gotten the feeling she wanted anything more from me than a good time...){/i}")]
    [InlineData("{i}(Then there's [sis_name]... We've been getting along so well lately, for the first time since [dad_name] died...){/i}")]
    public void PiecesSplitByVariablesTagsOrLinesDoNotReceiveTheWholeCurrentUtterance(string original)
    {
        var protectedText = RenPyTextProtector.Protect(original);
        var reference = new GameTranslationContext(Previous: "An earlier line.", Speaker: "Victoria", Terms: "Anna = 安娜",
            Related: "A separate related line.", Following: "A possible later line.", Utterance: GameTranslationContext.Visible(original, 800));
        var plan = OfflineTextPlan.Create([new("current", "dialogue", protectedText.Text,
            ProtectedPlaceholderPrefix: protectedText.PlaceholderPrefix, GameContext: reference)], useGamePrompt: true);
        Assert.True(plan.Texts.Count > 1);
        Assert.All(plan.GameContexts, context =>
        {
            Assert.Empty(context.Utterance);
            Assert.Equal(reference.Previous, context.Previous);
            Assert.Equal(reference.Speaker, context.Speaker);
            Assert.Equal(reference.Terms, context.Terms);
            Assert.Equal(reference.Related, context.Related);
            Assert.Equal(reference.Following, context.Following);
        });
        // A controlled worker echoes a whole-sentence reference when present. The fixed plan never sends it to these pieces.
        var controlledOutputs = plan.GameContexts.Select(context => context.Utterance.Length > 0 ? "整句重复译文" : "片段译文").ToArray();
        var restored = RenPyTextProtector.Restore(plan.Restore(controlledOutputs)["current"], protectedText);
        Assert.NotNull(restored);
        Assert.DoesNotContain("整句重复译文", restored);
        Assert.Equal(protectedText.Tokens.Values, RenPyTextProtector.Protect(restored).Tokens.Values);
        // Identity output also checks exact whitespace, literal punctuation, tags and variable assembly.
        Assert.Equal(original, RenPyTextProtector.Restore(plan.Restore(plan.Texts)["current"], protectedText));
    }

    [Fact]
    public void InternallyChunkedLongPieceDoesNotReceiveAWholeCurrentUtterance()
    {
        var original = "  {i}" + string.Concat(Enumerable.Repeat("A complete sentence with 😀. ", 40)) + "{/i}  ";
        var protectedText = RenPyTextProtector.Protect(original);
        var plan = OfflineTextPlan.Create([new("current", "dialogue", protectedText.Text,
            ProtectedPlaceholderPrefix: protectedText.PlaceholderPrefix,
            GameContext: new(Previous: "Earlier.", Speaker: "Victoria", Related: "Other reference.", Utterance: "An explicit whole-current reference."))], useGamePrompt: true);
        Assert.True(plan.Texts.Count > 1);
        Assert.All(plan.GameContexts, context =>
        {
            Assert.Empty(context.Utterance);
            Assert.Equal("Earlier.", context.Previous);
            Assert.Equal("Victoria", context.Speaker);
            Assert.Equal("Other reference.", context.Related);
        });
        Assert.All(plan.Texts, text => Assert.InRange(text.Length, 1, 400));
        Assert.Equal(original, RenPyTextProtector.Restore(plan.Restore(plan.Texts)["current"], protectedText));
    }

    [Theory]
    [InlineData("a visible caller fragment")]
    [InlineData("  {i}a visible caller fragment{/i}  ")]
    [InlineData("[player] a visible caller fragment")]
    [InlineData("a visible caller fragment [player]")]
    public void SingleUnsplitVisiblePieceKeepsAnExplicitExternalUtterance(string original)
    {
        var protectedText = RenPyTextProtector.Protect(original);
        const string external = "The caller selected a visible fragment from this complete sentence.";
        var plan = OfflineTextPlan.Create([new("current", "dialogue", protectedText.Text,
            ProtectedPlaceholderPrefix: protectedText.PlaceholderPrefix, GameContext: new(Utterance: external))], useGamePrompt: true);
        Assert.Single(plan.Texts);
        Assert.Equal(external, Assert.Single(plan.GameContexts).Utterance);
        Assert.Equal(original, RenPyTextProtector.Restore(plan.Restore(plan.Texts)["current"], protectedText));
    }

    [Fact]
    public void CollidingOriginalPrefixAndRpgNameFramesStaySafe()
    {
        const string original=@"\N<Hello [player]>__RPT_0000__ {b}Welcome{/b}";
        var protectedText=RenPyTextProtector.Protect(original,rpgMakerSyntax:true);
        var plan=OfflineTextPlan.Create([new("a","dialogue",protectedText.Text,ProtectedPlaceholderPrefix:protectedText.PlaceholderPrefix)]);
        var assembled=plan.Restore(plan.Texts.Select(_=>"译文").ToArray())["a"];
        Assert.NotNull(RenPyTextProtector.Restore(assembled,protectedText));
        Assert.DoesNotContain(plan.Texts, t=>t.Contains(protectedText.PlaceholderPrefix));
    }

    [Fact]
    public void RepeatedTextIsInferredOnceButEveryIdIsReturned()
    {
        var plan=OfflineTextPlan.Create([new("1","dialogue","Hello."),new("2","dialogue"," Hello.\nHello.")]);
        Assert.Single(plan.Texts);
        var result=plan.Restore(["你好。"]);
        Assert.Equal("你好。",result["1"]);
        Assert.Equal(" 你好。\n你好。",result["2"]);
    }

    [Fact]
    public void LongTextIsSplitWithoutTruncationOrBrokenSurrogates()
    {
        var text=string.Concat(Enumerable.Repeat("Here is a sentence. 😀 ",110));
        var plan=OfflineTextPlan.Create([new("1","dialogue",text)]);
        Assert.All(plan.Texts,t=>Assert.InRange(t.Length,1,400));
        Assert.Equal(text,plan.Restore(plan.Texts)["1"]);
    }

    [Theory]
    [InlineData("__P_bad__")]
    [InlineData("__P_0000__Hi__P_0000__")]
    public void BrokenOrDuplicateTokensAreRejected(string text)
        =>Assert.Throws<TranslationProviderException>(()=>OfflineTextPlan.Create([new("a","dialogue",text,ProtectedPlaceholderPrefix:"__P_")]));

    [Fact]
    public void MissingAndEmptyOutputRejectWholeBatch()
    {
        var plan=OfflineTextPlan.Create([new("1","dialogue","Hello."),new("2","dialogue","Goodbye.")]);
        Assert.Throws<TranslationProviderException>(()=>plan.Restore(["你好。"]));
        Assert.Throws<TranslationProviderException>(()=>plan.Restore(["你好。",""]));
    }

    [Fact]
    public void PunctuationAndNumbersDoNotRequireInference()
    {
        var plan=OfflineTextPlan.Create([new("a","ui"," 123...\n中文 ")]);
        Assert.Empty(plan.Texts);
        Assert.Equal(" 123...\n中文 ",plan.Restore([])["a"]);
    }

    [Theory]
    [InlineData("Спросить телефон.")]
    [InlineData("Не стоит форсировать события.")]
    [InlineData("こんにちは")]
    [InlineData("안녕하세요")]
    public void HyPlansNonEnglishTextAndRestoresItsChineseResult(string source)
    {
        var plan = OfflineTextPlan.Create([new("menu-1", "menu", source)]);
        Assert.Equal(source, Assert.Single(plan.Texts));
        Assert.Equal("中文译文", plan.Restore(["中文译文"])["menu-1"]);
    }

    

    [Fact]
    public void MissingRuntimeFailsWithLocalizedActionableError()
    {
        using var directory=new TemporaryDirectory();
        var error=Assert.Throws<TranslationProviderException>(()=>OfflineTranslationProvider.ValidateSettings(new(),runtimeRoot:directory.Path));
        Assert.Equal("OFFLINE_MISSING_FILES",error.ErrorCode);
        Assert.True(UiStrings.Contains(error.Message));
    }
}
