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
    private static readonly Regex DefaultLanguageActions = new(
        @"\A\[[ \t]*Language\([ \t]*None[ \t]*\)[ \t]*,[ \t]*Return\([ \t]*\)[ \t]*\]\z", CodeOptions);
    private static readonly Regex AudioSilence = new(@"\A<silence " + Number + @">\z", CodeOptions);
    private static readonly Regex EmptyColorLayout = new(
        @"\A" + Regex.Escape("{{b}}{{color=#") + @"[0-9a-fA-F]{6}" +
        Regex.Escape("}}{}{{/color}}{{/b}}  {}") + @"\z", CodeOptions);
    private static readonly Regex CommonStrings = new(
        @"(?:\A|[!/])tl/[A-Za-z_][A-Za-z0-9_]*/common\.rpyc?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    internal static bool IsUnboundExpression(string kind, string text) =>
        ResourceKey.IsMatch(text) || DictionaryLookup.IsMatch(text)
        || kind is "ui" or "script" && text.StartsWith('[') && LanguageActions.IsMatch(text)
        || kind == "script" && (ScriptExpression.IsMatch(text) || IsScriptExpression(text));

    // Only the unbound script fallback uses these rules. A marked translation,
    // screen literal or actual button can display the exact same words.
    private const RegexOptions CodeOptions = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private const string Number = @"(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+)";
    private const string Reference = Variable + @"(?:\." + Variable + ")*";
    private const string Key = @"(?:'[^'\r\n{}]*'|""[^""\r\n{}]*"")";
    private static readonly Regex Playback = new(
        @"\A(?:play|queue)[ \t]+" + Variable + @"[ \t]+(?:""[^""\r\n]+""|'[^'\r\n]+')" +
        @"(?:[ \t]+(?:(?:fadein|fadeout|volume)[ \t]+" + Number + @"|loop|noloop|if_changed))*\z", CodeOptions);
    private const string Channel = @"(?:movie|_movie_[0-9]+|asound[0-9]*|ambient|voice_[a-z0-9_]+|(?:sound|music|voice)[0-9]+)";
    private static readonly Regex StopChannel = new(
        @"\Astop[ \t]+" + Channel +
        @"(?:[ \t]+fadeout[ \t]+" + Number + @")?\z", CodeOptions);
    private static readonly Regex StopChannels = new(
        @"\A\[renpy\.music\.stop\(channel=" + Variable + @", *fadeout=" + Number + @"\) for " +
        Variable + @" in list\(renpy\.audio\.audio\." + Variable + @"\)\]\z", CodeOptions);
    // These are Python screen expressions, not literal labels. Require a
    // complete indexed lookup in a phone namespace or an explicit Python test.
    private const string Index = @"\[(?:" + Variable + @"|""[a-z_][a-z0-9_]*""|'[a-z_][a-z0-9_]*')\]";
    private static readonly Regex ScreenLookup = new(
        @"\A(?:phone_[a-z0-9_]+" + Index + "(?:" + Index + ")?|" +
        Variable + Index + @" +is +(?:not +)?None|" +
        Variable + Index + @" +and +renpy\.loadable\(" + Variable + Index + @"\))\z", CodeOptions);
    private static readonly Regex ScreenKey = new(
        @"\A" + Variable + @"(?:\." + Variable + @")?\[""" + Variable + @"""\]\z", CodeOptions);

    internal static bool IsScreenKey(string source, string text) =>
        text.Length is >= 6 and <= 32 && text[^1] == ']' && ScreenKey.IsMatch(text)
        && BaseScriptName(source).Equals("screens.rpyc", StringComparison.OrdinalIgnoreCase);
    private static readonly Regex LookupField = new(
        @"\{" + Reference + @"(?:\((?:" + Key + "|" + Reference + @")\))?\}", CodeOptions);
    private static readonly Regex ListEquality = new(
        @"\A\[[A-Za-z_][A-Za-z_0-9]*\][ \t]*==[ \t]*\[[A-Za-z_][A-Za-z_0-9]*\]\z", CodeOptions);
    private static readonly Regex EventIdFormat = new(
        @"\A" + Variable + @"(?:\." + Variable + @")+(?::\{\}){2,}\z", CodeOptions);
    private static readonly Regex LiteralPosition = new(
        @"\Apickle@0x[0-9a-fA-F]+/literal:[1-9][0-9]*\z", CodeOptions);
    private static readonly Regex RecordIdField = new(
        @"\A(?:[a-z][a-z0-9]*_)*(?:bill|ledger|session|trip|event|query)_id\z", CodeOptions);
    private static readonly Regex RecordId = new(
        @"\A(?:[a-z][a-z0-9]*|\{\})(?:-(?:[a-z][a-z0-9]*|\{\}))+\z", CodeOptions);
    private static readonly Regex QueryId = new(@"\A[A-Z]{2,5}-\{\}-\{:0[1-9]d\}\z", CodeOptions);
    private static readonly Regex KeyField = new(@"\A(?:[a-z][a-z0-9]*_)+key\z", CodeOptions);
    private static readonly Regex KeyFormat = new(
        @"\A[a-z][a-z0-9]*(?:_(?:[a-z][a-z0-9]*|\{\})){2,}\z", CodeOptions);
    private static readonly Regex IndexedField = new(
        @"\A[a-z][a-z0-9]*(?:_[a-z][a-z0-9]*)+_\{\}(?:_[a-z][a-z0-9]*){2,}\z", CodeOptions);
    private static readonly Regex StatField = new(@"\A\{\}_[a-z][a-z0-9]*\z", CodeOptions);

    // A format string alone can be a button, name or page label. Require a
    // binding emitted by the compiled literal reader in this exact file.
    internal static HashSet<CatalogEntry>? FindTemplateIds(IReadOnlyCollection<CatalogEntry> entries)
    {
        HashSet<CatalogEntry>? bound = null;
        List<CatalogEntry>? unbound = null;
        foreach (var row in entries)
        {
            if (row.Kind != "ui" || row.StoryChapter != 0 || row.StorySequence != 0
                || row.ChoiceMenu != 0 || row.ChoiceFlow != 0 || row.Text.Length > 128
                || !row.Text.Contains("{}", StringComparison.Ordinal)
                || !row.Context.StartsWith("compiled-literal:", StringComparison.Ordinal)
                || !LiteralPosition.IsMatch(row.Node) || BaseScriptName(row.Source).IsEmpty
                || !(row.Source.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase)
                    || row.Source.EndsWith(".rpymc", StringComparison.OrdinalIgnoreCase))) continue;
            var field = row.Context[(row.Context.LastIndexOf(':') + 1)..];
            if (row.Context != $"compiled-literal:{Path.GetFileName(row.Source)}:{field}") continue;
            if (field.Length == 0)
            {
                (unbound ??= []).Add(row);
                continue;
            }
            if (RecordIdField.IsMatch(field) && (RecordId.IsMatch(row.Text)
                    || field.EndsWith("query_id", StringComparison.Ordinal) && QueryId.IsMatch(row.Text))
                || KeyField.IsMatch(field) && KeyFormat.IsMatch(row.Text)
                || field == "field" && IndexedField.IsMatch(row.Text)
                || field == "stat_name" && StatField.IsMatch(row.Text))
                (bound ??= []).Add(row);
        }
        // A lookup can precede the assignment. Never propagate evidence to a
        // different archive, a named display field or a runtime observation.
        if (bound != null && unbound != null)
        {
            var keys = bound.Select(row => (row.Source, row.Text)).ToHashSet();
            foreach (var row in unbound)
                if (keys.Contains((row.Source, row.Text))) bound.Add(row);
        }
        return bound;
    }

    // These short actions can also appear as literal button text. Only
    // accept a single label, a static web address, a numbered channel or a full fade command.
    private static readonly Regex JumpToLabel = new(
        @"\AJump[ \t]*\([ \t]*(?:""[A-Za-z_][A-Za-z_0-9]*""|'[A-Za-z_][A-Za-z_0-9]*')[ \t]*\)\z", CodeOptions);
    private static readonly Regex AmbientAction = new(
        @"\A(?:stop[ \t]+ambient[0-9]+(?:[ \t]+fadeout[ \t]+" + Number + @")?" +
        @"|stop[ \t]+ambience[ \t]+fadeout[ \t]+" + Number +
        @"|play[ \t]+ambience[ \t]+" + Variable + @"[ \t]+fadein[ \t]+" + Number +
        @"|play[ \t]+ambient[0-9]+[ \t]*(?:""[^""\r\n]+\.mp3""|'[^'\r\n]+\.mp3')" +
        @"(?:[ \t]+volume[ \t]+(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+))?)\z", CodeOptions);

    private static bool OpensStaticUrl(string text)
    {
        const string name = "OpenURL";
        if (!text.StartsWith(name, StringComparison.Ordinal) || text[^1] != ')') return false;
        var call = text.AsSpan(name.Length..^1).TrimStart(" \t");
        if (call.IsEmpty || call[0] != '(') return false;
        var quoted = call[1..].Trim(" \t");
        if (quoted.Length < 3 || quoted[0] is not ('"' or '\'') || quoted[^1] != quoted[0]) return false;
        var address = quoted[1..^1];
        return address.IndexOfAny('(',')') < 0 && DisplayWebAddress.Length(address) == address.Length;
    }

    private static bool IsScriptAction(string text, bool allowOpenUrl = true) => text.Length is >= 8 and <= 4096
        && (text[0] == 'J' && JumpToLabel.IsMatch(text)
            || text[0] == 'O' && allowOpenUrl && OpensStaticUrl(text)
            || text[0] is 's' or 'p' && AmbientAction.IsMatch(text));

    internal static bool IsUnboundScriptCode(string text) => IsScriptExpression(text) || IsScriptAction(text);

    private static bool IsScriptExpression(string text)
    {
        var code = text.AsSpan().Trim();
        if (code.Length is < 5 or > 4096) return false;
        if (code is "window auto") return true;
        if (code.StartsWith("stop", StringComparison.Ordinal)) return StopChannel.IsMatch(code);
        if (code.StartsWith("play", StringComparison.Ordinal) || code.StartsWith("queue", StringComparison.Ordinal))
        {
            if (!Playback.IsMatch(code)) return false;
            int quote = code.IndexOfAny('"', '\'');
            int end = code.LastIndexOf(code[quote]);
            var asset = code[(quote + 1)..end];
            return asset.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)
                || asset.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)
                || asset.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
                || asset.EndsWith(".opus", StringComparison.OrdinalIgnoreCase)
                || asset.EndsWith(".flac", StringComparison.OrdinalIgnoreCase)
                || end + 1 < code.Length && asset.IndexOfAny('/', '\\') >= 0;
        }
        if (code[0] == '[') return StopChannels.IsMatch(code);
        if (code.Contains('[') && ScreenLookup.IsMatch(code)) return true;
        if (code[0] == 'f' && code[1] is '"' or '\'' && code[^1] == code[1]
            && code.Contains("{get_local(", StringComparison.Ordinal))
        {
            // Only the lookup fields and separators may be present. Preserve
            // any visible wording outside the interpolations.
            var literal = LookupField.Replace(code[2..^1].ToString(), "");
            return literal.All(c => c is ' ' or '\t' or '(' or ')');
        }
        return (char.IsAsciiDigit(code[0]) || code[0] == '(')
            && (code.IndexOfAny('<', '>', '=') >= 0 || code.Contains(" in ", StringComparison.Ordinal))
            && IsCondition(code);
    }

    // Recognize complete comparison chains, including grouped and/or clauses.
    // The operator "in" alone is weak evidence ("3 in stock"). Require a
    // code-shaped operand too. Never evaluate calls or load Python objects.
    private static readonly Regex ConditionToken = new(
        @"not[ \t]+in\b|" + Reference + @"(?:\((?:" + Number + @")?\))?|" + Number + "|" + Key +
        @"|\[ *" + Key + @"(?: *, *" + Key + @")* *\]|<=|>=|==|!=|[<>()]", CodeOptions);

    private static bool IsCondition(ReadOnlySpan<char> code)
    {
        int position = 0, depth = 0;
        bool operand = true, comparison = false, technical = false;
        foreach (var match in ConditionToken.EnumerateMatches(code))
        {
            if (!code[position..match.Index].Trim().IsEmpty) return false;
            var token = code.Slice(match.Index, match.Length);
            position = match.Index + match.Length;
            if (token is "(")
            {
                if (!operand || ++depth > 16) return false;
            }
            else if (token is ")")
            {
                if (operand || --depth < 0) return false;
            }
            else if (token is "not")
            {
                if (!operand) return false;
            }
            else if (token is "and" or "or" or "in" or "<" or ">" or "<=" or ">=" or "==" or "!="
                     || token.StartsWith("not ", StringComparison.Ordinal) || token.StartsWith("not\t", StringComparison.Ordinal))
            {
                if (operand) return false;
                comparison |= token is not ("and" or "or");
                operand = true;
            }
            else
            {
                if (!operand) return false;
                if (char.IsAsciiLetterLower(token[0]) || token[0] == '_')
                    technical |= token is "vars" || token.IndexOfAny('.', '_', '(') >= 0;
                operand = false;
            }
        }
        return comparison && technical && !operand && depth == 0 && position == code.Length;
    }

    // Only unbound pickle strings can be evidence. Numbered art in one
    // archive must not suppress a button, username or lone ID in another.
    private static readonly Regex AssetNumber = new(
        @"\A(?:(?<stem>v[0-9]{2}-a)(?<number>[0-9]{3})" +
        @"|(?<stem>[0-9]{2}[a-z]+_(?:[a-z]+-?)?)(?<number>[0-9]{2,3}(?:-[0-9]{2})?)" +
        @"|(?<stem>ch[0-9]{2,3}_[a-z]+(?:[0-9]{2}_)?)(?<number>[0-9]{2,3}-[0-9]{2}(?:-[0-9]{2})?))\z",
        CodeOptions);

    private static bool KeyConstant(string value) => value is
        "K_PAGEUP" or "K_PAGEDOWN" or "K_ESCAPE" or "K_RETURN" or "K_SPACE"
        or "K_TAB" or "K_BACKSPACE" or "K_DELETE" or "K_INSERT" or "K_HOME" or "K_END"
        or "K_UP" or "K_DOWN" or "K_LEFT" or "K_RIGHT";

    internal static bool IsPotentialAsset(string value) =>
        value.Length is >= 4 and <= 96 && (KeyConstant(value) || AssetNumber.IsMatch(value));

    private sealed class AssetSeries
    {
        private readonly HashSet<int> frames = [];
        private bool adjacent;
        public bool Confirmed => adjacent && frames.Count >= 3;

        public void Add(ReadOnlySpan<char> suffix)
        {
            if (Confirmed) return;
            int frame = 0;
            foreach (char c in suffix)
                if (c != '-') frame = frame * 10 + c - '0';
            if (frames.Add(frame))
                adjacent |= frames.Contains(frame - 1) || frames.Contains(frame + 1);
        }
    }

    private static readonly Regex PngResource = new(
        @"\A(?:maps|images)/(?:[A-Za-z0-9_-][A-Za-z0-9_ -]*/)*[A-Za-z0-9_-][A-Za-z0-9_ -]*\.png\z",
        CodeOptions);

    internal static bool IsBarePngResource(string text) => text.Length is >= 10 and <= 260
        && text[0] is 'm' or 'i' && PngResource.IsMatch(text);

    // A whole quoted pickle literal can also be a label. For UI keys,
    // require a matching map or image variable module as further evidence.
    private static bool IsPngReference(CatalogEntry entry) =>
        IsBarePngResource(entry.Text) && IsUnboundPickle(entry)
        && (entry.Kind == "script"
            || entry.Text.StartsWith("maps/", StringComparison.Ordinal)
                && entry.Context.EndsWith("Map.rpyc", StringComparison.OrdinalIgnoreCase)
            || entry.Text.StartsWith("images/", StringComparison.Ordinal)
                && entry.Context == "compiled:variables.rpyc");

    private static bool UnboundUi(CatalogEntry row) => row.Kind == "ui" && row.Text.Length is >= 4 and <= 96
        && row.Text[0] is 'K' or 'v' or 'c' or >= '0' and <= '9' && IsUnboundPickle(row);

    internal static bool IsBarePicklePosition(CatalogEntry row)
    {
        if (row.StoryChapter != 0 || row.StorySequence != 0
            || !row.Node.StartsWith("pickle@0x", StringComparison.Ordinal)
            || row.Node.Length <= 9) return false;
        foreach (var ch in row.Node.AsSpan(9))
            if (!char.IsAsciiHexDigit(ch)) return false;
        return true;
    }

    internal static bool IsUnboundPickle(CatalogEntry row, bool allowArchiveRoot = false)
    {
        if (!row.Context.StartsWith("compiled:", StringComparison.Ordinal) || !IsBarePicklePosition(row)) return false;
        var leaf = BaseScriptName(row.Source);
        if (!leaf.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase)
            && !leaf.EndsWith(".rpymc", StringComparison.OrdinalIgnoreCase)) return false;
        var file = row.Context.AsSpan("compiled:".Length);
        // For a script at the root of an archive, Path.GetFileName keeps
        // the archive prefix. Verify it against the exact source path.
        return leaf.SequenceEqual(file) || allowArchiveRoot
            && file.Contains(".rpa!", StringComparison.OrdinalIgnoreCase)
            && file.SequenceEqual(Path.GetFileName(row.Source.AsSpan()));
    }

    internal static ReadOnlySpan<char> BaseScriptName(string source)
    {
        var path = source.AsSpan();
        while (path.IndexOfAny('/', '\\', '!') is >= 0 and var split)
        {
            if (path[..split].Equals("tl", StringComparison.OrdinalIgnoreCase)) return default;
            path = path[(split + 1)..];
        }
        return path;
    }

    // Some pickles repeat the channel and the clip in separate string nodes
    // after the playback statement. A channel by itself can also be a label.
    // Match the entire group in this exact file, including both RPC2 slots.
    internal sealed class PlaybackBindings
    {
        private static readonly Regex ChannelName = new(@"\A" + Channel + @"\z", CodeOptions);
        private static readonly Regex MusicFile = new(@"\Amusic/(?:[a-zA-Z0-9_-]+/)*[a-zA-Z0-9_ -]+\.ogg\z", CodeOptions);
        private sealed class Positions
        {
            internal readonly List<int> Commands = [];
            internal readonly List<int> Arguments = [];

            internal bool Paired()
            {
                if (Commands.Count != Arguments.Count) return false;
                Commands.Sort();
                Arguments.Sort();
                for (var i = 0; i < Commands.Count; i++)
                {
                    // A distant occurrence or an overlapping payload with
                    // duplicate offsets cannot establish a one-to-one match.
                    if (Arguments[i] - Commands[i] is <= 0 or > 256
                        || i > 0 && (Commands[i] == Commands[i - 1] || Arguments[i] == Arguments[i - 1]))
                        return false;
                }
                return true;
            }
        }

        private readonly Dictionary<(string Source, string Text), Positions> _groups = [];

        internal void RecordCommand(string source, int offset, string text)
        {
            if (text.Length is < 6 or > 4096 || text[0] is not ('s' or 'p' or 'q')
                || !IsScriptExpression(text)) return;
            var command = text.AsSpan().Trim();
            var separator = command.IndexOfAny(' ', '\t');
            if (separator < 0 || command[..separator] is not ("stop" or "play" or "queue")) return;
            var rest = command[separator..].TrimStart();
            var end = rest.IndexOfAny(' ', '\t');
            var channel = end < 0 ? rest : rest[..end];
            if (ChannelName.IsMatch(channel)) Add(channel);
            var quote = rest.IndexOfAny('"', '\'');
            if (quote >= 0)
            {
                var asset = rest[(quote + 1)..rest.LastIndexOf(rest[quote])];
                if (MusicFile.IsMatch(asset)) Add(asset);
            }

            void Add(ReadOnlySpan<char> value)
            {
                var key = (source, value.ToString());
                if (!_groups.TryGetValue(key, out var positions)) _groups.Add(key, positions = new());
                positions.Commands.Add(offset);
            }
        }

        private static bool TryPosition(CatalogEntry row, out int offset)
        {
            offset = 0;
            return row.ChoiceMenu == 0 && row.ChoiceFlow == 0
                && !string.IsNullOrEmpty(row.Source) && row.Context != null && row.Node != null
                && IsUnboundPickle(row, allowArchiveRoot: true)
                && int.TryParse(row.Node.AsSpan(9), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out offset) && offset >= 0;
        }

        internal static void RemoveFromLegacyCatalog(List<CatalogEntry> rows)
        {
            var bindings = new PlaybackBindings();
            foreach (var row in rows)
                if (row is { Kind: "script", Text: not null } && TryPosition(row, out var offset))
                    bindings.RecordCommand(row.Source, offset, row.Text);
            bindings.RemoveMatches(rows);
        }

        internal void RemoveMatches(List<CatalogEntry> rows)
        {
            if (_groups.Count == 0) return;
            foreach (var row in rows)
                if (row?.Kind == "ui" && _groups.TryGetValue((row.Source, row.Text), out var group)
                    && TryPosition(row, out var offset)) group.Arguments.Add(offset);
            var matched = _groups.Where(pair => pair.Value.Paired()).Select(pair => pair.Key).ToHashSet();
            if (matched.Count > 0)
                rows.RemoveAll(row => row?.Kind == "ui" && matched.Contains((row.Source, row.Text))
                    && TryPosition(row, out _));
        }
    }

    // The scanner passes its existing dictionary's values. Keep only a small
    // set of distinct frame numbers per file and stem, never a second catalog.
    internal static IEnumerable<CatalogEntry> WithoutAssetSeries(IReadOnlyCollection<CatalogEntry> entries)
    {
        var groups = new Dictionary<(string Source, string Stem), AssetSeries>();
        foreach (var row in entries)
        {
            if (!UnboundUi(row) || row.Text[0] == 'K') continue;
            var match = AssetNumber.Match(row.Text);
            if (!match.Success) continue;
            var stem = match.Groups["stem"].Value;
            var file = Path.GetFileNameWithoutExtension(row.Context["compiled:".Length..]);
            if (stem[0] == 'v' && file != stem[..3]) continue;
            if (char.IsAsciiDigit(stem[0]) && file != "chapter" + stem[..2] && file != "ch" + stem[..2]) continue;
            if (stem.Contains("user") || stem.Contains("account") || stem.Contains("login")
                || stem.Contains("profile") || stem.Contains("player") || stem.Contains("contact")) continue;
            if (!groups.TryGetValue((row.Source, stem), out var series))
                groups.Add((row.Source, stem), series = new());
            series.Add(match.Groups["number"].ValueSpan);
        }
        foreach (var row in entries)
        {
            if (UnboundUi(row))
            {
                if (KeyConstant(row.Text)) continue;
                if (groups.Count != 0 && AssetNumber.Match(row.Text) is { Success: true } match
                    && groups.TryGetValue((row.Source, match.Groups["stem"].Value), out var series)
                    && series.Confirmed) continue;
            }
            yield return row;
        }
    }

    internal static bool IsControl(CatalogEntry entry)
    {
        // These exact engine diagnostics also occur as old/new pairs in
        // common.rpy. Keep actual game text and all other strings in that file.
        if (entry.Kind == "ui" && entry.StoryChapter == 0 && entry.Context == "translate:strings"
            && entry.Text is "While unpacking {}, unknown type {}." or "<repr() failed>"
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
        if (entry.Kind == "script" && entry.ChoiceMenu == 0 && entry.ChoiceFlow == 0
            && text.StartsWith('[') && DefaultLanguageActions.IsMatch(text)
            && IsUnboundPickle(entry, allowArchiveRoot: true)) return true;
        // A quoted UI literal can display the same comparison. Require a
        // bare script position, including for legacy rows missing context.
        if (entry.Kind == "script" && text.StartsWith('[') && ListEquality.IsMatch(text))
            return context.Length == 0
                ? IsBarePicklePosition(entry) && !BaseScriptName(entry.Source).IsEmpty
                : IsUnboundPickle(entry, allowArchiveRoot: true);
        if (context.StartsWith("compiled-literal:", StringComparison.Ordinal))
        {
            var field = context[(context.LastIndexOf(':') + 1)..];
            // Only anonymous arguments of a compiled expression. A caption or
            // marked line can deliberately show the same notation to the player.
            if (field.Length == 0 && entry.Kind == "ui" && entry.StorySequence == 0
                && entry.ChoiceMenu == 0 && entry.ChoiceFlow == 0
                && (text.StartsWith('<') && AudioSilence.IsMatch(text)
                    || text.StartsWith('{') && EmptyColorLayout.IsMatch(text))
                && LiteralPosition.IsMatch(entry.Node) && !BaseScriptName(entry.Source).IsEmpty
                && context == $"compiled-literal:{Path.GetFileName(entry.Source)}:") return true;
            // Only the event_id argument is an internal routing key. Other
            // arguments of the same call can be visible format strings.
            if (field == "event_id" && entry.Kind == "ui" && entry.StorySequence == 0
                && EventIdFormat.IsMatch(text) && LiteralPosition.IsMatch(entry.Node)
                && !BaseScriptName(entry.Source).IsEmpty
                && context == $"compiled-literal:{Path.GetFileName(entry.Source)}:event_id") return true;
            if (IsColorLiteral(entry.Kind, text) && !GameTextCatalogScanner.IsRenPyVisibleField(field)) return true;
            if (field is "img" or "image" or "slot" or "_save_name")
                return text.Contains("{}",StringComparison.Ordinal) && ResourceFormat.IsMatch(text);
            if (field.Length != 0) return false;
        }
        else if (!context.StartsWith("compiled:", StringComparison.Ordinal)) return false;
        else if (IsUnboundExpression(entry.Kind, text) || IsPngReference(entry)
            || entry.Kind == "ui" && entry.ChoiceMenu == 0 && entry.ChoiceFlow == 0
                && IsScreenKey(entry.Source, text) && IsUnboundPickle(entry, allowArchiveRoot: true)) return true;
        if (IsColorLiteral(entry.Kind, text)) return true;
        if (entry.Kind == "script") return LoopBinding.IsMatch(text)
            || IsScriptAction(text, allowOpenUrl: entry.ChoiceFlow == 0 && entry.ChoiceMenu == 0)
                && IsUnboundPickle(entry, allowArchiveRoot: true);
        return text is "[Skip()]" or "[Rollback()]" or "[QuickSave()]" or "[QuickLoad()]"
                or "{u}" or "{/u}" or "{i}" or "{/i}" or "{b}" or "{/b}"
            || Identifier.IsMatch(text)
            || (text.StartsWith("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ", StringComparison.Ordinal)
                && text.All(char.IsLetter));
    }
}
