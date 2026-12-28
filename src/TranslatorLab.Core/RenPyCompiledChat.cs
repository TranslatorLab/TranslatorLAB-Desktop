using System.Globalization;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Read only recognized chat structures. Never evaluate a PyExpr.
internal static class RenPyCompiledChat
{
    // A conversation script appends a single sender/message pair. Do not
    // generalize to other append calls or escaped Python strings.
    private const RegexOptions LiteralOptions = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex PhoneScript = new(@"\A(?<act>act[0-9]{1,3})_phone_convo\.rpyc\z", LiteralOptions);
    private static readonly Regex AppendPair = new(
        @"\A(?<left>[a-z][a-z0-9]*)_(?<right>[a-z][a-z0-9]*)_(?:new|dialogue)[ \t]*\.append\([ \t]*\{[ \t]*" +
        @"""(?<sender>[a-z][a-z0-9]*)""[ \t]*:[ \t]*(?<prefix>f?)""(?<body>[^""\\\r\n]+)""[ \t]*\}[ \t]*\)\z",
        LiteralOptions);
    private static readonly Regex ChoiceId = new(@"\A(?<act>act[0-9]{1,3})_choice[0-9]{1,5}\z", LiteralOptions);
    private static readonly Regex NameSlot = new(@"\A\{[a-z][a-z0-9]*_name\}\z", LiteralOptions);

    // A null body on success denotes a choice reference or a dynamic message
    // whose actual UI key is only known after Python formats the name.
    internal static bool TryReadPhoneAppend(CatalogEntry entry, out string? body)
    {
        body = null;
        if (entry.Kind != "script" || entry.Text.Length > 4096
            || !entry.Context.EndsWith("_phone_convo.rpyc", StringComparison.Ordinal)
            || !RenPyCompiledMetadata.IsUnboundPickle(entry)) return false;
        var file = PhoneScript.Match(entry.Context["compiled:".Length..]);
        if (!file.Success) return false;
        var pair = AppendPair.Match(entry.Text);
        if (!pair.Success) return false;
        var sender = pair.Groups["sender"].Value;
        var message = pair.Groups["body"].Value;
        bool formatted = pair.Groups["prefix"].Length != 0;
        if (sender == "choice")
        {
            var id = ChoiceId.Match(message);
            return !formatted && id.Success && id.Groups["act"].Value == file.Groups["act"].Value;
        }
        if (sender is not ("wifey" or "hubby")
            && sender != pair.Groups["left"].Value && sender != pair.Groups["right"].Value) return false;
        if (formatted && message.AsSpan().IndexOfAny('[', ']') >= 0) return false;
        if (message.AsSpan().IndexOfAny('{', '}') >= 0)
        {
            if (!formatted || !message.Contains(' ') || message.Contains('/')) return false;
            int start = message.IndexOf('{'), end = message.IndexOf('}');
            if (start < 0 || end <= start || !NameSlot.IsMatch(message.AsSpan(start, end - start + 1))
                || message.AsSpan(end + 1).IndexOfAny('{', '}') >= 0) return false;
            // Do not synthesize [name] or {name} UI keys. The game has
            // already substituted a name by the time the bridge sees it.
            return (start == 0 || message[start - 1] == ' ')
                && (end + 1 == message.Length || message[end + 1] is ' ' or '.' or ',' or '!' or '?')
                && message.Remove(start, end - start + 1).Any(char.IsLetter);
        }
        if (!GameTextCatalogScanner.IsPlayerVisibleCandidate(message)
            || RenPyCompiledMetadata.IsBarePngResource(message)
            || RenPyCompiledMetadata.IsPotentialAsset(message) || ChoiceId.IsMatch(message)) return false;
        body = message;
        return true;
    }

    // A verified phone message is UI even if the same text was spoken or
    // chosen earlier. A bare pickle offset otherwise denotes a loose alias
    // to CatalogAdmission. Repair older extracted rows on read as well.
    internal static CatalogEntry MarkPhoneBody(CatalogEntry entry) =>
        entry.Kind == "ui" && entry.Context == "compiled-chat"
        && RenPyCompiledMetadata.IsBarePicklePosition(entry)
        && PhoneScript.IsMatch(RenPyCompiledMetadata.BaseScriptName(entry.Source))
            ? entry with { Node = entry.Node + "/marked:message" }
            : entry;

    // CatalogAdmission can discard an unmarked pickle alias if a matching
    // dialogue or choice came first. Such an alias cannot replace the
    // verified message. Both locations still share a single UI request.
    internal static bool IsIndependentUi(CatalogEntry entry) =>
        entry.Kind == "ui" && !entry.Context.StartsWith("translate:", StringComparison.Ordinal)
        && !RenPyCompiledMetadata.BaseScriptName(entry.Source).IsEmpty
        && (entry.StoryChapter > 0 || !entry.Source.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase)
            || !entry.Node.StartsWith("pickle@0x", StringComparison.Ordinal)
            || entry.Node.Contains("/marked:", StringComparison.Ordinal));

    // send_phone_message stores the second argument in a Text widget. Keep
    // the bridge's UI key, but give consecutive messages in a channel their
    // own story context. Photo paths, channel IDs and senders are not text.
    internal sealed class Phone(string source, Action<CatalogEntry>? emit, int offset, bool compiled)
    {
        private static readonly string[] Fields =
            ["sender", "message_text", "channel_name", "message_kind", "summary_alt", "image_x", "image_y", "do_pause"];
        private static readonly Regex Sender = new(
            @"\A[A-Za-z_][A-Za-z0-9_]*(?:\[""""\])?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        private static readonly Regex Channel = new(
            @"\A[A-Za-z0-9_][-A-Za-z0-9_:.]{0,95}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        private static readonly Regex Asset = new(
            @"\.(?:jpg|jpeg|webp|png|gif|avif|webm|mp4|mp3|ogg|wav)\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        private string? lastChannel;
        private int chapter, lastIndent;

        // The statement reader already replaced each string by "". A comma
        // inside a message can never shift the kind or channel argument.
        internal bool Read(RenPySourceReader.LogicalLine line, bool allowCall = true)
        {
            const string call = "send_phone_message";
            var previous = lastIndent == line.Indent ? lastChannel : null;
            lastChannel = null;
            lastIndent = line.Indent;
            var code = line.Code.AsSpan();
            if (code.StartsWith("$")) code = code[1..].TrimStart();
            if (!allowCall || !code.StartsWith(call, StringComparison.Ordinal)) return false;
            code = code[call.Length..].TrimStart();
            if (!code.StartsWith("(")) return false;
            // Recognized calls must not fall through to loose literal
            // discovery, even when the actual payload is dynamic or media.
            if (emit == null || code.Length > 1024 || code[^1] != ')' || line.Strings.Count > 8) return true;
            var position = line.Code.Length - code.Length + 1;
            int present = 0, positional = 0;
            bool named = false;
            string? message = null, channel = null;
            string kind = "0";
            var arguments = code[1..^1].TrimEnd();
            if (arguments.EndsWith(",")) arguments = arguments[..^1];
            foreach (var part in arguments.ToString().Split(','))
            {
                int equals = part.IndexOf('=');
                if (equals < 0 && named) return true;
                named |= equals >= 0;
                int field = equals < 0 ? positional++ : Array.IndexOf(Fields, part[..equals].Trim());
                if (field < 0 || field >= Fields.Length || (present & (1 << field)) != 0) return true;
                present |= 1 << field;
                var arg = part[(equals + 1)..].Trim();
                if (arg.Length == 0) return true;
                string? literal = null;
                if (arg == "\"\"")
                {
                    int at = position + part.LastIndexOf(arg, StringComparison.Ordinal);
                    literal = RenPySourceReader.PhoneLiteral(line, at);
                    if (literal == null) return true;
                }
                switch (field)
                {
                    case 0 when literal == null && !Sender.IsMatch(arg): return true;
                    case 1: message = literal; break;
                    case 2: channel = literal; break;
                    case 3: kind = arg; break;
                    case 4 when literal == null: return true;
                    case 5 or 6 when !arg.All(char.IsAsciiDigit): return true;
                    case 7 when arg is not ("True" or "False"): return true;
                }
                position += part.Length + 1;
            }
            if ((present & 7) != 7 || channel == null || !Channel.IsMatch(channel)) return true;
            // A photo or a timestamp inside the same thread does not start
            // a new conversation, but neither is a translatable message.
            if (kind is "1" or "2")
            {
                if (channel == previous) lastChannel = channel;
                return true;
            }
            if (kind is not ("0" or "3") || message == null || !message.Any(char.IsLetter) || Asset.IsMatch(message.Trim())
                || !GameTextCatalogScanner.IsPlayerVisibleCandidate(message)
                || RenPyTextProtector.DisplayControlOnly(message)) return true;
            if (channel != previous) chapter = offset + line.Number;
            lastChannel = channel;
            var node = compiled ? $"pickle@0x{offset:X}" : $"line:{offset + line.Number}";
            emit(new("ui", message, "compiled-chat", source, node)
                { StoryChapter = chapter, StorySequence = line.Number });
            return true;
        }
    }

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
