using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class EnglishDraftClusterTests
{
    private static readonly string[] Verb = ["open", "close", "block", "guard", "watch", "use", "inspect"];
    private static (string Source, string Target) Line(int i) =>
        ($"Please {Verb[i]} the old castle gate before sunset.",
         $"Please {Verb[i]} the old castle gate before nightfall.");

    [Fact]
    public void IsolatedDistantAndRepeatedPromptsCannotCreateACluster()
    {
        var few = Enumerable.Range(0,4).Select(Line).ToList();
        few.AddRange(Enumerable.Repeat(Line(0),10));
        few.AddRange(Enumerable.Repeat(("", ""),60));
        few.Add(Line(4));
        Assert.Empty(TargetLanguageValidation.EnglishDraftCluster(few));
    }

    [Theory]
    [InlineData("Please open the old castle gate before sunset.", "请在日落前打开古堡大门。")]
    [InlineData("Please open the old castle gate before sunset.", "The bird found a nest inside the chimney.")]
    [InlineData("Please read the English translation on the blackboard.", "Please read this English translation on the blackboard.")]
    [InlineData("Please press the button to open the game.", "Please press that button to open the game.")]
    [InlineData("Please read the text on this page today.", "\"Please read the text on this page today.\"")]
    [InlineData("Please visit https://example.org to read this document.", "Please visit https://example.org to read the document.")]
    public void ExclusionsStillApplyWithinAnEnglishRun(string source, string target)
    {
        var lines = Enumerable.Range(0,6).Select(Line).ToList();
        // Do not let the same source in the surrounding fixture mask a safe line.
        lines.RemoveAll(x => x.Source == source);
        lines.Add((source,target));
        var hits = TargetLanguageValidation.EnglishDraftCluster(lines).ToList();
        Assert.Equal(lines.Count-1,hits.Count);
        Assert.DoesNotContain(source,hits);
    }

    [Theory]
    [InlineData("en", "zh-CN")]
    [InlineData("auto", "zh-TW")]
    public void NearbyEnglishParaphrasesDoNotCountAsChinese(string source, string target)
    {
        var tmp = Directory.CreateTempSubdirectory("tl-cluster-");
        try
        {
            var layer = RenPyNativeLanguageContext.Scope("", "");
            var lines = Enumerable.Range(0, 7).Select(Line).ToArray();
            string Key(int i) => TranslationCache.Key(source, target, "dialogue", layer, lines[i].Source);
            var entries = Enumerable.Range(0, lines.Length).ToDictionary(Key, i => lines[i].Target);
            var qualities = entries.Keys.ToDictionary(k => k, k => k == Key(6) ? 200 : 0);
            var raw = JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=1,entries,qualities});
            var file = Path.Combine(tmp.FullName, "translations.json");
            File.WriteAllBytes(file, raw);
            var rows = lines.Select((t,i) => new CatalogEntry("dialogue",t.Source,"label:start","game/main.rpy","line:"+(i+1))).ToArray();
            var cache = new TranslationCache(file);
            Assert.Equal(0,cache.RejectedDraftErrorCount);
            Assert.Equal(6,cache.QuarantineShiftedDialogue(rows,source,target,layer,default));
            Assert.Equal(0,cache.QuarantineShiftedDialogue(rows,source,target,layer,default));
            Assert.True(cache.TryGet(source,target,"dialogue",layer,lines[6].Source,out var curated));
            Assert.Equal(lines[6].Target,curated);
            Assert.Equal(raw, File.ReadAllBytes(file));
        }
        finally { tmp.Delete(true); }
    }
}
