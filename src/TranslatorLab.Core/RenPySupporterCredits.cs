using System.Globalization;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// A supporter's handle is an attribution. Do not change its spelling or
// suppress a separate occurrence of the same text anywhere in the game.
internal static class RenPySupporterCredits
{
    private static readonly Regex Signature = new(
        @"\A\{color=#(?<color>[0-9a-fA-F]{6})\}(?<name>\p{Lu}\p{Ll}{1,23}(?:[0-9]{1,6}| \p{Lu}\p{Ll}{1,15})?)\{/color\}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static HashSet<CatalogEntry>? Find(IEnumerable<CatalogEntry> entries)
    {
        HashSet<CatalogEntry>? credits = null;
        foreach (var file in entries.Where(row => row.Context == "screen:about")
                     .GroupBy(row => row.Source, StringComparer.Ordinal))
        {
            if (!RenPyCompiledMetadata.BaseScriptName(file.Key).Equals("screens.rpy", StringComparison.OrdinalIgnoreCase)
                || !file.Any(Heading)) continue;
            var screen = file.Select(row => (Row: row, Line: Line(row.Node))).OrderBy(x => x.Line).ToArray();
            var heading = Array.FindIndex(screen, item => Heading(item.Row));
            // Require a complete terminal list. A branch, a second heading,
            // a button or an unlocated row makes the evidence ambiguous.
            if (screen[0].Line == 0 || screen.Length - heading - 1 < 3
                || heading > 0 && screen[heading - 1].Line == screen[heading].Line) continue;
            var names = new HashSet<string>(StringComparer.Ordinal);
            string? color = null;
            int handles = 0;
            for (int i = heading + 1; i < screen.Length; i++)
            {
                var (row, line) = screen[i];
                int gap = line - screen[i - 1].Line;
                if (!PlainUi(row) || gap != 1 && !(i == heading + 1 && gap == 2)) break;
                var match = Signature.Match(row.Text);
                if (!match.Success) break;
                color ??= match.Groups["color"].Value;
                var name = match.Groups["name"].Value;
                if (color != match.Groups["color"].Value || !names.Add(name)) break;
                if (char.IsAsciiDigit(name[^1])) handles++;
            }
            // A list of title-cased labels alone could be ordinary UI.
            if (handles < 2 || names.Count != screen.Length - heading - 1) continue;
            credits ??= new(ReferenceEqualityComparer.Instance);
            for (int i = heading + 1; i < screen.Length; i++) credits.Add(screen[i].Row);
        }
        return credits;
    }

    private static bool PlainUi(CatalogEntry row) => row.Kind == "ui" && row.StoryChapter == 0
        && row.StorySequence == 0 && row.ChoiceFlow == 0 && row.ChoiceMenu == 0;

    private static bool Heading(CatalogEntry row) => PlainUi(row)
        && row.Text is "Special thanks to our supporters:" or "Special thanks to our most dedicated supporters:";

    private static int Line(string node) => node.StartsWith("line:", StringComparison.Ordinal)
        && int.TryParse(node.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 0;
}
