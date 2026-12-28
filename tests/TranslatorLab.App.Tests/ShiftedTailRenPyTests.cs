using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class ShiftedTailRenPyTests
{
    [Theory]
    [InlineData("confirmed", "zh-CN", 10)]
    [InlineData("confirmed", "zh-TW", 10)]
    [InlineData("manual", "zh-CN", 0)]
    [InlineData("manualTail", "zh-CN", 0)]
    [InlineData("repairedTail", "zh-CN", 0)]
    [InlineData("oneId", "zh-CN", 0)]
    [InlineData("differentId", "zh-CN", 0)]
    [InlineData("missing", "zh-CN", 0)]
    [InlineData("menu", "zh-CN", 0)]
    [InlineData("branch", "zh-CN", 0)]
    [InlineData("chapter", "zh-CN", 0)]
    [InlineData("unknownFlow", "zh-CN", 0)]
    [InlineData("oneEcho", "zh-CN", 0)]
    [InlineData("equivalentEcho", "zh-CN", 0)]
    [InlineData("samePosition", "zh-CN", 0)]
    [InlineData("weakCues", "zh-CN", 0)]
    [InlineData("legitimateNumber", "zh-CN", 0)]
    [InlineData("otherLayer", "zh-CN", 0)]
    public async Task RejectsOnlyProvenContiguousTailWithoutMovingDrafts(string variant, string target, int expected)
    {
        var root = Directory.CreateTempSubdirectory("tail-shift-");
        try
        {
            var file = Path.Combine(root.FullName, "translations.json");
            var layer = RenPyNativeLanguageContext.Scope("", "");
            var other = RenPyNativeLanguageContext.Scope("other", "");
            string[] text =
            [
                "We came by train.",
                "The survey team planned to follow the river through the valley until they reached the lake.",
                "After a long delay in the mountains the expedition finally found the original route again.",
                "North? North?", "South???",
                "The broken compass lay abandoned near the station under a wooden bench.",
                "We had left all our maps at the last campsite along the river.",
                "Who stayed behind?", "Where is the camp? Can you find the trail?",
                "Follow the old road past the bridge.",
                "I will bring the map when the team returns from the station.",
                "They promised to meet us near the platform before the next train arrived.",
                "It was already dark when the porter arrived with the rest of the luggage."
            ];
            string[] results =
            [
                "我们坐火车来的。", "North？North？", "South???",
                "损坏的指南针被遗弃在车站附近的木凳下。", "我们把地图留在了河边上次露营的地方。",
                "谁留下来了？", "营地在哪儿？能找到小路吗？", "沿着旧路过桥。",
                "等队伍从车站回来我会带上地图。", "他们答应我们在下一班车到达之前在站台附近见面。",
                "搬运工带着剩下的行李赶来时天已经黑了。", "001", "001"
            ];
            if (variant == "oneId") results[^1] = "行李到了。";
            if (variant == "differentId") results[^1] = "002";
            if (variant == "oneEcho") results[2] = "East???";
            if (variant == "equivalentEcho") text[4] = results[2] = "North?North?";
            if (variant == "weakCues") results[5] = "有人留了下来。";
            if (variant == "legitimateNumber") text[^1] = "The locker at the railway station was marked 001.";
            var rows = text.Select((s, i) => new CatalogEntry(variant == "menu" && i == 6 ? "menu" : "dialogue",
                s, "compiled-ast", "game/route.rpyc", $"line:{2*i+1}")
            {
                StoryChapter = variant == "chapter" && i >= 7 ? 2 : 1,
                ChoiceFlow = variant == "unknownFlow" ? 0 : variant == "branch" && i == 6 ? 4 : 3
            }).ToArray();
            if (variant == "samePosition") rows[6] = rows[6] with { Node = rows[5].Node };
            string Key(int i, string scope) => TranslationCache.Key("auto",target,rows[i].Kind,scope,text[i]);
            var entries = new Dictionary<string,string>();
            var qualities = new Dictionary<string,int>();
            for (var i=0; i<rows.Length; ++i)
            {
                if (variant == "missing" && i == 7) continue;
                var key = Key(i,variant == "otherLayer" && i == 12 ? other : layer);
                entries[key] = results[i];
                qualities[key] = variant == "manual" && i == 5 || variant == "manualTail" && i == 12 ? 200 : 0;
            }
            entries[Key(1,other)] = "独立译文。";
            qualities[Key(1,other)] = 0;
            var raw = JsonSerializer.SerializeToUtf8Bytes(new {version = 5, revision = 4, entries, qualities});
            File.WriteAllBytes(file,raw);
            var cache = new TranslationCache(file);
            if (variant == "repairedTail") cache.Set("auto",target,"dialogue",layer,text[^1],"人工校正。");
            var present = rows.Select(e=>cache.TryGet("auto",target,e.Kind,layer,e.Text,out var value) ? value : null).ToArray();
            if (expected > 0) Assert.Equal(2,cache.RejectedDraftErrorCount);
            Assert.Equal(expected,cache.QuarantineShiftedDialogue(rows,"auto",target,layer,default));
            Assert.Equal(0,cache.QuarantineShiftedDialogue(rows,"auto",target,layer,default));
            Assert.Equal(raw,File.ReadAllBytes(file));
            Assert.Equal(raw,File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(root.FullName,"language-repairs")))));
            await cache.SavePendingAsync(default);
            cache = new TranslationCache(file);
            Assert.Equal(0,cache.QuarantineShiftedDialogue(rows,"auto",target,layer,default));
            for (int i=0; i<rows.Length; ++i)
            {
                var exists = cache.TryGet("auto",target,rows[i].Kind,layer,text[i],out var value);
                Assert.Equal(i > 0 && i <= expected ? null : present[i], exists ? value : null);
            }
            Assert.True(cache.TryGet("auto",target,"dialogue",other,text[1],out var original));
            Assert.Equal("独立译文。",original);
        }
        finally { root.Delete(true); }
    }
}
