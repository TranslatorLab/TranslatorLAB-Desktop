using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RpgMakerAngleDialogueTests : IDisposable
{
    private const string Body = "Please wait here until the train arrives.";
    private const string Source = "<" + Body + ">";
    private const string Translation = "<请在这里等到火车到站。>";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("tlab-rpg-angle-");
    private string CachePath => Path.Combine(_folder.FullName, "translations.json");

    public void Dispose()
    {
        ChapterProgress.Clear(_folder.FullName);
        _folder.Delete(recursive: true);
    }

    [Fact]
    public void StandaloneProseReachesTheModelAndReturnsInsideTheOriginalFrame()
    {
        var original = RenPyTextProtector.Protect(Source, rpgMakerSyntax: true);
        Assert.Equal(new[] { "<", ">" }, original.Tokens.Values);
        var plan = OfflineTextPlan.Create(
            [new("line", "dialogue", original.Text, ProtectedPlaceholderPrefix: original.PlaceholderPrefix)],
            sourceLanguage: "en", targetLanguage: "zh-CN");
        Assert.Equal(Body, Assert.Single(plan.Texts));
        var masked = plan.Restore([Translation[1..^1]])["line"];
        Assert.Equal(Translation, RenPyTextProtector.Restore(masked, original));
        Assert.Null(RenPyTextProtector.Restore("前缀" + masked, original));
        Assert.Null(RenPyTextProtector.Restore(masked + "后缀", original));
        foreach (var injected in new[] { "", "插入><标签", "script alert", "color=red", @"插入\V[4]", "插入%1", "插入{0}", "添加\n换行" })
            Assert.Null(RenPyTextProtector.Restore(original.Text.Replace(Body, injected), original));
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(Source, Source, "zh-CN"));
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleText(Source, Source, "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(Source, Translation, "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(Source, Source, "fr"));
    }

    [Theory]
    [InlineData("<WordWrap>")]
    [InlineData("<plugin please wait here until the train arrives.>")]
    [InlineData("<Please wait here until the train arrives at 12.>")]
    [InlineData("<mood:red>")]
    [InlineData("<actor name='Please wait here until the train arrives.'>")]
    [InlineData("<Please wait here for %1 to arrive.>")]
    [InlineData(@"<Please wait here for \N[2] to arrive.>")]
    [InlineData("<Please wait here for [player] to arrive.>")]
    [InlineData("<img/pictures/Please wait here until the train arrives.png>")]
    public void PluginTagsAssetsAndFormatFieldsStayOpaque(string source)
    {
        var original = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Equal(source, Assert.Single(original.Tokens.Values));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN"));
    }

    [Fact]
    public void EmbeddedTagsShortExclamationsAndOtherEnginesKeepTheirExistingBehavior()
    {
        var embedded = RenPyTextProtector.Protect("Before " + Source + " after.", rpgMakerSyntax: true);
        Assert.Equal(Source, Assert.Single(embedded.Tokens.Values));
        var shortLine = RenPyTextProtector.Protect(@"<Cheers!>\SE[Applause1]", rpgMakerSyntax: true);
        Assert.Contains("Cheers!", shortLine.Text);
        Assert.Equal(@"<干杯！>\SE[Applause1]",
            RenPyTextProtector.Restore(shortLine.Text.Replace("Cheers!", "干杯！"), shortLine));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket("<Cheers!>", "<Cheers!>", "zh-CN"));
        foreach (bool renPy in new[] { false, true })
        {
            var opaque = RenPyTextProtector.Protect(Source, renPySyntax: renPy);
            Assert.Equal(Source, Assert.Single(opaque.Tokens.Values));
            Assert.Equal(Source, RenPyTextProtector.Restore(opaque.Text, opaque));
        }
    }

    [Theory]
    [InlineData("请在这里等火车到站。", true)]
    [InlineData("多出<WordWrap>标签。", false)]
    [InlineData("混入[V001]。", false)]
    [InlineData("color=red", false)]
    [InlineData(Body, false)]
    public async Task LocalStoryFramesStayOutsideTheModelAndRejectInvalidWholeChapters(string reply, bool valid)
    {
        var cache = new TranslationCache(CachePath, repairRpgMakerText: true);
        await using var owner = new TranslationCoordinator(cache, new OfflineTranslationProvider(),
            new AppSettings { SourceLanguage = "auto", TargetLanguage = "zh-CN", WorkerParallelism = 1,
                PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt3" });
        var rows = new[] { "Hello.", Source }.Select((text, i) => new CatalogEntry("dialogue", text,
            "event:show-text", "data/Map001.json", $"$.events[1].pages[0].list[{i}].parameters[0]")).ToArray();
        bool called = false;
        owner.AttachChapters(rows, _folder.FullName, GameEngineKind.RpgMakerMz, rolling:
            (inputs, _, complete, _, _, _, _) =>
            {
                Assert.Equal(new[] { "Hello.", Body }, Assert.Single(inputs).Texts);
                called = true;
                complete(0, ["你好。", reply], null);
                return Task.CompletedTask;
            });
        await owner.RunCatalogGroupsAsync([0], [], false, (_, _) => {}, default);
        Assert.True(called);
        Assert.Equal(valid, cache.TryGet("auto", "zh-CN", "dialogue", "Hello.", out _));
        Assert.Equal(valid, cache.TryGet("auto", "zh-CN", "dialogue", Source, out var result));
        if (valid) Assert.Equal("<" + reply + ">", result);
    }

    [Fact]
    public async Task CorrectionsCanShortenDialogueButNeverRemoveItsFrameOrInjectTags()
    {
        using var lease = TranslationRuntime.AcquireWriterLease(_folder.FullName);
        var cache = new TranslationCache(CachePath, repairRpgMakerText: true);
        using var progress = new TranslationProgressTracker(cache, "en", "zh-CN");
        progress.Observe("dialogue", "", Source);
        var view = progress.Details("");
        view.AttachCorrectionWriter(lease);
        const TranslationLineGroup group = TranslationLineGroup.StoryLines;
        var line = Assert.Single(view.ReadLines(group).Items);
        foreach (var bad in new[] { "稍等。", "<晚点见><br>", "<script alert>", @"<等\V[1]。>", "<   >" })
        {
            var ex = await Assert.ThrowsAsync<TranslationCorrectionException>(
                () => view.SaveCorrectionAsync(group, 0, line, bad, default));
            Assert.Equal(TranslationCorrectionError.Controls, ex.Error);
        }
        await view.SaveCorrectionAsync(group, 0, line, "<请等一下，火车快到了。>", default);
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", Source, out var saved));
        Assert.Equal("<请等一下，火车快到了。>", saved);
    }

    [Theory]
    [InlineData("<We're almost at the old train station~!>", "我们快到老车站了！")]
    [InlineData("<...W-Wait! Stop! It's not the right train...!!>", "……等一下！停下！这趟车不对！")]
    [InlineData("<A crowd of travelers on the platform~!>", "站台上有一群旅客！")]
    [InlineData(@"<Look, it's the 54th train to reach the station!>\SE[Bell1]\CE[504]", "快看，这是第54辆进站的火车！")]
    public void ContractionsAndOrdinalsKeepClosingEffectsOutOfTheBody(string source, string translated)
    {
        Assert.True(RpgMakerTextSyntax.TryAngleNarration(source, out var start, out var end));
        var p = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Equal(new[] { "<", source[end..] }, p.Tokens.Values);
        Assert.Equal(source, RenPyTextProtector.Restore(p.Text, p));
        var draft = p.Text.Replace(source[start..end], translated);
        var output = "<" + translated + source[end..];
        Assert.Equal(output, RenPyTextProtector.Restore(draft, p));
        Assert.True(RpgMakerTextSyntax.MatchesAngle(source, output));
        Assert.False(RpgMakerTextSyntax.MatchesAngle(source, output + @"\CE[2]"));
        Assert.False(RpgMakerTextSyntax.MatchesAngle(source, "<" + translated + "8" + source[end..]));
        if (source.Contains("54th"))
        {
            Assert.Null(RenPyTextProtector.Restore(draft.Replace("54", "45"), p));
            Assert.False(RpgMakerTextSyntax.MatchesAngle(source, output.Replace("504", "506")));
            Assert.False(RpgMakerTextSyntax.MatchesAngle(source, output.Replace(@"\SE[Bell1]", "")));
        }
    }

    [Theory]
    [InlineData("<A href to the nearest platform now~!>")]
    [InlineData("<a href='link'>Please wait here until the train arrives.</a>")]
    [InlineData("<The train really should arrive at 10:45.>")]
    [InlineData("<The 12th and 14th trains should arrive here soon.>")]
    [InlineData(@"<Please wait here until the train arrives.>\CE[37]")]
    [InlineData(@"<Please wait here until the train arrives.>\SE[../file]")]
    [InlineData(@"<Please wait here until the train arrives.>\SE[Bell]\CE[one]")]
    [InlineData(@"<Please wait here until the train arrives.>\SE[Bell]\CE[1]extra")]
    public void UnrecognizedOrUnsafeAngleFramesCannotOptIntoNarration(string source)
    {
        Assert.False(RpgMakerTextSyntax.TryAngleNarration(source, out _, out _));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN"));
    }

    [Fact]
    public async Task EffectCorrectionRetainsBothEscapeArgumentsAndTheOrdinalValue()
    {
        const string effect = @"\SE[Bell1]\CE[504]";
        const string source = "<Look, it's the 54th train to reach the station!>" + effect;
        const string result = "<这是第54辆进站的火车！>" + effect;
        using var lease = TranslationRuntime.AcquireWriterLease(_folder.FullName);
        var cache = new TranslationCache(CachePath, repairRpgMakerText: true);
        using var progress = new TranslationProgressTracker(cache, "en", "zh-CN");
        progress.Observe("dialogue", "", source);
        var view = progress.Details("");
        view.AttachCorrectionWriter(lease);
        const TranslationLineGroup group = TranslationLineGroup.StoryLines;
        var line = Assert.Single(view.ReadLines(group).Items);
        foreach (var bad in new[] { result.Replace("54", "9"), result.Replace("504", "503"),
            result.Replace("Bell1", "Bell2"), result.Replace(effect, "") })
        {
            var ex = await Assert.ThrowsAsync<TranslationCorrectionException>(
                () => view.SaveCorrectionAsync(group, 0, line, bad, default));
            Assert.Equal(TranslationCorrectionError.Controls, ex.Error);
        }
        await view.SaveCorrectionAsync(group, 0, line, result, default);
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", source, out var saved));
        Assert.Equal(result, saved);
    }

    [Fact]
    public void DraftGuardDoesNotChangeHumanEditsOrUnrelatedKindsAndLanguages()
    {
        var cache = new TranslationCache(CachePath, repairRpgMakerText: true);
        Assert.True(cache.Publish("en", "zh-CN", "dialogue", "", Source, Source,
            TranslationResultQuality.Curated, true).CandidateAccepted);
        Assert.False(cache.Publish("en", "zh-CN", "dialogue", "", Source, Source,
            TranslationResultQuality.MachineDraft, true).CandidateAccepted);
        Assert.True(cache.TryGetEntry("en", "zh-CN", "dialogue", "", Source, out var retained));
        Assert.Equal(TranslationResultQuality.Curated, retained.Quality);
        Assert.Equal(Source, retained.Text);
        Assert.True(cache.CanPublishChapterLine("en", "zh-CN", "description", "", Source, Source));
        Assert.True(cache.CanPublishChapterLine("fr", "zh-CN", "dialogue", "", Source, Source));
        Assert.True(cache.CanPublishChapterLine("en", "fr", "dialogue", "", Source, Source));
        Assert.False(cache.CanPublishChapterLine("auto", "zh-TW", "dialogue", "", Source, Source));
    }

    [Fact]
    public async Task VersionTwoDraftIsBackedUpAndRequeuedOnlyForRpgDialogue()
    {
        static string Key(string kind, string context = "") =>
            TranslationCache.Key("en", "zh-CN", kind, context, Source);
        var qualities = new Dictionary<string, TranslationResultQuality>
        {
            [Key("dialogue")] = TranslationResultQuality.MachineDraft,
            [Key("dialogue", "reviewed")] = TranslationResultQuality.Curated,
            [Key("dialogue", "final")] = TranslationResultQuality.CodexFinal,
            [Key("description")] = TranslationResultQuality.MachineDraft
        };
        var entries = qualities.Keys.ToDictionary(key => key, _ => Source);
        var raw = JsonSerializer.SerializeToUtf8Bytes(new
            { version = 5, revision = 21, entries, qualities, rpgMakerTextSyntaxVersion = 2 });
        File.WriteAllBytes(CachePath, raw);
        var backups = Path.Combine(_folder.FullName, "language-repairs");
        var ordinary = new TranslationCache(CachePath);
        Assert.True(ordinary.TryGet("en", "zh-CN", "dialogue", Source, out var untouched));
        Assert.Equal(Source, untouched);
        Assert.False(Directory.Exists(backups));

        var cache = new TranslationCache(CachePath, repairRpgMakerText: true);
        Assert.Equal(1, cache.RejectedDraftErrorCount);
        Assert.Equal(raw, File.ReadAllBytes(CachePath));
        var backup = Assert.Single(Directory.GetFiles(backups));
        Assert.Equal(raw, File.ReadAllBytes(backup));
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", Source, out _));
        Assert.False(cache.CanPublishChapterLine("en", "zh-CN", "dialogue", "", Source, Source));
        Assert.False(cache.Publish("en", "zh-CN", "dialogue", "", Source, Source,
            TranslationResultQuality.MachineDraft, true).CandidateAccepted);
        Assert.True(cache.Publish("en", "zh-CN", "dialogue", "", Source, Translation,
            TranslationResultQuality.MachineDraft, true).CandidateAccepted);
        Assert.False(cache.Publish("en", "zh-CN", "dialogue", "", Source, Source,
            TranslationResultQuality.MachineDraft, true).CandidateAccepted);
        await cache.SavePendingAsync(default);

        var reopened = new TranslationCache(CachePath, repairRpgMakerText: true);
        Assert.Equal(0, reopened.RejectedDraftErrorCount);
        Assert.Equal(backup, Assert.Single(Directory.GetFiles(backups)));
        Assert.Equal(raw, File.ReadAllBytes(backup));
        Assert.True(reopened.TryGet("en", "zh-CN", "dialogue", Source, out var value));
        Assert.Equal(Translation, value);
        foreach (var context in new[] { "reviewed", "final" })
        {
            Assert.True(reopened.TryGetEntry("en", "zh-CN", "dialogue", context, Source, out var existing));
            Assert.Equal(Source, existing.Text);
            Assert.Equal(qualities[Key("dialogue", context)], existing.Quality);
        }
        Assert.True(reopened.TryGet("en", "zh-CN", "description", Source, out var description));
        Assert.Equal(Source, description);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MapEventLineReachesTheChapterWithBothDelimitersProtected(bool mz)
    {
        var engine = mz ? GameEngineKind.RpgMakerMz : GameEngineKind.RpgMakerMv;
        var data = Directory.CreateDirectory(Path.Combine(_folder.FullName, mz ? "data" : "www/data"));
        var command = new { code = 401, parameters = new[] { Source } };
        var map = new { events = new[] { new { pages = new[] { new { list = new[] { command } } } } } };
        File.WriteAllBytes(Path.Combine(data.FullName, "Map001.json"), JsonSerializer.SerializeToUtf8Bytes(map));
        var rows = new GameTextCatalogScanner().ScanDirectory(_folder.FullName, engine);
        var line = Assert.Single(rows);
        Assert.Equal("dialogue", line.Kind);
        Assert.Equal(Source, line.Text);
        var cache = new TranslationCache(CachePath, repairRpgMakerText: true);
        await using var owner = new TranslationCoordinator(cache,
            new OfflineTranslationProvider(Path.Combine(_folder.FullName, "no-runtime")),
            new AppSettings { SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1,
                PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt3" });
        int calls = 0;
        owner.AttachChapters(rows, _folder.FullName, engine, (input, _, _, _, _) =>
        {
            calls++;
            Assert.Equal("[V001]" + Body + "[V002]", Assert.Single(input));
            return Task.FromResult<IReadOnlyList<string>>(["[V001]" + Translation[1..^1] + "[V002]"]);
        });
        Assert.True(await owner.EnsureChapterAsync(0, default));
        Assert.Equal(1, calls);
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", Source, out var saved));
        Assert.Equal(Translation, saved);
        Assert.False(cache.TryGet("en", "zh-CN", "dialogue", Body, out _));
    }
}
