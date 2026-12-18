using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class CharacterLabelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "labels-" + Guid.NewGuid().ToString("N"));
    private string FileName => Path.Combine(_root, "translations.json");
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Fact]
    public async Task RepairsOnlyGeneratedLabelsAndRetainsOriginalSnapshot()
    {
        Directory.CreateDirectory(_root);
        const string bad = "阿岚：门外正在下雨，我们得在这里等一会儿再走。";
        var keys = new[] { "ui", "name", "dialogue", "menu", "text" }
            .Select(kind => TranslationCache.Key("auto","zh-CN",kind,"ALAN")).ToArray();
        var entries = keys.ToDictionary(k => k, _ => bad);
        var qualities = keys.ToDictionary(k => k, _ => 0);
        qualities[keys[1]] = 200;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, revision = 10, entries, qualities });
        File.WriteAllBytes(FileName, bytes);
        var cache = new TranslationCache(FileName);
        Assert.Equal(1, cache.RejectedLabelCount);
        Assert.Equal(bytes, File.ReadAllBytes(Directory.GetFiles(Path.Combine(_root,"label-repairs")).Single()));
        Assert.False(cache.TryGet("auto","zh-CN","ui","ALAN",out _));
        foreach (var kind in new[] {"name","dialogue","menu","text"})
        {
            Assert.True(cache.TryGet("auto","zh-CN",kind,"ALAN",out var saved));
            Assert.Equal(bad, saved);
        }
        Assert.False(cache.Publish("auto","zh-CN","ui","","ALAN",bad,
            TranslationResultQuality.MachineDraft,false).CandidateAccepted);
        await cache.SaveAsync(default);
        Assert.Equal(0, new TranslationCache(FileName).RejectedLabelCount);
    }

    [Fact]
    public async Task NamesPersistByRoleGameAndNativeLayerWithoutOverwritingConflicts()
    {
        var cache = new TranslationCache(FileName);
        var scope = RenPyNativeLanguageContext.Scope("french", "");
        cache.Set("auto","ja","name",scope,"Élise","エリーズ");
        await cache.SaveAsync(default);
        cache = new TranslationCache(FileName);
        Assert.True(cache.TryGet("auto","ja","name",scope,"ÉLISE",out var alias));
        Assert.Equal("エリーズ",alias);
        Assert.False(cache.TryGet("auto","ja","name","","ÉLISE",out _));
        Assert.False(cache.TryGet("auto","ja","ui",scope,"ÉLISE",out _));
        Assert.False(cache.TryGet("auto","ru","name",scope,"ÉLISE",out _));
        Assert.False(new TranslationCache(Path.Combine(_root,"second.json")).TryGet("auto","ja","name",scope,"ÉLISE",out _));
        cache.Set("auto","ja","name",scope,"ÉLISE","エリス");
        Assert.False(cache.TryGet("auto","ja","name",scope,"élise",out _));
        Assert.True(cache.TryGet("auto","ja","name",scope,"Élise",out var exact));
        Assert.Equal("エリーズ",exact);
    }

    [Theory]
    [InlineData("Борис","ボリス：さっきの部屋には誰もいませんでした。",true)]
    [InlineData("ليلى","Layla: Why are you still waiting outside?",true)]
    [InlineData("さくら","Сакура: Мне уже пора идти домой.",true)]
    [InlineData("A","Alexander Maximilian von Hohenstein",false)]
    [InlineData("A","Dr. Alexandra von Meer",false)]
    [InlineData("A","アレクサンドラ・フォン・ベルク",false)]
    [InlineData("A","ดอกไม้แห่งฤดูใบไม้ผลิ",false)]
    public void DifferentScripts(string source,string result,bool reject)
        => Assert.Equal(reject,TranslationCache.LeakedLine(TranslationCache.Key("auto","en","name",source),
            result,TranslationResultQuality.MachineDraft));
}
