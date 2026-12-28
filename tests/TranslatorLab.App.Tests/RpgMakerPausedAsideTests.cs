namespace TranslatorLab.App.Tests;

public sealed class RpgMakerPausedAsideTests
{
    [Theory]
    [InlineData(@"\.[...I tried to find the", @"\.……我试着找")]
    [InlineData("missing letter...]", "失踪的信件……")]
    [InlineData("missing letter...]", "……]")]
    [InlineData("come with me...]", "……]")]
    [InlineData("end of the road...]", "...]")]
    [InlineData("all around us...]", "all around us...]")]
    [InlineData("missing letter...]", "missing letter...]")]
    [InlineData(@"\.[I tried to find the missing letter]", @"\.我试着找丢失的信件")]
    public void MissingEdgesOrErasedEnglishTailsMustNotCountAsMachineTranslations(string text, string value)
    {
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(text, value, "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(text, value, "zh-CN", "ui"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(text, value, "es"));
    }

    [Theory]
    [InlineData(@"\.[...I tried to find the", @"\.[……我试着找")]
    [InlineData("missing letter...]", "失踪的信件……]")]
    [InlineData("John Smith...]", "John Smith...]")]
    [InlineData("please come to us...]", "请过来……]")]
    [InlineData("George...]", "George...]")]
    [InlineData("ah ha...]", "……]")]
    [InlineData("ah...]", "……]")]
    [InlineData(@"\V[2]...]", "……]")]
    [InlineData(@"\.[...file.png", @"\.文件")]
    [InlineData(@"[V001]", "编号")]
    public void IntactFragmentsNamesShortCriesAndVariablesAreNotDamaged(string text, string value) =>
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(text, value, "zh-CN"));

    [Theory]
    [InlineData(@"\.[Listen, we have to leave. We'll wait for you outside]")]
    [InlineData(@"\.[Are you ready? Let us cross the bridge]")]
    public void SentenceBreakCanIdentifyAnAsideEvenWithoutFinalPunctuation(string source)
    {
        var p = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.True(p.RpgNarration);
        Assert.Equal(new[] { @"\.[", "]" }, p.Tokens.Values);
        var text = source[3..^1];
        Assert.Contains(text, p.Text);
        Assert.Equal(source, RenPyTextProtector.Restore(p.Text, p));
        Assert.Equal(@"\.[准备好了吗？我们走吧]", RenPyTextProtector.Restore(
            p.Text.Replace(text, "准备好了吗？我们走吧"), p));
        foreach (var invalid in new[] { "", "[]", @"\V[3]", "<name>", "中]文", "中\n文" })
            Assert.Null(RenPyTextProtector.Restore(p.Text.Replace(text, invalid), p));
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN", "name"));
        Assert.False(RenPyTextProtector.Protect(source, renPySyntax: true).RpgNarration);
    }

    [Theory]
    [InlineData(@"[We have to go. Are you ready]")]
    [InlineData(@"\SE[We have to go. Are you ready]")]
    [InlineData(@"\.[We have to go. Are you ready]\CE[3]")]
    [InlineData(@"\.[We have to go. Are you ready.png]")]
    [InlineData(@"\.[We have to go. Are you ready now.ogg please]")]
    [InlineData(@"\.[We have to go. Are you [ready]]")]
    [InlineData(@"\.[We have to go. Are you \V[4]]")]
    [InlineData(@"\.[We have to go. Are you %1]")]
    [InlineData(@"\.[We have to go. Are you {ready}]")]
    [InlineData(@"\.[We have to go. Are you /ready]")]
    [InlineData(@"\.[We need to get across the bridge]")]
    [InlineData(@"\.[Green Valley. Moon River Lake Forest Trail]")]
    [InlineData(@"\.[We wait. You go]")]
    public void WaitAndBracketAloneCannotExposeMetadata(string source) =>
        Assert.False(RpgMakerTextSyntax.TryPausedAside(source, out _, out _));

    [Theory]
    [InlineData(@"\.[...They set off together at noon...]", @"\.[...]", "zh-CN")]
    [InlineData(@"\.[...They set off together at noon...]", @"\.[……！]", "zh-TW")]
    [InlineData(@"\[...They set off together at noon...].", @"\[。。。].", "zh-CN")]
    [InlineData(@"\.[...They set off together at noon...]a\.[...Take a different road home...]",
        @"\.[他们中午一起出发了。]a\.[...]", "zh-CN")]
    public void AnEllipsisCannotStandInForACompleteAside(string source,string value,string target)
    {
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, value, target));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, value, target, "description"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, value, "fr"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, value, target, "dialogue","ja"));
    }

    [Theory]
    [InlineData(@"\.[...]", @"\.[...]")]
    [InlineData(@"\.[...Go!...]", @"\.[！]")]
    [InlineData(@"\.[...I think I can go...]", @"\.[走！]")]
    [InlineData(@"\.[...I think I can go...]", @"\.[…Lee…]")]
    [InlineData(@"\.[...They found a painted heart...]", @"\.[♥]")]
    [InlineData(@"\.[...They walked home together\....]", @"\.[结伴回家\....]")]
    public void KeepPunctuationSourcesShortAnswersNamesAndDecorations(string source,string value)
        => Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source,value,"zh-CN"));

    [Theory]
    [InlineData("missing letter...]", "……]", "丢失的信……]")]
    [InlineData(@"\.[...They set off together at noon...]", @"\.[...]", @"\.[……他们中午一起出发……]")]
    public async Task OnlyBrokenMachineDialogueIsBackedUpAndRequeuedOnce(string text, string value, string corrected)
    {
        var dir = Directory.CreateTempSubdirectory("tlab-aside-cache-");
        var file = Path.Combine(dir.FullName, "translations.json");
        try
        {
            string Key(string kind, string context = "") => TranslationCache.Key("auto", "zh-CN", kind, context, text);
            var qualities = new Dictionary<string, TranslationResultQuality>
            {
                [Key("dialogue")] = TranslationResultQuality.MachineDraft,
                [Key("dialogue", "reviewed")] = TranslationResultQuality.Curated,
                [Key("dialogue", "final")] = TranslationResultQuality.CodexFinal,
                [Key("description")] = TranslationResultQuality.MachineDraft
            };
            var entries = qualities.Keys.ToDictionary(k => k, _ => value);
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                { version = 5, revision = 21, entries, qualities, rpgMakerTextSyntaxVersion = 2 });
            File.WriteAllBytes(file, bytes);
            Assert.True(new TranslationCache(file).TryGet("auto", "zh-CN", "dialogue", text, out _));
            var cache = new TranslationCache(file, repairRpgMakerText: true);
            Assert.Equal(1, cache.RejectedDraftErrorCount);
            Assert.False(cache.TryGet("auto", "zh-CN", "dialogue", text, out _));
            Assert.False(cache.CanPublishChapterLine("auto", "zh-CN", "dialogue", "", text, value));
            Assert.True(cache.Publish("auto", "zh-CN", "dialogue", "", text, corrected,
                TranslationResultQuality.MachineDraft, true).CandidateAccepted);
            await cache.SavePendingAsync(default);
            var reload = new TranslationCache(file, repairRpgMakerText: true);
            Assert.Equal(0, reload.RejectedDraftErrorCount);
            Assert.True(reload.TryGet("auto", "zh-CN", "dialogue", text, out var translated));
            Assert.Equal(corrected, translated);
            foreach (string context in new[] { "reviewed", "final" })
            {
                Assert.True(reload.TryGetEntry("auto", "zh-CN", "dialogue", context, text, out var retained));
                Assert.Equal(qualities[Key("dialogue", context)], retained.Quality);
                Assert.Equal(value, retained.Text);
            }
            Assert.True(reload.TryGet("auto", "zh-CN", "description", text, out _));
            var backup = Assert.Single(Directory.GetFiles(Path.Combine(dir.FullName, "language-repairs")));
            Assert.Equal(bytes, File.ReadAllBytes(backup));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void PairedAsidesKeepBothBodiesAndTheirSeparator()
    {
        const string text = @"\.[...Can we go home now?...]a\.[...Take the train back home!...]";
        const string output = @"\.[……能回家了吗？……]a\.[……坐火车回家吧！……]";
        var p = RenPyTextProtector.Protect(text, true);
        Assert.Equal(new[] { @"\.[", @"]a\.[", "]" }, p.Tokens.Values);
        var first = p.Text.Replace("...Can we go home now?...", "……能回家了吗？……");
        var result = first.Replace("...Take the train back home!...", "……坐火车回家吧！……");
        Assert.Equal(output, RenPyTextProtector.Restore(result, p));
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(text, RenPyTextProtector.Restore(first, p)!, "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(text, output, "zh-CN"));
        Assert.Null(RenPyTextProtector.Restore(result.Replace("……能回家了吗？……", ""), p));
        Assert.False(RpgMakerTextSyntax.TryPausedAside(text.Replace("]a", "]code"), out _, out _));
        Assert.False(RpgMakerTextSyntax.TryPausedAside(text.Replace("train", @"\C[3]"), out _, out _));
        Assert.False(RpgMakerTextSyntax.TryPausedAside(text.Replace("home!", "home.ogg!"), out _, out _));
        Assert.False(RpgMakerTextSyntax.TryPausedAside(@"\\[...Can we go home now?...]", out _, out _));
    }

    [Theory]
    [InlineData(@"\[...We can still get there...]", @"\[……我们还能赶到……]")]
    [InlineData(@"\.[...We can still get there...].", @"\.[……我们还能赶到……].")]
    [InlineData(@"\.[...We can still get there...]...]", @"\.[……我们还能赶到……]...]")]
    [InlineData(@"\.[...We can still get there...]", @"\.[……我们还能赶到……]")]
    [InlineData(@"\.[...We can...\.\.still get there?...]", @"\.[……我们……\.\.还能赶到吗？……]")]
    public void AsideProtectsTheExactWaitsAndOuterPunctuation(string source, string translated)
    {
        var p = RenPyTextProtector.Protect(source, true);
        Assert.True(p.RpgNarration);
        Assert.Contains("We can", p.Text);
        Assert.Equal(source, RenPyTextProtector.Restore(p.Text, p));
        var output = p.Text.Replace("...We can still get there...", "……我们还能赶到……")
            .Replace("...We can...", "……我们……").Replace("still get there?...", "还能赶到吗？……");
        Assert.Equal(translated, RenPyTextProtector.Restore(output, p));
        foreach (var token in p.Tokens.Keys)
            Assert.Null(RenPyTextProtector.Restore(output.Replace(token, ""), p));
        foreach (var bad in new[] { @"\.", @"\V[4]", "[", "]", "<b>", "\n" })
            Assert.Null(RenPyTextProtector.Restore(output.Replace("我们", "我们" + bad), p));
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN"));
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source.Replace("...]", "... ]"), "zh-TW"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, translated, "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN", "description"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN", "dialogue", "fr"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "fr"));
        Assert.False(RenPyTextProtector.Protect(source, renPySyntax: true).RpgNarration);
    }

    [Theory]
    [InlineData(@"\SE[...We can still get there...].")]
    [InlineData(@"\.[...We can still get there...]\CE[3]")]
    [InlineData(@"\.[...We can still get there.png...].")]
    [InlineData(@"\.[...We can still [go] there...].")]
    [InlineData(@"\.[...We can still \V[2] there...].")]
    [InlineData(@"\.[...We can still %1 there...].")]
    [InlineData(@"\.[...We can still {go} there...].")]
    [InlineData(@"\.[...We can still get there...]...].")]
    [InlineData(@"\.[...Alice May Green Rose...].")]
    public void OpaqueInputDoesNotGainAnAside(string text)
    {
        Assert.False(RpgMakerTextSyntax.TryPausedAside(text, out _, out _));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(text, text, "zh-CN"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitRunSurvivesChapterAndReload(bool mz)
    {
        var dir = Directory.CreateTempSubdirectory("tlab-aside-");
        var file = Path.Combine(dir.FullName, "translations.json");
        const string source = @"\.[...We can...\.\.still get there?...]";
        try
        {
            var cache = new TranslationCache(file, repairRpgMakerText: true);
            await using var owner = new TranslationCoordinator(cache, new OfflineTranslationProvider(), new AppSettings
            {
                SourceLanguage = "auto", TargetLanguage = "zh-CN",
                PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt3"
            });
            var entry = new CatalogEntry("dialogue", source, "event:show-text", "www/data/Map001.json",
                "$.events[1].pages[0].list[2].parameters[0]");
            owner.AttachChapters([entry], dir.FullName, mz ? GameEngineKind.RpgMakerMz : GameEngineKind.RpgMakerMv,
                (input, _, _, _, _) =>
                {
                    Assert.Equal("[V001]...We can...[V002]still get there?...[V003]", Assert.Single(input));
                    return Task.FromResult<IReadOnlyList<string>>(["[V001]……我们……[V002]还能赶到吗？……[V003]"]);
                });
            Assert.True(await owner.EnsureChapterAsync(0, default));
            await cache.SavePendingAsync(default);
            var reload = new TranslationCache(file, repairRpgMakerText: true);
            Assert.True(reload.TryGet("auto", "zh-CN", "dialogue", source, out var value));
            Assert.Equal(@"\.[……我们……\.\.还能赶到吗？……]", value);
        }
        finally
        {
            ChapterProgress.Clear(dir.FullName);
            dir.Delete(true);
        }
    }
}
