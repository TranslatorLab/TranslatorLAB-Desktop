using System.Text.RegularExpressions;
using static TranslatorLab.App.CreatorRenPy;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    // An imagebutton can use a separate Text displayable for its visible
    // caption. The bridge reads that widget as UI, not as a menu caption.
    private sealed class ScreenHover
    {
        private static readonly Regex Global = Pattern(@"default +(?<id>" + Id + @") *= *""""");
        private static readonly Regex Sink = Pattern(@"text +(?<id>" + Id +
            @")(?: +(?:xpos|ypos|xalign|yalign|xanchor|yanchor|size) +[+-]?[0-9.]+)* *:?");
        private static readonly Regex Start = Pattern(@"hovered +SetVariable *\( *"""" *, *"""" *\)");
        private static readonly Regex End = Pattern(@"unhovered +SetVariable *\( *"""" *, *"""" *\)" +
            @"(?: +action +Return *\( *"""" *\))?");
        private static readonly Regex SizeVariable = new(@"\A\{size=\[" + Id + @"\]\}",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        private sealed class Display
        {
            internal bool Visible;
            internal readonly List<(string Text,string Context,int Line)> Pending = [];
        }

        // A file-level empty store string may be shared between a HUD and
        // its overlay. Otherwise the full pattern must occur in one screen.
        private readonly Dictionary<string,Display> _globals = new(StringComparer.Ordinal);
        private readonly Dictionary<string,Display> _local = new(StringComparer.Ordinal);
        private int _button = -1, _count, _characters;
        private (string Id,string Text,int Line,int Indent)? _pending;

        internal void BeginScreen()
        {
            _button = -1;
            _pending = null;
            _local.Clear();
        }

        private Display? Find(string name)
        {
            if (_globals.TryGetValue(name,out var display) || _local.TryGetValue(name,out display)) return display;
            if (_local.Count >= 512) return null;
            return _local[name] = new Display();
        }

        internal void Observe(LogicalLine row,int screen,string context,bool inInit,
            Action<string,string,string,int> emit,CancellationToken token)
        {
            var code = row.Code;
            if (screen < 0)
            {
                if ((row.Indent == 0 || inInit) && _globals.Count < 512 && code.Length <= 192 &&
                    code.StartsWith("default ",StringComparison.Ordinal) && row.Strings is [{ Body.Length:0, Triple:false, Raw:false }] &&
                    Global.Match(code) is { Success:true } declaration)
                    _globals.TryAdd(declaration.Groups["id"].Value,new Display());
                return;
            }
            var pending = _pending;
            _pending = null;
            if (row.Indent <= _button) _button = -1;
            if (code == "imagebutton:")
            {
                _button = row.Indent;
                return;
            }
            if (code.Length > 512) return;
            if (code.StartsWith("text ",StringComparison.Ordinal) && Sink.Match(code) is { Success:true } sink
                && Find(sink.Groups["id"].Value) is { Visible:false } display)
            {
                display.Visible = true;
                foreach (var option in display.Pending)
                {
                    token.ThrowIfCancellationRequested();
                    emit(option.Text,"ui",option.Context,option.Line);
                }
                display.Pending.Clear();
                return;
            }
            if (_button < 0 || _count >= 8192 || _characters >= 2_000_000) return;
            if (pending is { } optionRow && row.Indent == optionRow.Indent &&
                End.IsMatch(code) && row.Strings is [var reset,{ Body.Length:0 },..] &&
                reset.Body == optionRow.Id && Find(optionRow.Id) is { } target)
            {
                ++_count;
                _characters += optionRow.Text.Length;
                if (target.Visible) emit(optionRow.Text,"ui",context,optionRow.Line);
                else target.Pending.Add((optionRow.Text,context,optionRow.Line));
                return;
            }
            if (!code.StartsWith("hovered ",StringComparison.Ordinal) || !Start.IsMatch(code) ||
                row.Strings is not [var key,var value] || key.Raw || key.Triple || value.Raw || value.Triple ||
                key.Quote == '\x60' || value.Quote == '\x60' || key.Body.Length > 128 || !PlainVariable.IsMatch(key.Body) ||
                value.Body.Length > 1024 || DecodeMarked(value.Body) is not { } text || !Visible(text)) return;
            _pending = (key.Body,text,value.Number,row.Indent);
        }

        private static bool Visible(string text)
        {
            // Check only the words here. Keep every original tag, substitution
            // and formatting detail in the key sent to the normal UI protector.
            var probe = SizeVariable.Replace(text,"{size=1}",1);
            var words = PlainDisplay(probe);
            if (words is null && probe.StartsWith("{size=",StringComparison.Ordinal)
                && probe.EndsWith("{/size}",StringComparison.Ordinal))
            {
                // Some labels omit the opening brace of their final color
                // closer. The UI protector keeps that exact literal suffix.
                const string truncated = "/color}{/size}";
                words = probe.EndsWith(truncated,StringComparison.Ordinal)
                    && !probe.EndsWith("{" + truncated,StringComparison.Ordinal)
                    ? PlainDisplay(probe.Insert(probe.Length-truncated.Length,"{"))
                    : PlainDisplay(probe.Insert(probe.Length-"{/size}".Length,"{/color}"));
            }
            return words is { Length:>0 } && !words.Contains('_') && words.Any(char.IsLetter)
                && GameTextCatalogScanner.IsPlayerVisibleCandidate(words);
        }
    }
}
