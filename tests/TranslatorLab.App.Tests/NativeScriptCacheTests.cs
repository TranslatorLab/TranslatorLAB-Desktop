using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class NativeScriptCacheTests
{
    [Fact]
    public async Task BacksUpOnlyUnboundRenPyScriptMachineEntries()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "translations.json");
            var layer = RenPyNativeLanguageContext.Scope("english", "");
            var shown = RenPyNativeLanguageContext.Scope("english", "screen:title");
            const string text = "2 in quest.flags";
            string Key(string kind, string context, string source) =>
                string.Join('\u001e', "auto", "zh-CN", kind, context, source);
            var entries = new Dictionary<string,string>
            {
                [Key("script", layer, text)] = "2 在 quest.flags 中",
                [Key("ui", layer, text)] = "第二项",
                [Key("script", shown, text)] = "显示第二项",
                [Key("script", layer, "3 in quest.flags")] = "手工校订",
                [Key("script", "other", text)] = "保留",
                [Key("script", layer, "4 in quest.flags")] = "未知质量",
            };
            var qualities = entries.Keys.Take(5).ToDictionary(k=>k, k=>k.Contains("3 in ") ? 200 : 0);
            var raw = JsonSerializer.SerializeToUtf8Bytes(new { version=5, revision=23, entries, qualities });
            File.WriteAllBytes(path,raw);
            var cache = new TranslationCache(path);
            Assert.Equal(1,cache.RejectedDraftErrorCount);
            Assert.Equal(raw, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(dir.FullName,"language-repairs")))));
            Assert.False(cache.CanPublishChapterLine("auto","zh-CN","script",layer,text,"脚本"));
            Assert.False(cache.Publish("auto","zh-CN","script",layer,text,"脚本",
                TranslationResultQuality.MachineDraft,true).CandidateAccepted);
            await cache.SavePendingAsync(default);
            using var saved = JsonDocument.Parse(File.ReadAllBytes(path));
            var values = saved.RootElement.GetProperty("entries");
            Assert.False(values.TryGetProperty(Key("script",layer,text),out _));
            foreach (var pair in entries.Skip(1)) Assert.Equal(pair.Value,values.GetProperty(pair.Key).GetString());
        }
        finally { dir.Delete(true); }
    }
}
