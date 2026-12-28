using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class ExtraEnglishTurnTests
{
    private const string Source = "(We have already missed the last train.)";
    private const string Broken = "(我们已经错过了末班车。)  (Can we take another route home?)";

    [Theory]
    [InlineData(Source, Broken)]
    [InlineData("We have already missed the last train.", "我们已经错过末班车。) (Why did he leave so early?")]
    [InlineData("(I must find [name] before it rains.)", "(我得在下雨前找到[name]。)\t(You've lost your way again.)")]
    [InlineData("(*Wait* The station is closing soon.)", "(*等等* 车站就要关门了。)  (Don't go. We can try again!)")]
    public void ExtraEnglishSpeechDoesNotBelongInChineseMachineDialogue(string source, string value)
    {
        Assert.True(TranslationCache.HasSplicedDialogue(source, value));
        Assert.True(TranslationCache.HasDefiniteDraftError("auto", "zh-CN", "dialogue", source, value));
        Assert.True(TranslationCache.HasDefiniteDraftError("en", "zh-TW", "dialogue", source, value));
        Assert.False(TranslationCache.HasDefiniteDraftError("en", "de", "dialogue", source, value));
        Assert.False(TranslationCache.HasDefiniteDraftError("en", "zh-CN", "menu", source, value));
    }

    [Theory]
    [InlineData("(We missed the train.) (Can we take another route home?)", Broken)]
    [InlineData("(Translate this line into English for me.)", Broken)]
    [InlineData("(We read the bilingual sign at the station.)", Broken)]
    [InlineData("(Have you seen this? 这是双语文本。)", Broken)]
    [InlineData("(We finally arrived [at the station].)", Broken)]
    [InlineData("(The route is listed on https://example.org.)", Broken)]
    [InlineData("Wait!", Broken)]
    [InlineData(Source, "(我们已经错过末班车。) (New York City Port Authority)")]
    [InlineData(Source, "(我们错过了末班车。) (We missed it.)")]
    [InlineData(Source, "(我们错过了末班车。) (Yes yes yes yes yes yes.)")]
    [InlineData(Source, "(我们错过了末班车。) (Someone [tell me what you know])")]
    [InlineData(Source, "(末班车。) (Where are we going next?)")]
    [InlineData(Source, "(我们已经错过末班车了。明天怎么办？)")]
    [InlineData("We missed the last train (again).", Broken)]
    public void PreserveOriginalStructureShortLabelsAndAuthoredLanguage(string source, string value) =>
        Assert.False(TranslationCache.HasSplicedDialogue(source, value));

    [Fact]
    public async Task OnlyMachineDraftIsQuarantinedAndTheOriginalCanBeRestored()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "translations.json");
            var scope = RenPyNativeLanguageContext.Scope("", "");
            string Key(string source) => TranslationCache.Key("auto", "zh-CN", "dialogue", scope, source);
            const string edited = "(We have already missed the first train.)";
            const string old = "(We still have time for one last trip.)";
            var entries = new Dictionary<string, string>
                { [Key(Source)] = Broken, [Key(edited)] = Broken, [Key(old)] = Broken };
            var qualities = new Dictionary<string, int> { [Key(Source)] = 0, [Key(edited)] = 200 };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, revision = 8, entries, qualities });
            File.WriteAllBytes(file, bytes);
            var cache = new TranslationCache(file);
            Assert.Equal(1, cache.RejectedDraftErrorCount);
            await cache.SavePendingAsync(default);
            Assert.Contains(Directory.EnumerateFiles(dir.FullName, "*.backup", SearchOption.AllDirectories),
                f => File.ReadAllBytes(f).SequenceEqual(bytes));
            var loaded = new TranslationCache(file);
            Assert.False(loaded.TryGet("auto", "zh-CN", "dialogue", scope, Source, out _));
            foreach (var key in new[] { edited, old })
            {
                Assert.True(loaded.TryGet("auto", "zh-CN", "dialogue", scope, key, out var v));
                Assert.Equal(Broken, v);
            }
        }
        finally { dir.Delete(true); }
    }
}
