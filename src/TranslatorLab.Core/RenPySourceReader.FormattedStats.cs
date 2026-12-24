using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    // Use the same indexed keys as the bridge's numeric UI cache. Read only
    // the visible literal. Arguments describe game state and stay in the game.
    private static readonly Regex DisplaySlot = new(@"\{\}|%d",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    internal static string? CompiledStatFormat(string expression,CancellationToken token)
    {
        if (!expression.Contains(".format",StringComparison.Ordinal) && !expression.Contains("%d",StringComparison.Ordinal))
            return null;
        using var reader = new StringReader("text " + expression);
        using var statements = ReadStatements(reader.ReadLine,token).GetEnumerator();
        if (!statements.MoveNext()) return null;
        var line = statements.Current;
        if (statements.MoveNext() || !line.Code.StartsWith("text \"\"",StringComparison.Ordinal)) return null;
        return ScreenStatFormat(line,line.Code[7..]);
    }

    private static string? ScreenStatFormat(LogicalLine line,string tail)
    {
        if (line.Strings.Count == 0 || line.Strings[0] is not { Triple:false,Raw:false } literal ||
            literal.Quote is not ('\'' or '"') || literal.Body.Length > 512 || tail.Length > 1024) return null;
        tail = tail.Trim();
        if (tail.EndsWith(':')) tail = tail[..^1].TrimEnd();
        var printf = tail.StartsWith('%');
        if (!printf && !tail.StartsWith(".format",StringComparison.Ordinal)) return null;
        var args = tail[(printf ? 1 : 7)..].TrimStart();
        if (args.Length < 3 || args[0]!='(' || args[^1]!=')') return null;

        // The projection has already replaced each quoted argument with "".
        // Count top-level arguments only. Reject trailing operations, unpacking
        // and malformed nesting without trying to interpret Python.
        var stack = new Stack<char>();
        int count = 1;
        bool value = false;
        foreach (var c in args.AsSpan(1,args.Length-2))
        {
            if (c == ' ') continue;
            if (c == ',' && stack.Count == 0)
            {
                if (!value || ++count > 8) return null;
                value = false;
                continue;
            }
            if (c is '(' or '[') stack.Push(c == '(' ? ')' : ']');
            else if (c is ')' or ']')
            {
                if (!stack.TryPop(out var close) || c != close) return null;
            }
            else if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or ',' or '"')) return null;
            value = true;
        }
        if (stack.Count != 0 || !value || DecodeMarked(literal.Body) is not { } source) return null;
        var label = DisplaySlot.Replace(source," ").Trim();
        if (!label.Any(char.IsLetter) || label.AsSpan().IndexOfAny("{}[]%/\\\n\r") >= 0 ||
            !GameTextCatalogScanner.IsPlayerVisibleCandidate(label)) return null;
        int slot = 0;
        var formatted = DisplaySlot.Replace(source,s =>
        {
            if (printf != (s.Value == "%d")) return s.Value;
            return "{" + (slot++).ToString(System.Globalization.CultureInfo.InvariantCulture) + "}";
        });
        if (slot != count || (printf ? source.Contains("{}") : source.Contains("%d"))) return null;
        return formatted.Trim();
    }
}
