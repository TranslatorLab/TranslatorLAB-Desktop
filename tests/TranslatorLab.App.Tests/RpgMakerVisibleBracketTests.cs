namespace TranslatorLab.App.Tests;

public sealed class RpgMakerVisibleBracketTests
{
    [Theory]
    [InlineData((int)GameEngineKind.RpgMakerMv)]
    [InlineData((int)GameEngineKind.RpgMakerMz)]
    public async Task ProjectQueueSubmitsBareAndEmbeddedDescriptionsAndRestoresAmounts(int engine)
    {
        var folder = Directory.CreateTempSubdirectory("rpg-brackets-");
        try
        {
            CatalogEntry[] rows = [
                new("description", "[Restores 20% health]", "Items:description", "www/data/Items.json", "$[1].description"),
                new("description", "Tonic. [MP Recovery: 40%]", "Items:description", "www/data/Items.json", "$[2].description"),
            ];
            var settings = new AppSettings
            {
                SourceLanguage = "en", TargetLanguage = "zh-CN", PrimaryTranslationEngine = "offline",
                OfflineTranslationModel = "hy-mt3", SequentialTranslation = true, WorkerParallelism = 1
            };
            var cache = new TranslationCache(Path.Combine(folder.FullName, "translations.json"), repairRpgMakerText: true);
            await using var owner = new TranslationCoordinator(cache,
                new OfflineTranslationProvider(Path.Combine(folder.FullName, "no-runtime")), settings);
            owner.AttachChapters(rows, folder.FullName, (GameEngineKind)engine, submitGroup: (requests, _, finish, _, _, _) =>
            {
                var request = Assert.Single(requests);
                Assert.All(request.Contexts!, context => Assert.Equal("other", context.Kind));
                Assert.All(request.Texts, text => Assert.DoesNotContain("%", text));
                finish(0, request.Texts.Select(text => text.Replace("Restores ", "恢复").Replace(" health", "生命")
                    .Replace("Tonic.", "药水。").Replace("MP Recovery:", "魔力恢复：")).ToArray(), null);
                return Task.CompletedTask;
            });
            await TranslationRuntime.PretranslateProjectAsync(rows, owner, cache, settings, null, default);
            Assert.Equal(new TranslationGroupCount(2, 2, 0, 0), owner.TranslationGroups.Other);
            Assert.True(cache.TryGet("en", "zh-CN", "description", "", rows[0].Text, out var plain));
            Assert.Equal("[恢复20%生命]", plain);
            Assert.True(cache.TryGet("en", "zh-CN", "description", "", rows[1].Text, out var mixed));
            Assert.Equal("药水。 [魔力恢复： 40%]", mixed);
        }
        finally
        {
            ChapterProgress.Clear(folder.FullName);
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("[MP Recovery: 40%]", "MP Recovery:", "恢复魔力：", "[恢复魔力： 40%]")]
    [InlineData("[Cures Poison]", "Cures Poison", "解除中毒", "[解除中毒]")]
    [InlineData("[Max HP +30%]", "Max HP", "生命上限", "[生命上限 +30%]")]
    [InlineData("[DEF UP (Small)]", "DEF UP (Small)", "提升防御（小）", "[提升防御（小）]")]
    public void DescriptionReachesOfflinePlanWithFrameAndAmountsIntact(
        string source, string expected, string result, string destination)
    {
        var template = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        var plan = OfflineTextPlan.Create(
            [new("d", "description", template.Text, ProtectedPlaceholderPrefix: template.PlaceholderPrefix)],
            sourceLanguage: "en", targetLanguage: "zh-CN");
        Assert.Equal(expected, Assert.Single(plan.Texts));
        Assert.Equal(destination, RenPyTextProtector.Restore(plan.Restore([result])["d"], template));
        Assert.Equal(template.Tokens.Values, RenPyTextProtector.Protect(destination, rpgMakerSyntax: true).Tokens.Values);
    }

    [Fact]
    public void EmbeddedLabelsRemainSeparateFromEscapeArgumentsAndSurroundingText()
    {
        const string source = "Potion.\n\\C[2][Restores 20% health]\\C[0] [MP Regen Rate 3%UP] [DEF:10up] %1";
        var template = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Equal([@"\C[2]", "[", "20%", "]", @"\C[0]", "[", "3%", "]", "[", "10", "]", "%1"],
            template.Tokens.Values);
        var translated = template.Text.Replace("Potion.", "药水。").Replace("Restores ", "恢复")
            .Replace(" health", "生命").Replace("MP Regen Rate ", "魔力再生率").Replace("UP", "提升")
            .Replace("DEF:", "防御：").Replace("up", "增加");
        Assert.Equal("药水。\n\\C[2][恢复20%生命]\\C[0] [魔力再生率3%提升] [防御：10增加] %1",
            RenPyTextProtector.Restore(translated, template));
    }

    [Fact]
    public void EventHeadingKeepsItsOriginalCircledNumberAndSubsection()
    {
        const string source = "[Event Unlock Conditions ②-1]";
        var template = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Equal(["[", "②-1", "]"], template.Tokens.Values);
        Assert.Equal("[事件解锁条件 ②-1]",
            RenPyTextProtector.Restore(template.Text.Replace("Event Unlock Conditions", "事件解锁条件"), template));
    }

    [Theory]
    [InlineData("Battle Voice ON", "OFF", "战斗语音 开", "关")]
    [InlineData("Text Skip", "Text Hide", "跳过文本", "隐藏文本")]
    [InlineData("Displaying", "Temporarily Hiding Portraits", "显示", "暂时隐藏肖像")]
    [InlineData("Sound Effects", "Audio Settings", "音效", "音频设置")]
    public void ExplicitUiPairsPreserveTheSlashAndRejectTextOutsideTheLabel(
        string left, string right, string first, string second)
    {
        var source = $"[{left}/{right}]";
        var template = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Equal(["[", "/", "]"], template.Tokens.Values);
        var draft = template.Text.Replace(left, first).Replace(right, second);
        Assert.Equal($"[{first}/{second}]", RenPyTextProtector.Restore(draft, template));
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN"));
        Assert.Null(RenPyTextProtector.Restore("前缀" + draft, template));
        Assert.Null(RenPyTextProtector.Restore(draft + "后缀", template));
        Assert.Null(RenPyTextProtector.Restore(draft.Replace(second, second + "/资源"), template));
    }

    [Theory]
    [InlineData("[Special Item - Clock]", "Special Item - Clock", "特殊物品：时钟")]
    [InlineData("[Fishing Item]", "Fishing Item", "Angelzubehör")]
    [InlineData("[Audio Settings]", "Audio Settings", "Звук")]
    [InlineData(@"[4-Hit Combo]", "Hit Combo", "连击")]
    public void PlainLabelsCanBecomeSingleWords(string source, string label, string result)
    {
        var template = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Contains(label, template.Text);
        Assert.Equal(source.Replace(label, result), RenPyTextProtector.Restore(template.Text.Replace(label, result), template));
    }

    [Theory]
    [InlineData(@"\Plugin[Restores 20% health]")]
    [InlineData(@"\SE[Special Item]")]
    [InlineData(@"\n<[Special Item]>")]
    [InlineData(@"\C[4]\V[2]\N[3]")]
    [InlineData("[actor.name]")]
    [InlineData("[guest if ok else host]")]
    [InlineData("[player]")]
    [InlineData("[color red]")]
    [InlineData("[font Arial]")]
    [InlineData("[var player]")]
    [InlineData("[Audio Files/Custom Settings]")]
    [InlineData("[ui/Voice ON/OFF]")]
    [InlineData("[V001]")]
    [InlineData("[item + cost]")]
    [InlineData("[item_name]")]
    [InlineData("[foo = 'Special Item']")]
    [InlineData("[Open Settings.png]")]
    [InlineData("[img/Open Settings]")]
    [InlineData("[Open Settings %1]")]
    [InlineData("[Open Settings 20%d]")]
    [InlineData("[Open Settings {0}]")]
    [InlineData(@"[Restores \V[1] health]")]
    [InlineData("<tag value='[Special Item]'>")]
    public void UnknownKeysCommandsAndVariablesStayOpaque(string source)
    {
        var template = RenPyTextProtector.Protect(source, rpgMakerSyntax: true);
        Assert.Equal(source, string.Concat(template.Tokens.Values));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN"));
    }

    [Theory]
    [InlineData("恢复]额外[")]
    [InlineData("恢复]")]
    [InlineData(@"恢复\V[42]")]
    [InlineData("恢复%1")]
    [InlineData("恢复80%")]
    [InlineData("恢复{0}")]
    [InlineData("恢复<Wait>")]
    [InlineData("")]
    public void InvalidOrEmptyLabelsCannotEscapeTheFrameOrChangeAmounts(string damaged)
    {
        var template = RenPyTextProtector.Protect("[MP Recovery: 40%]", rpgMakerSyntax: true);
        Assert.Null(RenPyTextProtector.Restore(template.Text.Replace("MP Recovery:", damaged), template));
        Assert.Null(RenPyTextProtector.Restore(template.Text.Replace(template.Tokens.Keys.ElementAt(1), "90%"), template));
    }

    [Theory]
    [InlineData("[Restores 20% health]", "[Restores 20% health]")]
    [InlineData("Drink this. [MP Recovery: 40%]", "喝下它。[MP Recovery: 40%]")]
    [InlineData("Potion.\n[Cures Poison]", "药水。\n[Cures Poison]")]
    [InlineData(@"[DEF:10up]", "[DEF:10up]")]
    [InlineData("[Max HP +30%]", "[Max HP +30%]")]
    [InlineData("[Fastest Action][Ignores DEF]", "[最快行动][Ignores DEF]")]
    [InlineData(@"\C[3][Special Item - Clock]\C[0]", @"\C[3][Special Item - Clock]\C[0]")]
    public void UnchangedEnglishLabelsAreRejectedForGeneratedTranslations(string source, string translation)
    {
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, translation, "zh-CN"));
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleText(source, translation, "zh_CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, translation, "fr"));
        Assert.False(RpgMakerTextSyntax.HasLegacyProtectionResidue(source, translation, "zh-CN", 2));
    }

    [Fact]
    public void ExistingNarrationNamesAndOtherEnginesDoNotAcquireTheNewGuard()
    {
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket("[I am here.]", "[I am here.]", "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket("[John Smith]", "[John Smith]", "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket("[Will Smith]", "[Will Smith]", "zh-CN"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket("[HP Recovery: 20%]", "[生命恢复：20%]", "zh-CN"));
        const string label = "[Fishing Item]";
        Assert.Equal(label, Assert.Single(RenPyTextProtector.Protect(label).Tokens.Values));
        Assert.Equal(label, Assert.Single(RenPyTextProtector.Protect(label, renPySyntax: true).Tokens.Values));
    }
}
