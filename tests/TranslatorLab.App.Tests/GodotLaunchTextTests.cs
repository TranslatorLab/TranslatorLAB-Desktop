using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class GodotLaunchTextTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("localtext-").FullName;
    private readonly StaticAdapterCatalog adapter = new(GameEngineKind.Godot, "static-adapter:Godot:fixture");
    private readonly AppSettings settings = new() { SourceLanguage = "auto", TargetLanguage = "zh-CN" };
    private TranslationCache Cache => new(Path.Combine(directory, "test.json"));
    public void Dispose() => Directory.Delete(directory, true);

    [Fact]
    public void CsvReadsFormattedLabelsAndReservesExistingKeysBeforeFallback()
    {
        var csv = """
            keys,en,th
            ui.shop,Buy {item} for {price}G,
            ui.repeat,{n} potions for {n} coins,
            ui.count,{n} / {count},
            ui.bad,{unfinished,
            ui.code,{val * 5} left,
            skill.a.name,From CSV,
            skill.b.name,---,
            skill.c.name,First,
            skill.c.name,Second,
            """;
        var extra = new Dictionary<string, string> {
            ["skill.a.name"]="Wrong", ["skill.b.name"]="Empty", ["skill.c.name"]="Ambiguous",
            ["skill.d.name"]="New skill", ["skill.d.effect"]="Bonus {n}%"
        };
        var entries = CreatorCsv.ReadStaticGodot(Encoding.UTF8.GetBytes(csv), adapter.Context, default, supplemental: extra);
        Assert.Equal(["ui.shop", "ui.repeat", "skill.a.name", "skill.d.name", "skill.d.effect"], entries.Select(e => e.Node));
        Assert.Equal("From CSV", entries[2].Text);
        Assert.Equal("data/sylva_tree.json", entries[4].Source);
        Assert.All(entries, e => Assert.Equal(adapter.Context, e.Context));
    }

    [Theory]
    [InlineData("{item} × {n} of {n}", "{n} 个{item}，共 {n} 个", true)]
    [InlineData("{item} × {n} of {n}", "{item} {n} 个", false)]
    [InlineData("Take {n}", "获得 {N}", false)]
    [InlineData("Take {n}", "获得 {n} {extra}", false)]
    [InlineData("Take {n}", "获得 __RPT_0__ {n}", false)]
    [InlineData("Take", "获得 {}", false)]
    [InlineData("Take", "Take", false)]
    public void NamedFieldsMayMoveButNeverDisappearOrMultiply(string source, string translation, bool valid) =>
        Assert.Equal(valid, GodotLaunchText.ValidPair(source, translation));

    [Fact]
    public void IncludesOnlyCurrentCatalogVerifiedFieldsAndQuality()
    {
        var cache = Cache;
        var catalog = new List<CatalogEntry>();
        void Add(string node, string text, string value, string source = "text.csv#ui", string kind = "ui")
        {
            catalog.Add(new(kind, text, adapter.Context, source, node));
            cache.Publish("auto", "zh-CN", kind, adapter.Context, text, value,
                TranslationResultQuality.MachineDraft, replaceEqualQuality: false);
        }
        Add("ui.shop.level", "Shop level", "店铺楼层");
        Add("ui.help.close", "Close", "关闭");
        Add("ui.card.type.close", "Close", "关闭");
        Add("skill.a.name", "Feature", "技能", "data/sylva_tree.json");
        Add("story", "Advance", "向前", "text.csv#story", "dialogue");
        Add("log.expanded", "Log  ▴", "日志  ▴", GodotSupplementalText.BattleLog);
        Add("ui.scene", "Contextual", "一般");
        cache.Set("auto", "zh-CN", "ui", "godot:res://scene.tscn", "Contextual", "单独翻译");
        cache.Set("auto", "zh-CN", "ui", adapter.Context, "Old", "旧数据");
        cache.Set("auto", "zh-CN", "ui", "other", "Other", "其他版本");
        catalog.Add(new("ui", "Other", "other", "text.csv#ui", "ui.other"));
        catalog.Add(new("ui", "Missing", adapter.Context, "text.csv#ui", "ui.none"));
        GodotLaunchText Build(TranslationResultQuality quality = TranslationResultQuality.MachineDraft) =>
            GodotLaunchText.Build(adapter, catalog, cache, settings, quality, default);

        var snapshot = Build();
        Assert.Equal(4, snapshot.entries.Count);
        Assert.Equal("商店等级", snapshot.ui["Shop level"]);
        Assert.Equal("向前", snapshot.dialogue["Advance"]);
        Assert.Equal("技能", Assert.Single(snapshot.fallbacks)[2]);
        Assert.Equal("日志  ▴", snapshot.ui["Log  ▴"]);
        Assert.False(snapshot.ui.ContainsKey("Close"));
        Assert.DoesNotContain("Contextual", snapshot.ui.Keys);
        Assert.DoesNotContain("Other", snapshot.ui.Keys);
        Assert.DoesNotContain("Old", snapshot.ui.Keys);
        Assert.Empty(Build(TranslationResultQuality.CodexFinal).entries);
        var json = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain(directory, json);
        Assert.DoesNotContain(adapter.Context, json);
        Assert.Contains("event-paragraph-v1", json);
        cache.Set("auto", "zh-CN", "ui", adapter.Context, "Shop level", "商铺等级");
        Assert.Equal("商铺等级", Build().ui["Shop level"]);
        settings.SourceLanguage = "fr";
        Assert.Empty(Build().entries);
        settings.SourceLanguage = "auto";
        settings.TargetLanguage = "ja";
        Assert.Empty(Build().entries);
    }

    [Fact]
    public void OnlyRecognizedPackedSceneToggleIsAdded()
    {
        const string resource = ".godot/exported/1/export-abc-BattleLog.scn";
        var data = "RSRC....\u0005\0\0\0\u0009\0\0\0Log  ▾\0"u8.ToArray();
        using var scene = new MemoryStream(data);
        var supplemental = new GodotSupplementalText();
        Assert.False(GodotSupplementalText.Supports("backup/BattleLog.scn"));
        supplemental.Read(scene, data.Length, default, resource);
        Assert.True(supplemental.HasLogToggle);
        Assert.Empty(supplemental.Messages);
        scene.Position = 0;
        supplemental.Read(scene, data.Length, default, resource);
        Assert.False(supplemental.HasLogToggle);
    }
}
