using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RenPyNumberedStatTests : IDisposable
{
    private const string Screen = "compiled-literal:sample.rpa!screens.rpyc:";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("tlab-stats-");
    public void Dispose() => _folder.Delete(true);

    [Theory]
    [InlineData("+{} Loyalty", "+{} 忠诚度")]
    [InlineData("+{} Lust", "+{} 欲望值")]
    [InlineData("+{} Open Mind", "+{} 开放度")]
    [InlineData("+{} Guilt", "+{} 负罪感")]
    [InlineData("+{} Confidence", "+{} 自信心")]
    public void ExactStatGainUsesOneAnonymousFieldInItsOriginalPosition(string source, string expected)
    {
        var cache = new TranslationCache(Path.Combine(_folder.FullName,"translations.json"),
            new RenPyNativeTranslationStore(Path.Combine(_folder.FullName,"game"),"auto","zh-CN"));
        Assert.True(cache.TryGetEntry("auto","zh-CN","ui",Screen,source,out var hit));
        Assert.Equal(expected,hit.Text);
        Assert.Equal(TranslationResultQuality.CodexFinal,hit.Quality);
        Assert.Equal(1,cache.Count);
        var original = RenPyTextProtector.Protect(source,renPySyntax:true);
        Assert.Equal("{}",Assert.Single(original.Tokens.Values));
        var masked = RenPyTextProtector.Protect(hit.Text,renPySyntax:true);
        Assert.Equal(expected,RenPyTextProtector.Restore(masked.Text,original));
        Assert.True(CreatorReview.Safe(source,expected));
        Assert.True(cache.CanPublishChapterLine("auto","zh-CN","ui",Screen,source,expected));
        Assert.False(cache.TryGet("auto","zh-CN","dialogue",Screen,source,out _));
        Assert.False(cache.TryGet("auto","zh-CN","ui",RenPyNativeLanguageContext.Scope("french",Screen),source,out _));
    }

    [Theory]
    [InlineData("+{}忠诚度")]
    [InlineData("+ {} 忠诚度")]
    [InlineData("+{}  忠诚度")]
    [InlineData("忠诚度 +{}")]
    [InlineData("-{} 忠诚度")]
    [InlineData("+{0} 忠诚度")]
    [InlineData("+{points} 忠诚度")]
    [InlineData("+{} 忠诚度{}")]
    [InlineData("+{} 忠诚度[player]")]
    [InlineData("+{} 忠诚度{w}")]
    public void GeneratedDraftCannotMoveTheSignFieldOrSpace(string damaged)
    {
        const string source = "+{} Loyalty";
        var cache = new TranslationCache(Path.Combine(_folder.FullName,"translations.json"),
            new RenPyNativeTranslationStore(Path.Combine(_folder.FullName,"game"),"en","zh-CN"));
        Assert.False(RenPyTextProtector.HasSameRenPyControls(source,damaged));
        Assert.False(cache.Publish("en","zh-CN","ui",Screen,source,damaged,
            TranslationResultQuality.MachineDraft,true).CandidateAccepted);
        Assert.True(cache.TryGet("en","zh-CN","ui",Screen,source,out var fallback));
        Assert.Equal("+{} 忠诚度",fallback);
    }

    [Fact]
    public void TemplatesAreLimitedToRecognizedRenPyLabelsAndLanguagePairs()
    {
        const string source = "+{} Confidence";
        var cache = new TranslationCache(Path.Combine(_folder.FullName,"translations.json"),
            new RenPyNativeTranslationStore(Path.Combine(_folder.FullName,"game"),"en","zh-CN"));
        Assert.True(cache.TryGet("en","zh-CN","ui",Screen,source,out _));
        foreach (var other in new[] { "+{} Reputation", "-{} Confidence", "+{0} Loyalty", "+{} Open  Mind", "Notify +{} Confidence" })
            Assert.False(cache.TryGet("en","zh-CN","ui",Screen,other,out _));
        Assert.False(cache.TryGet("fr","zh-CN","ui",Screen,source,out _));
        Assert.False(cache.TryGet("en","fr","ui",Screen,source,out _));
        Assert.False(new TranslationCache(Path.Combine(_folder.FullName,"other.json"))
            .TryGet("en","zh-CN","ui",Screen,source,out _));
        Assert.True(RenPyTextProtector.HasSameRenPyControls("+{} more","+{}项"));
    }

    [Fact]
    public async Task PriorReviewedSpellingsAndLaterManualEditsWinOverBundledLabels()
    {
        var previous = GameLibrary.IsolatedRoot.Value;
        GameLibrary.IsolatedRoot.Value = Path.Combine(_folder.FullName,"library");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(_folder.FullName,"fixture")).FullName;
            var game = Directory.CreateDirectory(Path.Combine(root,"game")).FullName;
            var exe = Path.Combine(root,"Sample.exe");
            File.WriteAllText(exe,"fixture");
            File.WriteAllText(Path.Combine(game,"script.rpy"),"label start:\n    return\n");
            var info = new GameInfo(GameEngineKind.RenPy,exe,root,game,"fixture");
            const string source = "+{} Open Mind";
            var legacyPath = Path.Combine(Directory.CreateDirectory(GameLibrary.Legacy(info)).FullName,"translations.json");
            var legacy = new TranslationCache(legacyPath);
            Assert.True(legacy.Publish("auto","zh-CN","ui",Screen,source,"+{}开明度",
                TranslationResultQuality.Curated,true).CandidateAccepted);
            await legacy.SavePendingAsync(default);
            var priorBytes = File.ReadAllBytes(legacyPath);
            var library = new GameLibrary(info,default);
            Directory.CreateDirectory(library.Data);
            var cache = TranslationCache.OpenLibrary(library,"auto","zh-CN",default);
            var scope = RenPyNativeLanguageContext.Scope("",Screen);
            Assert.True(cache.TryGetEntry("auto","zh-CN","ui",scope,source,out var historical));
            Assert.Equal("+{}开明度",historical.Text);
            Assert.Equal(TranslationResultQuality.Curated,historical.Quality);
            Assert.True(cache.Publish("auto","zh-CN","ui",scope,source,"+{} 思想开放度",
                TranslationResultQuality.Curated,true).CandidateAccepted);
            await cache.SavePendingAsync(default);
            var reopened = TranslationCache.OpenLibrary(library,"auto","zh-CN",default);
            Assert.True(reopened.TryGetEntry("auto","zh-CN","ui",scope,source,out var edited));
            Assert.Equal("+{} 思想开放度",edited.Text);
            Assert.Equal(TranslationResultQuality.Curated,edited.Quality);
            Assert.Equal(priorBytes,File.ReadAllBytes(legacyPath));
        }
        finally { GameLibrary.IsolatedRoot.Value = previous; }
    }
}
