using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class GameNameTerminologyTests
{
    private static AppSettings Settings(string source = "en", string target = "zh-CN") => new()
    {
        PrimaryTranslationEngine = "codex",
        SourceLanguage = source,
        TargetLanguage = target,
    };

    private static TranslationCache Cache() => new(System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "name-terminology-unused-" + Guid.NewGuid().ToString("N") + ".json"));

    private static void Put(TranslationCache cache, string source, string target,
        TranslationResultQuality quality = TranslationResultQuality.CodexFinal,
        string sourceLanguage = "en", string targetLanguage = "zh-CN", string kind = "name") =>
        cache.Publish(sourceLanguage, targetLanguage, kind, "scene:any", source, target, quality, replaceEqualQuality: true);

    private static TranslationRequestItem Item(string text, string speaker = "", string prefix = "") =>
        new("one", "dialogue", text, SpeakerDisplay: speaker, ProtectedPlaceholderPrefix: prefix);

    [Fact]
    public void SameTextQualityUpgradeIsVisibleWithoutRevisionChange()
    {
        var cache = Cache();
        Put(cache, "Anna", "安娜", TranslationResultQuality.MachineDraft);
        var revision = cache.Revision;
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(), [Item("Anna is here.")]));

        Put(cache, "Anna", "安娜");
        Assert.Equal(revision, cache.Revision);
        Assert.Equal(new GameNameTerm("Anna", "安娜"),
            Assert.Single(GameNameTerminology.Resolve(cache, Settings(), [Item("Anna is here.")])));
    }

    [Theory]
    [InlineData("auto", "zh-CN")]
    [InlineData("ja", "zh-CN")]
    [InlineData("zh-CN", "en")]
    [InlineData("en", "en-US")]
    [InlineData("en", "auto")]
    [InlineData("en", "")]
    public void UnsupportedDirectionsNeverQueryCache(string source, string target)
    {
        var result = GameNameTerminology.ResolveWithLookup(Settings(source, target), [Item("Anna")],
            _ => throw new InvalidOperationException("Unsupported language must not query the cache."));
        Assert.Empty(result);
    }

    [Fact]
    public void UsesExactLanguagePairNameKindAndTerminalQuality()
    {
        var cache = Cache();
        Put(cache, "Anna", "安娜", targetLanguage: "ja");
        Put(cache, "Betty", "贝蒂", kind: "dialogue");
        Put(cache, "Clara", "克拉拉", TranslationResultQuality.MachineDraft);
        Put(cache, "Diana", "戴安娜", TranslationResultQuality.Curated);
        var result = GameNameTerminology.Resolve(cache, Settings(), [Item("Anna, Betty, Clara, Diana.")]);
        Assert.Equal(new GameNameTerm("Diana", "戴安娜"), Assert.Single(result));

        Put(cache, "Anna", "アンナ", sourceLanguage: "en-US", targetLanguage: "ja");
        Assert.Equal("アンナ", Assert.Single(GameNameTerminology.Resolve(cache, Settings("en-US", "ja"), [Item("Anna")])).Target);
    }

    [Fact]
    public void ExactCaseAndWholeWordsDoNotDiscoverSubstrings()
    {
        var cache = Cache();
        Put(cache, "Anna", "安娜");
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(),
            [Item("Annabelle anna ANNA xAnna Anna2 Anna_name 安Anna Anna安 Anna's")]));
        Assert.Single(GameNameTerminology.Resolve(cache, Settings(), [Item("(Anna), hello.")]));
    }

    [Fact]
    public void SpeakerDisplayIsANameCandidateButSpeakerKeyIsNot()
    {
        var cache = Cache();
        Put(cache, "Anna", "安娜");
        Put(cache, "Betty", "贝蒂");
        var item = Item("Hello there.", "Anna") with { SpeakerKey = "Betty" };
        Assert.Equal("Anna", Assert.Single(GameNameTerminology.Resolve(cache, Settings(), [item])).Source);
    }

    [Theory]
    [InlineData("Will")]
    [InlineData("May")]
    [InlineData("Mark")]
    [InlineData("Hope")]
    [InlineData("Rose")]
    [InlineData("Grace")]
    [InlineData("Joy")]
    [InlineData("Dawn")]
    [InlineData("Summer")]
    [InlineData("Chase")]
    [InlineData("Hunter")]
    [InlineData("Mom")]
    [InlineData("Doctor")]
    [InlineData("Load")]
    [InlineData("Save")]
    [InlineData("She")]
    public void AmbiguousWordsAndRolesAreNotForcedEvenWhenCached(string source)
    {
        var cache = Cache();
        Put(cache, source, "已缓存译名");
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(), [Item(source, source)]));
    }

    [Fact]
    public void CompoundNamesAreAllowedAndLongestTermsComeFirst()
    {
        var cache = Cache();
        Put(cache, "Will Smith", "威尔·史密斯");
        Put(cache, "Anna", "安娜");
        Put(cache, "Anna Marie", "安娜·玛丽");
        Put(cache, "Anna Marie Smith", "安娜·玛丽·史密斯");
        var result = GameNameTerminology.Resolve(cache, Settings(), [Item("Anna Marie Smith met Will Smith. Anna returned.")]);
        Assert.Equal(["Anna Marie Smith", "Anna Marie", "Will Smith", "Anna"], result.Select(term => term.Source));
    }

    [Theory]
    [InlineData("Anna [player_name] Smith")]
    [InlineData("Anna {b} Smith")]
    [InlineData("Anna <b> Smith")]
    [InlineData("Anna __RPT_0000__ Smith")]
    [InlineData("Anna\nSmith")]
    public void DoesNotBuildACompoundAcrossVariablesTagsOrLineBoundaries(string text)
    {
        var cache = Cache();
        Put(cache, "Anna Smith", "安娜·史密斯");
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(), [Item(text)]));
    }

    [Theory]
    [InlineData("[Anna]")]
    [InlineData("{color=Anna}")]
    [InlineData("<span title='Anna'>")]
    [InlineData("__RPT_Anna__")]
    [InlineData("__RPT2_Anna__")]
    [InlineData("[value['Anna']]")]
    [InlineData("%(Anna)s")]
    [InlineData("{broken Anna")]
    public void DoesNotReadNamesInsideMarkupOrPlaceholders(string text)
    {
        var cache = Cache();
        Put(cache, "Anna", "安娜");
        Put(cache, "RPT", "伪造名");
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(), [Item(text)]));
    }

    [Theory]
    [InlineData("__RPT_0000__Alice__RPT_0001__", "__RPT_")]
    [InlineData("__RPT_0000__Alice", "__RPT_")]
    [InlineData("Alice__RPT_0000__", "__RPT_")]
    [InlineData("__RPT2_0000__Alice__RPT2_0001__", "__RPT2_")]
    [InlineData("§0000__Alice§0001__", "§")]
    public void FindsNamesImmediatelyAdjacentToCompleteProtectedTokens(string text, string prefix)
    {
        var cache = Cache();
        Put(cache, "Alice", "爱丽丝");
        var item = Item(text, prefix: prefix);
        Assert.Equal(new GameNameTerm("Alice", "爱丽丝"),
            Assert.Single(GameNameTerminology.Resolve(cache, Settings(), [item])));
        Assert.Equal(text, item.Text);
    }

    [Fact]
    public void RealProtectorCollisionNamespacePreservesVisibleNameCoverage()
    {
        var cache = Cache();
        Put(cache, "Alice", "爱丽丝");
        var protectedText = RenPyTextProtector.Protect("__RPT_ literal {b}Alice{/b}");
        Assert.NotEqual("__RPT_", protectedText.PlaceholderPrefix);
        Assert.Equal("Alice", Assert.Single(GameNameTerminology.Resolve(cache, Settings(),
            [Item(protectedText.Text, prefix: protectedText.PlaceholderPrefix)])).Source);
    }

    [Theory]
    [InlineData("Mary__RPT_0000__Jane")]
    [InlineData("Mary __RPT_0000__ Jane")]
    public void CompleteProtectedTokensNeverJoinACompoundName(string text)
    {
        var cache = Cache();
        Put(cache, "Mary Jane", "玛丽·简");
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(), [Item(text, prefix: "__RPT_")]));
    }

    [Theory]
    [InlineData("__RPT_0000__Annabelle__RPT_0001__")]
    [InlineData("__RPT_Anna__")]
    [InlineData("__RPT_0000Anna__")]
    public void TokenRecognitionDoesNotInventWordBoundariesInsideLongOrMalformedWords(string text)
    {
        var cache = Cache();
        Put(cache, "Anna", "安娜");
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(), [Item(text, prefix: "__RPT_")]));
    }

    [Theory]
    [InlineData("<b>安娜</b>")]
    [InlineData("安娜\" onmouseover=\"x")]
    [InlineData("[player]")]
    [InlineData("{b}安娜{/b}")]
    [InlineData("安娜&foo;")]
    [InlineData("__RPT_0000__")]
    [InlineData("安娜\n史密斯")]
    public void RejectsUnsafeCachedTargets(string target)
    {
        var cache = Cache();
        Put(cache, "Anna", target);
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(), [Item("Anna")]));
    }

    [Fact]
    public void CallerPlaceholderNamespaceCannotBecomeSourceOrTargetTerm()
    {
        var cache = Cache();
        Put(cache, "Anna", "安娜");
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(), [Item("Anna", prefix: "Anna")]));
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(), [Item("Anna", prefix: "安娜")]));
        Assert.Empty(GameNameTerminology.Resolve(cache, Settings(), [Item("§Anna", prefix: "§")]));
    }

    [Fact]
    public void CacheIsOnlyQueriedForTextCandidatesNeverEnumerated()
    {
        var queried = new List<string>();
        var result = GameNameTerminology.ResolveWithLookup(Settings(), [Item("Anna met Betty.")], source =>
        {
            queried.Add(source);
            Assert.Contains(source, new[] { "Anna", "Betty" });
            return new CachedTranslation(source == "Anna" ? "安娜" : "贝蒂", TranslationResultQuality.CodexFinal);
        });
        Assert.Equal(2, queried.Count);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void QueryAndReturnBudgetsAreBoundedAndRepeatedNamesAreQueriedOnce()
    {
        var input = string.Join(", ", Enumerable.Range(0, 900).Select(Name));
        var queries = 0;
        Assert.Empty(GameNameTerminology.ResolveWithLookup(Settings(), [Item(input)], _ => { queries++; return null; }));
        Assert.Equal(GameNameTerminology.MaximumQueries, queries);
        queries = 0;
        var result = GameNameTerminology.ResolveWithLookup(Settings(), [Item(input)], _ =>
        {
            queries++;
            return new CachedTranslation("测试译名", TranslationResultQuality.CodexFinal);
        });
        Assert.Equal(GameNameTerminology.MaximumTerms, result.Count);
        Assert.Equal(GameNameTerminology.MaximumTerms, queries);
        queries = 0;
        GameNameTerminology.ResolveWithLookup(Settings(), [Item("Anna Anna Anna", "Anna")], _ => { queries++; return null; });
        Assert.Equal(3, queries); // Anna, Anna Anna, Anna Anna Anna, each once.
    }

    [Fact]
    public void CandidatesNeverExceedFourWordsOrEightyCharacters()
    {
        var input = "Anna Betty Clara Diana Elena " + new string('Z', 81);
        GameNameTerminology.ResolveWithLookup(Settings(), [Item(input)], source =>
        {
            Assert.InRange(source.Length, 2, 80);
            Assert.InRange(source.Split(' ').Length, 1, 4);
            return null;
        });
    }

    private static string Name(int value) => "Name" + (char)('a' + value / 676)
        + (char)('a' + value / 26 % 26) + (char)('a' + value % 26);
}
