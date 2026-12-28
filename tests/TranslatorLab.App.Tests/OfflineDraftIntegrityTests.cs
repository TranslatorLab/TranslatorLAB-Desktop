using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class OfflineDraftIntegrityTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("tl-draft-validation-");
    private string FileName => Path.Combine(_dir.FullName, "translations.json");
    public void Dispose() => _dir.Delete(true);

    [Theory]
    [InlineData("dialogue", "Hello!", "你好♥�", true)]
    [InlineData("name", "Alex", "亚�", true)]
    [InlineData("ui", "A�B", "甲�乙", false)]
    [InlineData("description", "A�B", "甲�乙�", true)]
    [InlineData("dialogue", "Good morning♥", "早上好♥", false)]
    public void DecoderCorruptionIsRejectedBeforeCommittingAChapter(string kind, string source,
        string target, bool bad)
    {
        var cache = new TranslationCache(FileName);
        Assert.Equal(!bad, cache.CanPublishChapterLine("auto", "zh-CN", kind, "", source, target));
        Assert.Equal(!bad, cache.Publish("auto", "zh-CN", kind, "", source, target,
            TranslationResultQuality.MachineDraft, true).CandidateAccepted);
        Assert.Equal(!bad, cache.TryGet("auto", "zh-CN", kind, source, out _));
    }

    [Fact]
    public async Task DamagedDraftAndOpaqueDescriptionRequeueOnlyWithDurableBackup()
    {
        const string prefix = "auto\u001ezh-CN\u001e";
        const string stat = "A red potion. [MP Recovery: 40%]";
        const string broken = "红色药水。[MP Recovery: 40%]";
        var map = new Dictionary<string,string>
        {
            [prefix+"description\u001e"+stat] = broken,
            [prefix+"dialogue\u001eHello!"] = "�你好",
            [prefix+"dialogue\u001eEdited"] = "�校对",
            [prefix+"dialogue\u001eUnknown"] = "�未知",
            [prefix+"description\u001e[Fishing Item]"] = "[Fishing Item]",
            [prefix+"description\u001ePotion \\V[1]"] = "药水 \\V[1]"
        };
        var entries = map.Keys.ToArray();
        var levels = new Dictionary<string,int>
        {
            [entries[0]]=0, [entries[1]]=0, [entries[2]]=200, [entries[4]]=100, [entries[5]]=0
        };
        var raw = JsonSerializer.SerializeToUtf8Bytes(new
            { version=5, revision=21, entries=map, qualities=levels, rpgMakerTextSyntaxVersion=2 });
        File.WriteAllBytes(FileName, raw);
        var cache = new TranslationCache(FileName, repairRpgMakerText:true);
        Assert.Equal(2, cache.RejectedDraftErrorCount);
        Assert.Equal(raw, File.ReadAllBytes(FileName));
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(_dir.FullName, "language-repairs")));
        Assert.Equal(raw, File.ReadAllBytes(backup));
        Assert.False(cache.TryGet("auto","zh-CN","description",stat,out _));
        Assert.False(cache.CanPublishChapterLine("auto","zh-CN","description","",stat,broken));
        Assert.False(cache.Publish("auto","zh-CN","description","",stat,broken,
            TranslationResultQuality.MachineDraft,true).CandidateAccepted);
        Assert.True(cache.Publish("auto","zh-CN","description","",stat,"红色药水。[回复魔力：40%]",
            TranslationResultQuality.MachineDraft,false).CandidateAccepted);
        await cache.SavePendingAsync(default);
        cache = new TranslationCache(FileName, repairRpgMakerText:true);
        Assert.Equal(0,cache.RejectedDraftErrorCount);
        Assert.False(cache.TryGet("auto","zh-CN","dialogue","Hello!",out _));
        foreach (var key in entries.Skip(2))
        {
            var parts = key.Split('\u001e');
            Assert.True(cache.TryGet(parts[0],parts[1],parts[2],parts[3],out var result));
            Assert.Equal(map[key],result);
        }
        Assert.True(cache.TryGet("auto","zh-CN","description",stat,out var fixedText));
        Assert.Equal("红色药水。[回复魔力：40%]",fixedText);
    }

    [Fact]
    public void BracketChecksDoNotChangeOtherEnginesOrOverruleHumanReview()
    {
        const string stat = "[Boosts magic power]";
        var cache = new TranslationCache(FileName);
        Assert.True(cache.Publish("auto","zh-CN","description","",stat,stat,
            TranslationResultQuality.MachineDraft,true).CandidateAccepted);
        var rpg = new TranslationCache(FileName, repairRpgMakerText:true);
        Assert.True(rpg.Publish("auto","zh-CN","description","",stat,stat,
            TranslationResultQuality.Curated,true).CandidateAccepted);
        var rejected = rpg.Publish("auto","zh-CN","description","",stat,"�",
            TranslationResultQuality.MachineDraft,true);
        Assert.False(rejected.CandidateAccepted);
        Assert.True(rpg.TryGet("auto","zh-CN","description",stat,out var existing));
        Assert.Equal(stat, existing);
    }
}
