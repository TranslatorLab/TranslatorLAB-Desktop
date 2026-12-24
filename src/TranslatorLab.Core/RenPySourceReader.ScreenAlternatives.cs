using System.Text;
using System.Text.RegularExpressions;
using static TranslatorLab.App.CreatorRenPy;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    // A closing style tag contains a slash. Applying the generic asset-path
    // filter to the tagged string loses short labels with no spaces. Check the
    // visible words, but keep the original tagged cache key and line position.
    private static readonly Regex StaticStyle = Pattern(
        @"(?:b|i|s|u|(?:color|outlinecolor)=#?(?:[a-fA-F0-9]{3,4}|[a-fA-F0-9]{6}|[a-fA-F0-9]{8})|size=[+-]?[0-9]{1,3}|alpha=1(?:\.0{1,3})?)");
    private static readonly Regex SayInterjection = Pattern(@"--\p{L}{1,20}[!?]?-- +\p{L}.+");

    // A fraction after a stat value is visible UI, not an asset path.
    private static readonly Regex CounterFraction = Pattern(
        @"[\p{L}][\p{L}\p{M} \-]{0,63} *[:：] *\[" + Id + @"(?:\(\))?\] */ *[0-9]{1,8}");

    internal static bool VisibleDisplayException(string kind,string text)
    {
        if (kind is not ("ui" or "menu" or "dialogue") || text.Length > 8192) return false;
        if (kind == "ui" && text.Length <= 256 && CounterFraction.IsMatch(text)) return true;
        if (kind == "dialogue" && text.StartsWith("--",StringComparison.Ordinal))
            return SayInterjection.IsMatch(text) && text.AsSpan().IndexOfAny("/\\{}<>=") < 0;
        if (!text.Contains("{/",StringComparison.Ordinal) || PlainDisplay(text) is not { } visible) return false;
        return visible.Length > 0 && !visible.Contains('_') && GameTextCatalogScanner.IsPlayerVisibleCandidate(visible);
    }

    // Only literal style tags and simple store identifiers are recognized.
    // Never execute substitutions or count their identifiers as visible words.
    private static string? PlainDisplay(string value, bool preserveVariables = false)
    {
        var result = new StringBuilder(value.Length);
        var tags = new Stack<string>();
        for (int i=0;i<value.Length;i++)
        {
            char c = value[i];
            if (c is '}' or ']' or '/' or '\\' or '<' or '>') return null;
            if (c is not ('{' or '[')) { result.Append(c); continue; }
            int end = value.IndexOf(c == '{' ? '}' : ']',i+1);
            if (end < 0 || end-i > 130) return null;
            string token = value[(i+1)..end];
            if (c == '[')
            {
                if (!PlainVariable.IsMatch(token)) return null;
                if (preserveVariables) result.Append(value,i,end-i+1);
            }
            else if (token.StartsWith('/'))
            {
                if (!tags.TryPop(out var name) || name != token[1..]) return null;
            }
            else
            {
                if (tags.Count == 12 || !StaticStyle.IsMatch(token)) return null;
                int separator = token.IndexOf('=');
                tags.Push(separator < 0 ? token : token[..separator]);
            }
            i=end;
        }
        return tags.Count == 0 ? result.ToString().Trim() : null;
    }

    private static readonly Regex LiteralChoice = Pattern(
        @"\$ +(?<variable>" + Id + @") *= *renpy\.random\.choice *\( *\[ *"""" *(?:,? *"""" *)*,? *\] *\)");
    private static readonly Regex SubstituteScreen = Pattern(
        @"text +renpy\.substitute *\( *"""" *(?<size>% *" + Id + @")? *\) *:?");
    private static readonly Regex WholeSubstitution = Pattern(@"\[(?<variable>" + Id + @")\]");

    private static void TrackScreenAlternatives(LogicalLine statement, bool screen, bool story,
        CharacterDefinitions scope, string file, int offset, CancellationToken token)
    {
        var code = statement.Code;
        if (screen)
        {
            TrackWeekdayDisplay(statement,scope,file,offset);
            if (statement.Strings is not [var value] || value.Raw || value.Triple || value.Body.Length > 512
                || !code.StartsWith("text ",StringComparison.Ordinal)
                || SubstituteScreen.Match(code) is not { Success:true } display
                || DecodeMarked(value.Body) is not { } template) return;
            // A dynamic size is layout only. Do not accept other formatting,
            // extra text, expressions or a template with multiple variables.
            if (display.Groups["size"].Success)
            {
                int pos = template.IndexOf("{size=%d}",StringComparison.Ordinal);
                if (pos < 0 || template.Count(c=>c=='%') != 1) return;
                template = template.Replace("{size=%d}","{size=1}",StringComparison.Ordinal);
            }
            if (PlainDisplay(template,preserveVariables:true) is { } plain &&
                WholeSubstitution.Match(plain) is { Success:true } match)
                scope.ShowVariable(match.Groups["variable"].Value);
            return;
        }
        if (!story || code[0] != '$' || statement.Strings.Count > 128 ||
            !code.Contains("renpy.random.choice",StringComparison.Ordinal) ||
            LiteralChoice.Match(code) is not { Success:true } assignment) return;
        var variable = assignment.Groups["variable"].Value;
        if (variable.Length > 128 || statement.Strings.Any(s=>s.Raw || s.Triple || s.Quote == '\x60')) return;
        for (int i=0;i<statement.Strings.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            // Python concatenates adjacent string literals without a comma.
            // Preserve their one exact display value, or skip the entire item.
            int start = i;
            var value = new StringBuilder();
            bool valid = true;
            while (true)
            {
                var literal = statement.Strings[i];
                if (literal.Body.Length > 4096 || DecodeMarked(literal.Body) is not { } fragment ||
                    value.Length + fragment.Length > 4096) valid = false;
                else value.Append(fragment);
                if (i+1 == statement.Strings.Count ||
                    code.AsSpan(literal.Offset,statement.Strings[i+1].Offset-literal.Offset).Contains(',')) break;
                ++i;
            }
            if (!valid || value.Length == 0) continue;
            string text = value.ToString();
            if (PlainDisplay(text) is not { } visible || visible.Contains('_') ||
                !GameTextCatalogScanner.IsPlayerVisibleCandidate(visible)) continue;
            scope.AddAlternative(variable,text,file,offset+statement.Strings[start].Number);
        }
    }

    // A screen and the label feeding it can be in opposite archive order.
    // Only a confirmed, whole-label display is evidence. A random list on
    // its own can instead contain event names, asset paths or control values.
    internal sealed partial class CharacterDefinitions
    {
        private readonly HashSet<string> _screenVariables = new(StringComparer.Ordinal);
        private readonly List<(string Variable,string Text,string File,int Line)> _screenOptions = [];
        private int _optionCharacters;

        internal void ShowVariable(string variable)
        {
            if (_screenVariables.Count < 4096) _screenVariables.Add(variable);
        }

        internal void AddAlternative(string variable,string text,string file,int line)
        {
            if (_screenOptions.Count >= 65536 || _optionCharacters + text.Length > 4_000_000) return;
            _optionCharacters += text.Length;
            _screenOptions.Add((variable,text,file,line));
        }

        internal void ResolveScreenAlternatives(Action<string,string,int> emit,CancellationToken token)
        {
            ResolveWeekdayDisplays(emit,token);
            foreach (var option in _screenOptions)
            {
                token.ThrowIfCancellationRequested();
                if (_screenVariables.Contains(option.Variable)) emit(option.Text,option.File,option.Line);
            }
        }
    }
}
