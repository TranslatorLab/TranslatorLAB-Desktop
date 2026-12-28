using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class EmptyDialogueTests
{
    private const string Source = "She found the hidden room.";

    [Theory]
    [InlineData("en","zh-CN",Source,"---")]
    [InlineData("auto","zh-TW","Wait. Is this... the right train?"," ——－ ")]
    [InlineData("en","zh-TW","Well... it seemed strangely familiar.","－－－")]
    [InlineData("auto","zh-CN","No, wait... of course not now.","———")]
    [InlineData("auto","zh-CN","She took the wrong road, I think?","––––")]
    public void RejectsOnlyTheCollapsedDraft(string sourceLanguage,string targetLanguage,string text,string value)
    {
        Assert.True(TranslationCache.HasDefiniteDraftError(sourceLanguage,targetLanguage,"dialogue",text,value));
        foreach (var kind in new[] {"ui","menu","script","name","description","text"})
            Assert.False(TranslationCache.HasDefiniteDraftError(sourceLanguage,targetLanguage,kind,text,value));
        Assert.False(TranslationCache.HasDefiniteDraftError("fr",targetLanguage,"dialogue",text,value));
        Assert.False(TranslationCache.HasDefiniteDraftError(sourceLanguage,"ja","dialogue",text,value));
    }

    [Theory]
    [InlineData("---")]
    [InlineData("...")]
    [InlineData("Did she?")]
    [InlineData("Wait... wait, wait, wait, wait!")]
    [InlineData("Bang... boom, crash, bang, boom!")]
    [InlineData("Danny and Jerry and their Friends.")]
    [InlineData("The House of the Rising Sun.")]
    [InlineData("Is this the dash symbol?")]
    [InlineData("Type the long line here.")]
    [InlineData("The lyrics start with this line.")]
    [InlineData("Sing the chorus with me.")]
    [InlineData("♪ There was a little boat. ♪")]
    [InlineData("She left the door --- wide open.")]
    [InlineData("She left [actor] by the door.")]
    [InlineData("{i}Did you hear the door?{/i}")]
    [InlineData("{color=#998877}[actor]{/color}")]
    [InlineData("The station opens at three\nin the morning.")]
    [InlineData("The next station opens at six")]
    [InlineData("Encore une matinée de soleil.")]
    public void PreservesUncertainSources(string text) =>
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",text,"---"));

    [Theory]
    [InlineData("...")]
    [InlineData("……")]
    [InlineData("——")]
    [InlineData("- - -")]
    [InlineData("---?")]
    [InlineData("---……")]
    [InlineData("等一下---")]
    [InlineData("她找到了那间密室。")]
    public void LeavesOrdinaryPausesAndPartialTextAlone(string text) =>
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","dialogue",Source,text));

    [Fact]
    public async Task OldMachineValueIsBackedUpAndCannotReturnButHumanEditsSurvive()
    {
        var root = Directory.CreateTempSubdirectory("empty-dialogue-");
        try
        {
            var path = Path.Combine(root.FullName,"translations.json");
            static string Key(string ctx) => TranslationCache.Key("auto","zh-CN","dialogue",ctx,Source);
            var entries = new[]{"draft","curated","approved","unknown"}.ToDictionary(Key,_=>"---");
            var qualities = new Dictionary<string,int> { [Key("draft")]=0,[Key("curated")]=200,[Key("approved")]=100 };
            var raw=JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=1,entries,qualities});
            File.WriteAllBytes(path,raw);
            var cache = new TranslationCache(path);
            Assert.Equal(1,cache.RejectedDraftErrorCount);
            Assert.Equal(raw,File.ReadAllBytes(path));
            var backup = Assert.Single(Directory.GetFiles(Path.Combine(root.FullName,"language-repairs")));
            Assert.Equal(raw,File.ReadAllBytes(backup));
            Assert.False(cache.TryGet("auto","zh-CN","dialogue","draft",Source,out _));
            Assert.False(cache.CanPublishChapterLine("auto","zh-CN","dialogue","draft",Source,"---"));
            Assert.False(cache.Publish("auto","zh-CN","dialogue","draft",Source,"---",
                TranslationResultQuality.MachineDraft,true).CandidateAccepted);
            Assert.True(cache.Publish("auto","zh-CN","dialogue","hand",Source,"---",
                TranslationResultQuality.Curated,true).CandidateAccepted);
            await cache.SavePendingAsync(default);
            var reopened = new TranslationCache(path);
            Assert.Equal(0,reopened.RejectedDraftErrorCount);
            Assert.False(reopened.TryGet("auto","zh-CN","dialogue","draft",Source,out _));
            foreach (string ctx in new[]{"curated","approved","unknown","hand"})
            {
                Assert.True(reopened.TryGet("auto","zh-CN","dialogue",ctx,Source,out var preserved));
                Assert.Equal("---",preserved);
            }
        }
        finally { root.Delete(true); }
    }
}
