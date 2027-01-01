using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Only the private player copy reads this file. Each launch gets a fresh view
// of this build's catalog; never serialize the whole cache, paths or settings.
internal sealed class GodotLaunchText(string targetLanguage)
{
    public string profile => "event-paragraph-v1";
    public string locale => "en";
    public string target => targetLanguage;
    public List<string[]> entries { get; } = [];
    public List<string[]> fallbacks { get; } = [];
    public Dictionary<string, string> ui { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> dialogue { get; } = new(StringComparer.Ordinal);

    private static readonly Regex Field = new(@"\{[a-zA-Z_][a-zA-Z0-9_]*\}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool Translatable(string text)
    {
        if (!StaticAdapterCatalog.Visible(text, 6000)) return false;
        if (!text.Contains('{') && !text.Contains('}')) return true;
        // Godot String.format fields are already protected by the translation
        // pipeline. Literal braces and formats made solely of slots stay native.
        var literals = Field.Replace(text, "");
        return !literals.Contains('{') && !literals.Contains('}') && literals.Any(char.IsLetter);
    }

    internal static bool ValidPair(string source, string value) =>
        source != value && Translatable(value) && !value.Contains("__RPT_", StringComparison.Ordinal)
        && Field.Matches(source).Select(m => m.Value).Order(StringComparer.Ordinal)
            .SequenceEqual(Field.Matches(value).Select(m => m.Value).Order(StringComparer.Ordinal));

    internal static GodotLaunchText Build(StaticAdapterCatalog adapter, IReadOnlyList<CatalogEntry> catalog,
        TranslationCache cache, AppSettings settings, TranslationResultQuality required, CancellationToken token)
    {
        var target = settings.TargetLanguage;
        var source = settings.SourceLanguage;
        var snapshot = new GodotLaunchText(target);
        if (adapter.Engine != GameEngineKind.Godot || adapter.Target != target || source is not ("auto" or "en")
            || target == "en" || catalog.Count == 0) return snapshot;

        var sceneSpecific = cache.GodotSceneOverrides(source, target);
        var ambiguous = new HashSet<(string Kind, string Text)>();
        foreach (var item in catalog)
        {
            token.ThrowIfCancellationRequested();
            if (item.Context != adapter.Context || item.Kind is not ("ui" or "dialogue")) continue;
            var fallback = item.Source == "data/sylva_tree.json";
            var control = item.Source == GodotSupplementalText.BattleLog;
            if (!control && !fallback && !item.Source.StartsWith("text.csv#", StringComparison.Ordinal)) continue;
            // Keep a reviewed scene-specific translation on its live lookup
            // path, except for the game's known, uniquely keyed event title.
            var title = item.Node == "event.h2_wagon.title" && item.Text == "Wagon Tracks";
            if (sceneSpecific.Contains(item.Text) && !title) continue;
            if (!(title && cache.TryGetEntry(source, target, "ui", "godot:res://scenes/run/event.tscn",
                    item.Text, out var hit)) &&
                !cache.TryGetEntry(source, target, item.Kind, adapter.Context, item.Text, out hit)) continue;
            if (hit.Quality < required) continue;
            var value = target == "zh-CN" && hit.Quality == TranslationResultQuality.MachineDraft
                ? ReviewedLabel(item.Node, item.Text) ?? hit.Text : hit.Text;
            if (!ValidPair(item.Text, value)) continue;
            if (!control) (fallback ? snapshot.fallbacks : snapshot.entries).Add([item.Node, item.Text, value]);
            var map = item.Kind == "ui" ? snapshot.ui : snapshot.dialogue;
            if (ambiguous.Contains((item.Kind, item.Text))) continue;
            if (map.TryGetValue(item.Text, out var previous) && previous != value)
            {
                // Same English, different keys (e.g. a Close button vs close combat).
                // Only a native keyed lookup can distinguish these meanings.
                ambiguous.Add((item.Kind, item.Text));
                map.Remove(item.Text);
            }
            else map[item.Text] = value;
        }
        return snapshot;
    }

    // Check both the game key and exact source. These short labels have
    // different meanings outside this UI. Never replace reviewed cache entries.
    private static string? ReviewedLabel(string key, string text) => (key, text) switch
    {
        ("ui.shop.level", "Shop level") => "商店等级",
        ("ui.shop.sold", "Sold") => "已售出",
        ("ui.shop.deck_up_to", "Deck: up to {rarity}") => "牌组：最高可达{rarity}",
        ("ui.shop.not_enough", "Not enough {what}") => "{what}不足",
        ("ui.shop.tab.cards" or "ui.hub.count" or "ui.hub.journal.cards" or "ui.help.topic.gems.name", "Cards") => "卡牌",
        ("ui.shop.tab.artifacts" or "ui.hub.codex.artifact" or "ui.stat.artifacts" or "ui.field.artifacts", "Artifacts") => "神器",
        ("ui.hub.bag.equipped_tag", "EQ") => "已装备",
        ("ui.hub.bag.no_sale", "Not for sale") => "不可出售",
        ("ui.hub.bag.used", "{used} / {max} slots used") => "已用 {used} / {max} 格",
        ("ui.hub.bag.have", "You have {n}") => "持有 {n} 个",
        ("ui.hub.bag.belt", "Belt") => "腰带",
        ("ui.menu.slot", "Slot {slot}") => "存档位 {slot}",
        ("ui.menu.save_slots", "Save Slots") => "存档管理",
        ("ui.menu.slot_progress", "{place} · Level {level}") => "{place} · 等级 {level}",
        ("ui.card.weight", "WT") => "重量",
        ("ui.card.type.close" or "ui.hub.line.close_combat" or "ui.field.gem.close_combat", "Close") => "近战",
        ("ui.value.close", "close") => "近距离",
        ("ui.value.brace" or "skill.r5.name", "Brace") => "防御架势",
        ("ui.value.unbroken" or "skill.r12.name", "Unbroken") => "坚韧",
        ("ui.value.light_foot" or "skill.r3.name", "Light Foot") => "轻步",
        ("ui.value.deep_breath" or "skill.g3.name", "Deep Breath") => "深呼吸",
        ("ui.value.aim", "Aim") => "瞄准",
        ("ui.value.charge", "Charge") => "蓄力",
        ("item.rune.la_pin.name", "Pin") => "钉刺",
        ("ui.map_item.name", "Map {level}") => "地图 {level}",
        ("ui.map_item.uses", "{n} uses left") => "剩余 {n} 次",
        ("ui.map_item.mod.swarm", "Normal fights have {n} more goblin") => "普通战斗额外出现 {n} 个哥布林",
        ("ui.map_item.mod.weary", "The run starts with {n} less Sanity") => "本轮初始理智减少 {n} 点",
        ("ui.map_item.mod.veins", "+{n} materials for clearing the boss") => "击败首领额外获得 {n} 份材料",
        ("ui.tree.need", "Need {n} more points") => "还需 {n} 点",
        ("ui.tree.open", "Skill Tree  ·  {free} available") => "技能树  ·  可用点数 {free}",
        ("ui.charge.mark", "Mark +{damage} · {turns}T") => "标记 +{damage} · 持续 {turns} 回合",
        ("ui.hub.bag.sub", "Items you carry between runs. Vulcan buys spare items.") => "这里的道具可以带到下一轮，多余的可以卖给武尔坎。",
        ("ui.hub.bag.belt_full", "The belt is full. Tap a belt slot to free one.") => "腰带已满，点击腰带上的药水可腾出空位。",
        ("ui.hub.quest.turned_in", "{n} / {max} turned in") => "已交付 {n} / {max}",
        ("ui.hub.quest.turned_in_total", "{n} turned in") => "已交付 {n} 项",
        ("ui.hub.quest.ready", "Ready {n} / {max}") => "可交付 {n} / {max}",
        ("item.artifact.fletchers_kit.name", "Fletcher's Kit") => "制箭师工具包",
        ("card.fast_hands.name", "Fast Hands") => "眼疾手快",
        ("card.set_stance.name", "Set Stance") => "调整架势",
        ("log.collapsed", "Log  ▾") => "日志  ▾",
        ("log.expanded", "Log  ▴") => "日志  ▴",
        // The local model sometimes echoes short interjections verbatim.
        ("dlg.S.crisis.throat.EDGE.0.0", "Mmph — mmPH—") => "唔——唔！",
        ("dlg.S.crisis.throat.EDGE.1.0", "Mmn — nnh—") => "嗯——唔——",
        ("dlg.S.crisis.throat.EDGE.2.0", "Mmm—! Mm—") => "唔——！嗯——",
        ("dlg.S.crisis.throat.FAST.0.0", "Gkh — mmph—") => "咳——唔——",
        ("dlg.S.crisis.throat.FAST.1.0", "Mmh — mmh—") => "嗯——嗯——",
        ("dlg.S.crisis.throat.FAST.2.0", "Mmm — mmm—") => "唔——唔——",
        ("dlg.S.crisis.throat.START.0.0", "Mmph—!") => "唔——！",
        ("dlg.S.crisis.throat.START.1.0", "Mmn—") => "嗯——",
        ("dlg.S.crisis.throat.START.2.0", "Nnh—") => "唔——",
        ("dlg.S.moan.0.0", "…nn—!") => "……嗯——！",
        ("dlg.S.moan.0.2", "…mm— nnh…") => "……唔——嗯……",
        ("dlg.SHORT.lust.2.0", "Aahn—") => "啊——",
        ("dlg.SHORT.lust.2.3", "Ah— ah—") => "啊——啊——",
        _ => null
    };
}

internal sealed partial class TranslationCache
{
    internal HashSet<string> GodotSceneOverrides(string source, string target)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var key in _entries.Keys)
            {
                if (QualityForKey(key) == TranslationResultQuality.MachineDraft) continue;
                var fields = key.Split('\u001e', 5);
                if (fields.Length == 5 && fields[0] == source && fields[1] == target &&
                    fields[3].StartsWith("godot:res://", StringComparison.Ordinal))
                    result.Add(fields[4]);
            }
        }
        return result;
    }
}
