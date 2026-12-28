using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Only format complete, single RPG Maker stat labels. Never rewrite prose,
// translated character names, plugin expressions or combined item effects.
internal static class RpgMakerEffectLabel
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Recovery = new(
        @"^\[(HP|MP|TP) Recovery: *([0-9]{1,8}%?)\]\z", Options);
    private static readonly Regex Increase = new(
        @"^\[(Max )?(HP|MP|TP)( Regen Rate)? (\+?[0-9]{1,4}%)( *UP)?\]\z", Options);
    private static readonly Regex Amount = new(@"[+-]?[0-9]+%?", Options);
    private static readonly Dictionary<string, (string Hans, string Hant)> Known =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["[Cures all status ailments]"] = ("[解除所有异常状态]", "[解除所有異常狀態]"),
            ["[Cures Poison]"] = ("[解除中毒]", "[解除中毒]"),
            ["[Cures Darkness]"] = ("[解除黑暗状态]", "[解除黑暗狀態]"),
            ["[Cures Silence]"] = ("[解除沉默]", "[解除沉默]"),
            ["[Cures Rage]"] = ("[解除愤怒状态]", "[解除憤怒狀態]"),
            ["[Cures Confusion]"] = ("[解除混乱]", "[解除混亂]"),
            ["[Full HP recovery, Full MP recovery]"] = ("[完全恢复 HP 和 MP]", "[完全恢復 HP 和 MP]")
        };

    internal static string Format(string source, string target, string text, string draft)
    {
        if (source is not ("auto" or "en") || target is not ("zh-CN" or "zh-TW")
            || text.Length is < 3 or > 64 || text[0] != '[' || text[^1] != ']'
            || draft.Length is < 3 or > 96 || draft[0] != '[' || draft[^1] != ']'
            || draft.AsSpan(1,draft.Length-2).IndexOfAny("[]{}<>\\\n\r") >= 0
            || !draft.AsSpan().ContainsAnyInRange('\u3400','\u9fff')) return draft;

        bool traditional = target == "zh-TW";
        if (Known.TryGetValue(text, out var label))
            return Amount.IsMatch(draft) ? draft : traditional ? label.Hant : label.Hans;
        var amounts = Amount.Matches(draft);
        if (amounts.Count != 1) return draft;
        var match = Recovery.Match(text);
        if (match.Success && match.Groups[2].Value == amounts[0].Value)
            return $"[{(traditional ? "恢復" : "恢复")} {amounts[0].Value} {match.Groups[1].Value.ToUpperInvariant()}]";

        match = Increase.Match(text);
        if (!match.Success || match.Groups[4].Value != amounts[0].Value
            || match.Groups[1].Success == match.Groups[3].Success) return draft;
        var up = match.Groups[5].Success;
        var amount = amounts[0].Value;
        if (up == amount.StartsWith('+')) return draft;
        var effect = match.Groups[1].Success ? "上限" : traditional ? "自動恢復率" : "自动恢复率";
        return $"[{match.Groups[2].Value.ToUpperInvariant()} {effect}{(up ? "提高" : "")} {amount}]";
    }
}
