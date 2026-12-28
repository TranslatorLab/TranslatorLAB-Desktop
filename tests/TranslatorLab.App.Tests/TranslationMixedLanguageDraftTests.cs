namespace TranslatorLab.App.Tests;

public sealed class TranslationMixedLanguageDraftTests
{
    private const string Narrative = "After the morning rain, a stream of water ran from the hill into our garden.";
    private const string Paragraph = Narrative + " The gate was stuck, so we walked around the house to check the road. " +
        "By then, three neighbors had already started to move branches away from the entrance.";

    [Theory]
    [InlineData(Narrative, Narrative)]
    [InlineData(Narrative, "After a rain shower, the water flowed down the hill and entered our garden.")]
    [InlineData(Paragraph, "The gate would not open and our neighbors had already begun clearing the road.")]
    [InlineData(Paragraph, "- W-We go...")]
    [InlineData("{i}[party[leader]!q] " + Narrative + "{/i}",
        "{i}[party[leader]!q] The water came down from the hill and flowed into the garden.{/i}")]
    public void RejectsEnglishParagraphsEvenAfterRephrasing(string source, string translation)
    {
        Assert.True(TranslationCache.HasDefiniteDraftError("en", "zh-CN", "dialogue", source, translation));
        Assert.True(TranslationCache.HasDefiniteDraftError("auto", "zh-TW", "dialogue", source, translation));
    }

    private const string Tail = " carry those heavy travel bottles back inside a bag, -haha!-";

    [Fact]
    public void LongLowercaseReplyCopiedAfterOneCorruptWord()
    {
        Assert.True(TranslationCache.HasDefiniteDraftError("en","zh-CN","dialogue","C'mon, please. If we leave now, we can still reach the station before dark.","C'mon, please. If we hurry, we can still reach the station before dark."));
        Assert.True(TranslationCache.HasDefiniteDraftError("en","zh-CN","dialogue","Better"+Tail,"B'mon,"+Tail));
        Assert.True(TranslationCache.HasDefiniteDraftError("auto","zh-TW","dialogue","Better"+Tail,"B'mon,"+Tail));
        Assert.False(TargetLanguageValidation.HasUnexpectedDraftLanguage("en","zh-CN","ui","Better"+Tail,"B'mon,"+Tail));
        foreach (var suffix in new[] { " carry those heavy bottles back inside a bag, -haha!-",
                     Tail.Replace("travel","Travel"), Tail.Replace("inside","https://inside"),
                     Tail.Replace("bottles","buttons"), Tail.Replace("heavy","[heavy]"),
                     " carry carry carry carry carry carry carry carry carry carry, -haha!-" })
            Assert.False(TargetLanguageValidation.HasUnexpectedDraftLanguage("en","zh-CN","dialogue",
                "Better"+suffix,"B'mon,"+suffix));
        Assert.False(TargetLanguageValidation.HasUnexpectedDraftLanguage("en","zh-CN","dialogue",
            "Better"+Tail,"B'mon,"+Tail.Replace("bag","box")));
        Assert.False(TargetLanguageValidation.HasUnexpectedDraftLanguage("en","zh-CN","dialogue",
            "Better"+Tail,"去吧"+Tail));
    }

    [Theory]
    [InlineData("en", "zh-CN", "menu")]
    [InlineData("en", "zh-CN", "ui")]
    [InlineData("en", "zh-CN", "script")]
    [InlineData("auto", "zh-TW", "name")]
    [InlineData("fr", "zh-CN", "dialogue")]
    [InlineData("auto", "en", "dialogue")]
    public void ParagraphTestIsScopedToEnglishDialogueForChinese(string language, string target, string kind) =>
        Assert.False(TargetLanguageValidation.HasUnexpectedDraftLanguage(language, target, kind, Paragraph, Narrative));

    [Theory]
    [InlineData(Paragraph, "“After the morning rain”指清晨的雨后。")]
    [InlineData(Paragraph, "J. A. Carter and the Royal Academy of the Arts in London")]
    [InlineData(Paragraph, "The Legend of the Last Guardian of the Lost City of Gold")]
    [InlineData(Paragraph, "A.B.C. D.E.F. G.H.I. U.S.A.")]
    [InlineData(Paragraph, "Ah, ha ha ha ha! Hmm, oh, oh, oh, uh, ha, ha!")]
    [InlineData(Paragraph, "W-Will...")]
    [InlineData(Paragraph, "A-Bolt...")]
    [InlineData(Paragraph, "...")]
    [InlineData(Paragraph, ".... [narrator] ...")]
    [InlineData(Narrative, "- W-We go...")]
    [InlineData("If you need to switch to the next tab press the right arrow key.", Narrative)]
    [InlineData("Are you sure you want to overwrite the previous save in this slot?", Narrative)]
    [InlineData("Copy the files from the old folder into the new one in C:\\data.", Narrative)]
    [InlineData("https://example.test/path/to/the/page " + "[the_great_story] OK.", Narrative)]
    [InlineData("{i}[hero] " + Narrative + "{/i}", "{i}[other] " + Narrative + "{/i}")]
    [InlineData("I thought you said the parcel would arrive on Friday.",
        "I thought you said the package would arrive on Friday.")]
    public void PreservesProperNounsShortLinesAndTechnicalText(string source, string translation) =>
        Assert.False(TargetLanguageValidation.HasUnexpectedDraftLanguage("en", "zh-CN", "dialogue", source, translation));

    [Theory]
    [InlineData("ui", "地图、风景 및여행지 사진\n{size=20}等级 > 14，区域 > 9{/size}")]
    [InlineData("menu", "地圖及風景및여행지 사진")]
    [InlineData("ui", "地图、风景 및 여행지 사진 {size=18}区域 2{/size}")]
    [InlineData("dialogue", "地图更新了，지도 업데이트를 확인하세요。")]
    [InlineData("menu", "画廊 및 여행지 사진")]
    public void RejectsANewKoreanClauseWithinChineseDrafts(string kind, string translation)
    {
        Assert.True(TranslationCache.HasDefiniteDraftError("auto", "zh-CN", kind, "Maps and photographs", translation));
        Assert.True(TranslationCache.HasDefiniteDraftError("en", "zh-TW", kind, "Maps and photographs", translation));
    }

    [Theory]
    [InlineData("ui", "Maps or photographs", "地图 및여행지 사진")]
    [InlineData("ui", "Maps and photographs", "地图「및여행지 사진」")]
    [InlineData("ui", "Maps and photographs", "地图{font=및여행지 사진.ttf}风景{/font}")]
    [InlineData("ui", "Maps and photographs", "地图 및민 수")]
    [InlineData("ui", "Maps and photographs", "地图 김및여행지 사진")]
    [InlineData("ui", "Maps and 사진", "地图 및여행지 사진")]
    [InlineData("ui", "Maps [and] photographs", "地图 및여행지 사진")]
    [InlineData("name", "Studio", "工作室 및 여행지 사진")]
    [InlineData("ui", "Gallery 및 여행지 사진", "画廊 및 여행지 사진")]
    [InlineData("dialogue", "The guests arrived.", "来宾有박지민 이민준 김하준。")]
    [InlineData("dialogue", "Min arrived.", "小敏（박지민）到了。")]
    [InlineData("dialogue", "Quote the notice.", "他说“지도 업데이트를 확인하세요”。")]
    [InlineData("ui", "Gallery", "{font=및 여행지 사진.ttf}画廊{/font}")]
    [InlineData("ui", "Gallery", "画廊 [data['및 여행지 사진']]")]
    public void PreservesNamesQuotationsControlsAndBilingualSources(string kind, string source, string translation) =>
        Assert.False(TargetLanguageValidation.HasUnexpectedDraftLanguage("en", "zh-CN", kind, source, translation));
}
