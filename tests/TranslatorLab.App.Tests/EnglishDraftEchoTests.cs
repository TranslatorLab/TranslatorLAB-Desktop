using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class EnglishDraftEchoTests
{
    [Theory]
    [InlineData("-Sigh-... W-where...?")]
    [InlineData("-gasp-… H-how…?")]
    [InlineData("D-Did I leave...?")]
    [InlineData("C-can you help me?")]
    public void CopiedHesitantQuestionsAreStillDialogue(string text)
    {
        Assert.True(TranslationCache.HasDefiniteDraftError("en","zh-CN","dialogue",text,text));
        Assert.True(TranslationCache.HasDefiniteDraftError("auto","zh-TW","dialogue",text,text));
        Assert.False(TranslationCache.HasDefiniteDraftError("ja","zh-CN","dialogue",text,text));
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","fr","dialogue",text,text));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","name",text,text));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","dialogue",text,"-Sigh-... 在、在哪里？"));
    }

    [Theory]
    [InlineData("-Sigh-... W-Will...?")]
    [InlineData("-NPC-... W-WHO...?")]
    [InlineData("-Erin-... E-Erin...?")]
    [InlineData("W-where?")]
    [InlineData("-Sigh-... A-where...?")]
    [InlineData("D-Did I press Ctrl?")]
    [InlineData("C-Can you [name]?")]
    [InlineData("W-Wait...")]
    [InlineData("-Sigh-... H-ha...?")]
    public void KeepNamesControlsAndBriefVocalizations(string text) =>
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","dialogue",text,text));

    [Fact]
    public async Task CopiedQuestionUnderReviewOnlyInvalidatesMachineDrafts()
    {
        var tmp=Directory.CreateTempSubdirectory("tl-question-");
        try
        {
            var path=Path.Combine(tmp.FullName,"translations.json");
            const string draft="-Sigh-... W-where...?",edit="C-can you help me?";
            string Key(string text) => TranslationCache.Key("en","zh-CN","dialogue",text);
            var entries=new Dictionary<string,string> { [Key(draft)]=draft,[Key(edit)]=edit };
            var qualities=new Dictionary<string,int> { [Key(draft)]=0,[Key(edit)]=200 };
            var raw=JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=1,entries,qualities});
            File.WriteAllBytes(path,raw);
            var cache=new TranslationCache(path);
            Assert.False(cache.TryGet("en","zh-CN","dialogue",draft,out _));
            Assert.True(cache.TryGet("en","zh-CN","dialogue",edit,out var kept));
            Assert.Equal(edit,kept);
            await cache.SavePendingAsync(default);
            Assert.Contains(Directory.EnumerateFiles(tmp.FullName,"*",SearchOption.AllDirectories),
                file=>file!=path && File.ReadAllBytes(file).SequenceEqual(raw));
            Assert.Equal(0,new TranslationCache(path).RejectedDraftErrorCount);
        }
        finally { tmp.Delete(true); }
    }

    private static readonly string[] Echoes =
    [
        "Wait for the morning train.",
        "Take the last ferry home.",
        "Watch the corner for me.",
        "Keep the lantern burning.",
        "Keep the ladder steady.",
        "Pack the spare blankets.",
        "Send the captain upstairs."
    ];

    private static (string Source, string Target) Echo(int i) => (Echoes[i], Echoes[i]);

    [Fact]
    public void NearCopiesWithDashEndingsAndMediumRepliesSurviveIndividualValidationOnly()
    {
        const string source = "Maybe we can travel by train before the station closes for the night-";
        const string target = "We can travel by train before the station closes for the evening—";
        var lines = Enumerable.Range(0,4).Select(Echo).Append((source,target)).ToArray();
        Assert.False(TargetLanguageValidation.HasUnexpectedDraftLanguage("auto","zh-CN","dialogue",source,target));
        Assert.Equal(5,TargetLanguageValidation.EnglishDraftCluster(lines).Distinct().Count());
    }

    [Fact]
    public void FourIndependentNeighboursAreRequiredWithinOriginalOffsets()
    {
        var lines = Enumerable.Range(0,4).Select(Echo).ToList();
        lines.AddRange(Enumerable.Repeat(("Wait for the morning train!", "Wait for the morning train!"), 6));
        lines.AddRange(Enumerable.Repeat(("",""),39));
        lines.Add(Echo(4));
        Assert.DoesNotContain(Echoes[0],TargetLanguageValidation.EnglishDraftCluster(lines));
        lines.RemoveAt(10);
        Assert.Contains(Echoes[0],TargetLanguageValidation.EnglishDraftCluster(lines));
    }

    [Theory]
    [InlineData("I need help.")]
    [InlineData("The Royal Silver Express.")]
    [InlineData("Take the ferry to Brighton.")]
    [InlineData("Look for the GPS signal.")]
    [InlineData("Read the English message.")]
    [InlineData("Listen to the song lyrics.")]
    [InlineData("Press the button again.")]
    [InlineData("Look for the [actor] again.")]
    [InlineData("Take the {i}last{/i} train.")]
    [InlineData("Read the 'letter from home'.")]
    [InlineData("Read the “letter from home”.")]
    [InlineData("Wait for the train")]
    [InlineData("Take the train at 11.")]
    public void ProtectsShortRepliesNamesControlsAndQuotedText(string text)
    {
        var lines = Enumerable.Range(0,5).Select(Echo).Append((text,text)).ToArray();
        Assert.DoesNotContain(text,TargetLanguageValidation.EnglishDraftCluster(lines));
    }

    [Theory]
    [InlineData("Keep this lantern for the night.", "The night lantern this keep for.")]
    [InlineData("Keep the lantern burning.", "Keep the lantern bright.")]
    [InlineData("Keep the lantern burning.", "让灯笼一直亮着。")]
    [InlineData("Keep the lantern burning.", "Keep the Lantern Burning.")]
    public void UnrelatedOrPartialEnglishIsNotEvidence(string source,string target)
    {
        var lines = Enumerable.Range(0,4).Select(Echo).ToArray();
        lines[^1]=(source,target);
        Assert.Empty(TargetLanguageValidation.EnglishDraftCluster(lines.Append(Echo(4)).ToArray()));
    }

    [Theory]
    [InlineData("en","zh-CN")]
    [InlineData("auto","zh-TW")]
    public void QuarantineDoesNotCountChoicesOrCuratedRowsAndNeverWritesTheLibrary(string source,string target)
    {
        var tmp = Directory.CreateTempSubdirectory("tl-echo-");
        try
        {
            var file = Path.Combine(tmp.FullName,"translations.json");
            var layer = RenPyNativeLanguageContext.Scope("","");
            var rows = Echoes.Select((text,i) => new CatalogEntry(i==5?"menu":"dialogue",
                text,"label:start","game/story.rpy","line:"+(i+1))).ToArray();
            string Key(int i) => TranslationCache.Key(source,target,rows[i].Kind,layer,Echoes[i]);
            var entries = Enumerable.Range(0,rows.Length).ToDictionary(Key,i => Echoes[i]);
            var qualities = entries.Keys.ToDictionary(k=>k,k=>k==Key(6)?200:0);
            var raw = JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=1,entries,qualities});
            File.WriteAllBytes(file,raw);
            var cache = new TranslationCache(file);
            Assert.Equal(0,cache.RejectedDraftErrorCount);
            Assert.Equal(0,cache.QuarantineShiftedDialogue(rows.Where((_,i)=>i!=4).ToArray(),source,target,layer,default));
            Assert.Equal(5,cache.QuarantineShiftedDialogue(rows,source,target,layer,default));
            Assert.Equal(0,cache.QuarantineShiftedDialogue(rows,source,target,layer,default));
            foreach (int i in new[] {5,6})
            {
                Assert.True(cache.TryGet(source,target,rows[i].Kind,layer,Echoes[i],out var preserved));
                Assert.Equal(Echoes[i],preserved);
            }
            Assert.Equal(raw,File.ReadAllBytes(file));
        }
        finally { tmp.Delete(true); }
    }
}
