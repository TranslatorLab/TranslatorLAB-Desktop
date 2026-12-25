using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static class RenPyCompiledMetadata
{
    // Match a whole RGB or RGBA value only. A menu number, colored text
    // or a sentence containing a hex code is still ordinary visible text.
    internal static bool IsColorLiteral(string kind, string text)
    {
        if (kind is not ("ui" or "script") || text.Length is not (4 or 5 or 7 or 9) || text[0] != '#')
            return false;
        foreach (var c in text.AsSpan(1))
            if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }

    internal static bool IsRenPyHistory(string source) =>
        source.StartsWith("renpy-", StringComparison.OrdinalIgnoreCase)
        || source.StartsWith("renpy:", StringComparison.OrdinalIgnoreCase)
        || source.Contains(".rpy:", StringComparison.OrdinalIgnoreCase)
        || source.Contains(".rpyc:", StringComparison.OrdinalIgnoreCase);

    // Other metadata checks apply only to unmarked pickle literals.
    private static readonly Regex Identifier = new(@"\A_?[a-z][a-z0-9]*(?:_[a-z0-9]+)+(?:_%[ds])?\z");
    private static readonly Regex ResourceFormat = new(@"\A_?[a-z][a-z0-9]*(?:[-_](?:[a-z0-9]+|\{\}))+\z");
    private static readonly Regex LoopBinding = new(
        @"\A_?[a-z][a-z0-9_]*,\s*\(_?[a-z][a-z0-9_]*(?:,\s*_?[a-z][a-z0-9_]*)+\)\s*=\s*_sl2_i\z");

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

    private static readonly Regex DictionaryLookup = new(
        @"\A" + Variable + @"\[(?:""[a-z_][a-z_0-9]*""|'[a-z_][a-z_0-9]*')\]\.get\(" + Variable + @"\)\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // A screen action list can be inferred as UI or script depending on
    // whitespace. Match the complete expression only in the pickle fallback.
    private static readonly Regex LanguageActions = new(
        @"\A\[\s*Language\(\s*" + Variable + @"\s*\)\s*,\s*Return\(\s*\)\s*\]\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex CommonStrings = new(
        @"(?:\A|[!/])tl/[A-Za-z_][A-Za-z0-9_]*/common\.rpyc?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    internal static bool IsUnboundExpression(string kind, string text) =>
        ResourceKey.IsMatch(text) || DictionaryLookup.IsMatch(text)
        || kind is "ui" or "script" && text.StartsWith('[') && LanguageActions.IsMatch(text)
        || kind == "script" && ScriptExpression.IsMatch(text);

    internal static bool IsControl(CatalogEntry entry)
    {
        // This exact engine diagnostic also occurs as an old/new pair in
        // common.rpy. Keep actual game text and all other strings in that file.
        if (entry.Kind == "ui" && entry.StoryChapter == 0 && entry.Context == "translate:strings"
            && entry.Text == "While unpacking {}, unknown type {}."
            && CommonStrings.IsMatch(entry.Source)) return true;
        if (IsColorLiteral(entry.Kind, entry.Text)
            && entry.Source.EndsWith("LiveTranslatorData/runtime-misses.tsv", StringComparison.OrdinalIgnoreCase)
            && IsRenPyHistory(entry.Context)) return true;
        if (entry.Kind is not ("ui" or "script") || entry.StoryChapter != 0
            || !entry.Node.StartsWith("pickle@0x", StringComparison.Ordinal)
            || !(entry.Source.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase)
                || entry.Source.EndsWith(".rpymc", StringComparison.OrdinalIgnoreCase))) return false;
        var text = entry.Text;
        var context = entry.Context;
        if (context.StartsWith("compiled-literal:", StringComparison.Ordinal))
        {
            var field = context[(context.LastIndexOf(':') + 1)..];
            if (IsColorLiteral(entry.Kind, text) && !GameTextCatalogScanner.IsRenPyVisibleField(field)) return true;
            if (field is "img" or "image" or "slot" or "_save_name")
                return text.Contains("{}",StringComparison.Ordinal) && ResourceFormat.IsMatch(text);
            if (field.Length != 0) return false;
        }
        else if (!context.StartsWith("compiled:", StringComparison.Ordinal)) return false;
        else if (IsUnboundExpression(entry.Kind, text)) return true;
        if (IsColorLiteral(entry.Kind, text)) return true;
        if (entry.Kind == "script") return LoopBinding.IsMatch(text);
        return text is "[Skip()]" or "[Rollback()]" or "[QuickSave()]" or "[QuickLoad()]"
                or "{u}" or "{/u}" or "{i}" or "{/i}" or "{b}" or "{/b}"
            || Identifier.IsMatch(text)
            || (text.StartsWith("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ", StringComparison.Ordinal)
                && text.All(char.IsLetter));
    }
}
