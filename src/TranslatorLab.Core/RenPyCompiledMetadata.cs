using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static class RenPyCompiledMetadata
{
    // Only low-confidence unmarked pickle literals. Never suppress an
    // explicit translation call, visible field, story line or runtime miss.
    private static readonly Regex Color = new(@"\A#[0-9a-fA-F]{6}(?:[0-9a-fA-F]{2})?\z");
    private static readonly Regex Identifier = new(@"\A_?[a-z][a-z0-9]*(?:_[a-z0-9]+)+(?:_%[ds])?\z");
    private static readonly Regex ResourceFormat = new(@"\A_?[a-z][a-z0-9]*(?:[-_](?:[a-z0-9]+|\{\}))+\z");
    private static readonly Regex LoopBinding = new(
        @"\A_[a-z][a-z0-9_]*,\s*\(_[a-z][a-z0-9_]*(?:,\s*_[a-z][a-z0-9_]*)+\)\s*=\s*_sl2_i\z");

    // Only complete script expressions from the unbound pickle fallback.
    // Do not search for operators or asset names inside player-facing text.
    private const string Variable = @"[a-z_][a-z0-9_]*";
    private static readonly Regex ScriptExpression = new(
        @"\A(?:" +
        @"pause[ \t]+(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)" +
        @"|Frame[ \t]*\([ \t]*[""'][^'""\r\n]+\.(?:webp|png|jpe?g)[""'][ \t]*\)" +
        @"|[0-9]+ *<= *" + Variable + @" *<= *[0-9]+(?: +and +" + Variable + @" *== *[0-9]+)?" +
        @"|" + Variable + @" *% *[0-9]+ *== *[0-9]+" +
        @"|" + Variable + @" *\* *-?[0-9]+ *[<>] *" + Variable + @")\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ResourceKey = new(
        @"\Af[""'][a-z][a-z0-9_]*_\{" + Variable + @"\}[""']\z", RegexOptions.CultureInvariant);

    internal static bool IsUnboundExpression(string kind, string text) =>
        ResourceKey.IsMatch(text) || (kind == "script" && ScriptExpression.IsMatch(text));

    internal static bool IsControl(CatalogEntry entry)
    {
        if (entry.Kind is not ("ui" or "script") || entry.StoryChapter != 0
            || !entry.Node.StartsWith("pickle@0x", StringComparison.Ordinal)
            || !(entry.Source.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase)
                || entry.Source.EndsWith(".rpymc", StringComparison.OrdinalIgnoreCase))) return false;
        var text = entry.Text;
        var context = entry.Context;
        if (context.StartsWith("compiled-literal:", StringComparison.Ordinal))
        {
            var field = context[(context.LastIndexOf(':') + 1)..];
            if (field is "img" or "image" or "slot" or "_save_name")
                return text.Contains("{}",StringComparison.Ordinal) && ResourceFormat.IsMatch(text);
            if (field.Length != 0) return false;
        }
        else if (!context.StartsWith("compiled:", StringComparison.Ordinal)) return false;
        else if (IsUnboundExpression(entry.Kind, text)) return true;
        if (entry.Kind == "script") return LoopBinding.IsMatch(text);
        return text is "[Skip()]" or "[Rollback()]" or "[QuickSave()]" or "[QuickLoad()]"
                or "{u}" or "{/u}" or "{i}" or "{/i}" or "{b}" or "{/b}"
            || Color.IsMatch(text) || Identifier.IsMatch(text)
            || (text.StartsWith("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ", StringComparison.Ordinal)
                && text.All(char.IsLetter));
    }
}
