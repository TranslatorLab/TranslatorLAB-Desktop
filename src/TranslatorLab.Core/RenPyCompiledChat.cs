using System.Globalization;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// A dedicated reader for compiled ls_seg data. Never evaluate a PyExpr.
internal static class RenPyCompiledChat
{
    private static readonly Regex FilePath = new(
        @"\Agame/data/chats/week([0-9]{2})/([a-z][a-z0-9_]{0,47})\.rpyc\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    internal static bool IsCandidate(string source) => FilePath.IsMatch(source);

    // Accept only bounded, one-line tuples of constants. Even fields which
    // cannot be displayed must parse before any message can be returned.
    private static readonly Regex Atom = new(
        """\G(?:'([^'\\\r\n]|\\['"\\]|\\u[0-9a-fA-F]{4})*'|"([^"\\\r\n]|\\['"\\]|\\u[0-9a-fA-F]{4})*"|[0-9]{1,9}(?:\.[0-9]{1,6})?|True|False|None)""",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromMilliseconds(100));

    private sealed class Row(string line)
    {
        private int pos, count;
        private bool Take(char c)
        {
            while (pos < line.Length && line[pos] == ' ') pos++;
            if (pos == line.Length || line[pos] != c) return false;
            pos++;
            return true;
        }
        private object? Value(int depth)
        {
            if (depth > 5 || ++count > 128) throw new FormatException();
            if (Take('('))
            {
                var fields = new List<object?>();
                while (!Take(')'))
                {
                    fields.Add(Value(depth + 1));
                    if (fields.Count > 1 && Take(')')) break;
                    if (!Take(',')) throw new FormatException();
                }
                return fields.ToArray();
            }
            var match = Atom.Match(line, pos);
            if (!match.Success) throw new FormatException();
            pos += match.Length;
            var value = match.Value;
            if (value[0] is '\'' or '"') return Regex.Unescape(value[1..^1]);
            if (value == "None") return null;
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return n;
            return false; // inert flag or delay
        }
        internal object?[] Read() => Value(0) is object?[] tuple && Take(',') && pos == line.Length
            ? tuple : throw new FormatException();
    }

    internal static IReadOnlyList<CatalogEntry> Read(string source, (string Name,string Body,int Line) define,
        CancellationToken token)
    {
        var path = FilePath.Match(source);
        if (!path.Success || define.Body.Length > 256 * 1024 || define.Line is <1 or >1_000_000) return [];
        string week = path.Groups[1].Value, key = path.Groups[2].Value, prefix = $"{key}:{week}:";
        var lines = define.Body.Split('\n');
        if (define.Name != $"ls_seg_{key}_{week}" || lines.Length is <5 or >4098 ||
            lines[0] != $"('{key}', {week.TrimStart('0')}, (" || lines[^1] != "))" ||
            lines[^2].Trim() != "('E',),") return [];
        var result = new List<CatalogEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int chapter = 0;
        try
        {
            for (int i = 1; i < lines.Length-1; i++)
            {
                token.ThrowIfCancellationRequested();
                if (lines[i].Length > 4096) return [];
                var row = new Row(lines[i]).Read();
                if (row is ["C", string segment] && Regex.IsMatch(segment, @"\Aw[0-9]{2}_d[0-9]{1,2}[a-z]?\z"))
                {
                    chapter++;
                    continue;
                }
                if (chapter == 0) return [];
                if (row is ["M", string id, string sender, int, string kind, string text, var extra])
                {
                    if (!id.StartsWith(prefix, StringComparison.Ordinal) || id.Length != prefix.Length + 4 ||
                        !id[prefix.Length..].All(char.IsAsciiDigit) || !ids.Add(id) ||
                        !Regex.IsMatch(sender, @"\A[a-z][a-z0-9_]{0,47}\z")) return [];
                    if (kind is "i" or "v" or "m" or "c" or "d") continue;
                    if (kind != "t" || extra != null) return [];
                    if (!text.Any(char.IsLetter) || !GameTextCatalogScanner.IsPlayerVisibleCandidate(text)) continue;
                    // Ren'Py chat bubbles are Text widgets, not Say statements.
                    result.Add(new("ui", text, "compiled-chat", source, $"line:{define.Line+i}")
                        { StoryChapter = chapter, StorySequence = i });
                }
                else if (row is not ["#" or "IF" or "J" or "P" or "T" or "L" or "S" or "F" or "A" or
                    "Q" or "EV" or "K" or "D" or "R" or "X" or "RM" or "CE" or "CS" or "W" or "U", ..]
                    && !(i == lines.Length-2 && row is ["E"])) return [];
            }
        }
        catch (Exception ex) when (ex is FormatException or RegexMatchTimeoutException or ArgumentException) { return []; }
        return result;
    }
}
