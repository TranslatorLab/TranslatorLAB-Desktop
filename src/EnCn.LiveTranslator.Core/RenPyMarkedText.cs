using System.Text;

namespace EnCn.LiveTranslator.App;

internal static partial class RenPySourceReader
{
    // A code container is never a translation unit. Only literal values of
    // named display fields or a known display call qualify, even with _(...).
    internal const int MaxContainerBytes = 1024 * 1024;
    // Keep the byte prefilter and decoded form in sync. Calls can also
    // occur inside a screen action list or an assignment expression.
    internal static bool HasDisplayCall(ReadOnlySpan<byte> value) =>
        value.IndexOf("renpy.say"u8)>=0 || value.IndexOf("renpy.notify"u8)>=0 || value.IndexOf("renpy.input"u8)>=0 ||
        value.IndexOf("Notify"u8)>=0 || value.IndexOf("Confirm"u8)>=0;

    private static bool HasDisplayCall(string value) =>
        value.Contains("renpy.say",StringComparison.Ordinal) || value.Contains("renpy.notify",StringComparison.Ordinal) || value.Contains("renpy.input",StringComparison.Ordinal) ||
        value.Contains("Notify",StringComparison.Ordinal) || value.Contains("Confirm",StringComparison.Ordinal);

    internal static bool ReadMarkedContainer(string source, CancellationToken token, Action<string> add, Action<string>? dialogue=null)
    {
        if (source.Length > MaxContainerBytes || !source.Contains('(') || (!source.Contains("_(", StringComparison.Ordinal) && !HasDisplayCall(source))) return false;
        bool displayCall = false;
        using var reader = new StringReader(source);
        int count = 0;
        foreach (var statement in ReadStatements(reader.ReadLine, token))
        {
            displayCall |= ReadMarked(statement, token, (text, _) => { if (++count <= 4096) add(text); },
                dialogue:(text,_)=>{if(++count<=4096)(dialogue??add)(text);});
            if (count >= 4096) break;
        }
        return displayCall;
    }

    // A screen for loop over literal rows. Only the first (label) column
    // is display data. Do not generalize this to arbitrary action arguments.
    private const string RowValue = @"(?:[\w.]+|-?\d+|""""|_{1,2} *\( *"""" *\))";
    private const string ScreenRow = @"\( *" + RowValue + @" *, *(?:" + RowValue + @" *, *)*(?:" + RowValue + @")? *\)";
    private static readonly System.Text.RegularExpressions.Regex ScreenRows = CreatorRenPy.Pattern(
        @"for +\w+(?: *, *\w+)* +in +[\[(] *" + ScreenRow + @"(?: *, *" + ScreenRow + @")* *,? *[\])] *:");
    private static readonly System.Text.RegularExpressions.Regex NotificationTitle = CreatorRenPy.Pattern(
        @"(?:.*[^\w.])?Function *\( *[\w.]+ *, *message *= *[\w.]+ *, *title *= *");

    // Match only tokenized, explicitly translated notification data. Do not
    // descend into arbitrary append calls or execute formatting arguments.
    private const string NotificationString = @"_{1,2} *\( *"""" *\)";
    private static readonly System.Text.RegularExpressions.Regex FormattedNotification = CreatorRenPy.Pattern(
        @"(?:\$ *)?(?:(?:notify_queue|notification_queue|notifications)\.append|renpy\.notify|Notify) *\( *" +
        NotificationString + @" *\.format *\( *" + NotificationString +
        @"(?: *, *" + NotificationString + @"){0,3} *,? *\) *\)");

    private static bool ReadMarked(LogicalLine statement, CancellationToken token, Action<string,int> add, bool callsOnly=false, Action<string,int>? dialogue=null)
    {
        var code = statement.Code;
        if (statement.Strings.Count == 0 || !code.Contains('(')) return false;
        bool calls = HasDisplayCall(code);
        if (!calls && !code.Contains("_(", StringComparison.Ordinal)) return false;
        bool rows=callsOnly && code.StartsWith("for ",StringComparison.Ordinal) && ScreenRows.IsMatch(code);
        HashSet<(int Line,string Text,bool Spoken)>? seen = null;
        if(statement.Strings.Count is >=2 and <=5 && code.Length<=16384 &&
           code.Contains(".format",StringComparison.Ordinal) && FormattedNotification.IsMatch(code))
        {
            if(statement.Strings.Any(s=>s.Raw || s.Triple || s.Body.Length is 0 or >8192))return true;
            string? template=DecodeMarked(statement.Strings[0].Body);
            if(template!=null && CreatorRenPy.PrepareForTranslation(template) is {} draft &&
               draft.Tokens.Count==statement.Strings.Count-1 &&
               draft.Tokens.Values.All(t=>t.Length==4 && RenPyTextProtector.QuotedSlot(t,0)))
            {
                foreach(var literal in statement.Strings)Accept(literal);
            }
            return true;
        }
        int cursor=0, depth=0, callOpen=-1;
        bool displayCall = false;
        foreach (var literal in statement.Strings)
        {
            token.ThrowIfCancellationRequested();
            var before = code.AsSpan(0, literal.Offset).TrimEnd();
            if (calls)
            {
                int opened=AdvanceDisplayScope(code, ref cursor, literal.Offset, ref depth);
                if (opened>=0) callOpen=opened;
            }
            if (depth>0)
            {
                displayCall = true;
                bool spoken=callOpen>=0 && code.AsSpan(0,callOpen).TrimEnd().EndsWith("renpy.say",StringComparison.Ordinal);
                if (DisplayArgument(before, code.AsSpan(literal.Offset+2), depth, callOpen,spoken) && !literal.Raw && !literal.Triple && literal.Body.Length is >0 and <=8192)
                    Accept(literal,spoken);
                continue;
            }
            if (literal.Raw || literal.Triple || literal.Body.Length is 0 or > 8192) continue;
            if (!before.EndsWith("_(".AsSpan(), StringComparison.Ordinal)) continue;
            before = before[..^2];
            if (before.EndsWith("_".AsSpan(), StringComparison.Ordinal)) before = before[..^1];
            before = before.TrimEnd();
            if (before.IsEmpty || before[^1] is not ('=' or '(')) continue;
            bool field = before[^1] == '=';
            before = before[..^1].TrimEnd();
            int i = before.Length;
            while (i > 0 && (char.IsLetterOrDigit(before[i-1]) || before[i-1] is '_' or '.')) i--;
            var name = before[i..];
            // Tuples of (translated label, value) in literal lists also occur
            // in data-driven menus. Never consume their value or callback.
            var outer = before.TrimEnd();
            bool tuple = !field && name.IsEmpty && !outer.IsEmpty && (outer[^1] is '[' or ',' || rows && outer[^1]=='(' && outer[..^1].TrimEnd().EndsWith(" in",StringComparison.Ordinal));
            if (callsOnly && !(tuple && rows) && !(!field && name is "Text") &&
                !(field && name is "title" && literal.Offset<=16384 && NotificationTitle.IsMatch(code.AsSpan(0,literal.Offset-2))))
                continue;
            if (!tuple && (field ? name is not ("title" or "description" or "message" or "caption" or "tooltip" or "prompt" or "text" or "body" or "name" or "hint" or "display_name" or "subtitle" or "desc")
                      : name is not ("renpy.notify" or "renpy.input" or "Text" or "Confirm"))) continue;
            var after = code.AsSpan(literal.Offset + 2).TrimStart();
            if (after.IsEmpty || after[0] != ')') continue;
            after = after[1..].TrimStart();
            if (tuple && (after.IsEmpty || after[0] != ',')) continue;
            if (!after.IsEmpty && after[0] is not (',' or ')' or ']' or '}')) continue;
            Accept(literal);
        }
        return displayCall;

        void Accept(SourceString literal,bool spoken=false)
        {
            var text = DecodeMarked(literal.Body);
            if (text != null && text.Any(char.IsLetter) && GameTextCatalogScanner.IsPlayerVisibleCandidate(text))
            {
                seen ??= new();
                if (seen.Add((literal.Number,TextIdentity.Canonicalize(text),spoken)))
                    (spoken ? dialogue??add : add)(text,literal.Number);
            }
        }
    }

    // Calls have already been tokenized. The source reader uses empty
    // string tokens, and the compiled heuristic skips quoted spans itself.
    internal static int AdvanceDisplayScope(string code,ref int cursor,int stop,ref int depth)
    {
        int opened=-1;
        for (;cursor<stop;cursor++)
        {
            if (code[cursor]=='(')
            {
                if (depth>0) depth++;
                else if (IsDisplayFunction(code.AsSpan(0,cursor)))
                {
                    opened=cursor;
                    depth=1;
                }
            }
            else if (depth>0 && code[cursor]==')') depth--;
        }
        return opened;
    }

    private static bool IsDisplayFunction(ReadOnlySpan<char> prefix)
    {
        var before=prefix.TrimEnd();
        int start=before.Length;
        while (start>0 && (char.IsLetterOrDigit(before[start-1]) || before[start-1] is '_' or '.')) start--;
        return before[start..] is "renpy.say" or "renpy.notify" or "renpy.input" or "Notify" or "Confirm"
            && !before[..start].TrimEnd().EndsWith(".",StringComparison.Ordinal);
    }

    // In renpy.say(who, what, ...), the speaker is never a translation candidate.
    // The lexer replaced each literal with two quotes. Accept a simple speaker,
    // a quoted name or what=, but never a nested call or a later argument.
    private static readonly System.Text.RegularExpressions.Regex SayPrefix = CreatorRenPy.Pattern(
        """\s*(?:(?:who\s*=\s*)?(?:""|[\p{L}_][\p{L}\p{N}_]*(?:\.[\p{L}_][\p{L}\p{N}_]*)*)\s*,\s*(?:what\s*=\s*)?|what\s*=\s*)""");

    // Inspect the first argument or a direct prompt/message keyword. The rest can include a player's
    // default input, internal labels, action objects or credentials.
    private static bool DisplayArgument(ReadOnlySpan<char> before,ReadOnlySpan<char> after,int depth,int callOpen,bool spoken)
    {
        bool marked = before.EndsWith("_(",StringComparison.Ordinal);
        if (marked)
        {
            before = before[..^2];
            if (!before.IsEmpty && before[^1]=='_') before=before[..^1];
            before=before.TrimEnd();
        }
        if(spoken)
        {
            if(depth!=(marked?2:1) || before.Length<=callOpen || before.Length-callOpen>1024 ||
               !SayPrefix.IsMatch(before[(callOpen+1)..]))return false;
        }
        else if (!before.IsEmpty && before[^1]=='=')
        {
            if (depth!=(marked?2:1) || callOpen<0) return false;
            var field=before[..^1].TrimEnd();
            var function=before[..callOpen].TrimEnd();
            bool prompt=function.EndsWith("Confirm",StringComparison.Ordinal)
                || function.EndsWith("renpy.input",StringComparison.Ordinal);
            string key=prompt?"prompt":"message";
            if (!field.EndsWith(key,StringComparison.Ordinal)) return false;
            var preceding=field[..^key.Length].TrimEnd();
            if (preceding.IsEmpty || preceding[^1] is not ('(' or ',')) return false;
        }
        else if (before.IsEmpty || before[^1]!='(' || !IsDisplayFunction(before[..^1])) return false;
        after=after.TrimStart();
        if (marked)
        {
            if (after.IsEmpty || after[0]!=')') return false;
            after=after[1..].TrimStart();
        }
        return !after.IsEmpty && after[0] is ',' or ')';
    }

    // Python literals do not use the whitespace/escape rules of say statements.
    private static string? DecodeMarked(string value)
    {
        var result = new StringBuilder(value.Length);
        for (int i=0; i<value.Length; i++)
        {
            char c = value[i];
            if (char.IsControl(c)) return null;
            if (c == '\\')
            {
                if (++i >= value.Length) return null;
                c = value[i] switch { 'n'=>'\n', 't'=>'\t', '\\' or '\'' or '"'=>value[i], _=>'\0' };
                if (c == '\0') return null;
            }
            result.Append(c);
        }
        return result.ToString();
    }
}
