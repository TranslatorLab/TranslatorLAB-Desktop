using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class OfflineVariableSentenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    [Theory]
    [InlineData("dialogue", "At sunrise, [pilot] woke [co_pilot].", "At sunrise, ZXVA woke ZXVB.", "天亮时，ZXVA叫醒了ZXVB。", "天亮时，[pilot]叫醒了[co_pilot]。")]
    [InlineData("menu", "Return to [room.title!t]", "Return to ZXVA", "Volver a ZXVA", "Volver a [room.title!t]")]
    [InlineData("dialogue", "[hero] invited [hero].", "ZXVA invited ZXVB.", "ZXVA a invité ZXVB.", "[hero] a invité [hero].")]
    public void KeepingSentenceIntactNeverSendsExpressions(string kind, string input, string masked,
        string answer, string expected)
    {
        var protectedText = RenPyTextProtector.Protect(input, renPySyntax: true);
        var line = Assert.IsType<OfflineVariableSentence>(OfflineVariableSentence.Create(kind, protectedText));
        Assert.Equal(masked, line.Text);
        Assert.Equal(expected, RenPyTextProtector.Restore(line.Restore(answer)!, protectedText));
    }

    [Theory]
    [InlineData("ZXVA has arrived.")]
    [InlineData("ZXVA sees ZXVA and ZXVB.")]
    [InlineData("ZXVB met ZXVA.")]
    [InlineData("ZXVA sees ZXVBX.")]
    [InlineData("ZXVA sees ZXVB and zxvc.")]
    [InlineData("ZXVA sees [other] and ZXVB.")]
    [InlineData("ZXVA sees ZXVB.\nMore")]
    [InlineData("ZXVA ZXVB")]
    public void InvalidMarkerSetsNeverStream(string value)
    {
        var p = RenPyTextProtector.Protect("[guest] met [host].", renPySyntax: true);
        Assert.Null(OfflineVariableSentence.Create("dialogue", p)!.Restore(value));
    }

    [Theory]
    [InlineData("{b}Hi [name]{/b}")]
    [InlineData("Hello [name].{w} Ready?")]
    [InlineData("Hello\n[name].")]
    [InlineData("[value]")]
    [InlineData("Meet [name] at ZXVBase.")]
    [InlineData("Meet [a], [b], [c], [d], [e].")]
    [InlineData("flag[player]abc")]
    public void UnsafeTemplatesUseExistingSegmentedPath(string source)
    {
        Assert.Null(OfflineVariableSentence.Create("dialogue", RenPyTextProtector.Protect(source, renPySyntax: true)));
    }

    [Fact]
    public async Task RejectedDraftCannotCompleteWaiterBeforeIndependentRetry()
    {
        Directory.CreateDirectory(_root);
        var cache = new TranslationCache(Path.Combine(_root, "translations.json"));
        var provider = new TwoDrafts();
        var settings = new AppSettings { SourceLanguage = "en", TargetLanguage = "es",
            PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt2", WorkerParallelism = 1 };
        await using var coordinator = new TranslationCoordinator(cache, provider, settings,
            minimumRequestInterval: TimeSpan.Zero);
        const string source = "I am 48 years old.";
        var result = await coordinator.RequestAsync("dialogue", source, context: "room").WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal("Tengo 48 años.", result);
        Assert.Equal(new[] { false, true }, provider.Retries);
        Assert.True(cache.TryGetEntry("en","es","dialogue","room",source,out var entry));
        Assert.Equal(result, entry.Text);
    }

    private sealed class TwoDrafts : ITranslationProvider, ITranslationProviderResultQuality
    {
        internal List<bool> Retries { get; } = [];
        public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.MachineDraft;
        public string DisplayName => "test";
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken token)
        {
            var item = Assert.Single(items);
            Retries.Add(item.RetryWithoutReference);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> {
                [item.Id] = item.RetryWithoutReference ? "Tengo 48 años." : "Soy 48." });
        }
    }
}

