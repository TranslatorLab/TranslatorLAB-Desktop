using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    // ReadStatements has already isolated the literal bodies and discarded
    // comments. Match the complete projected call, never Python source text.
    private static readonly Regex CharacterHead = new(
        @"\A(?<definition>define +" + CreatorRenPy.Id + @" *= *)?Character *\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex PlainInitPython = CreatorRenPy.Pattern(@"init(?: +-?[0-9]+)? +python *:");
    private static readonly Regex InitActor = new(@"\A(?<symbol>[A-Z][a-zA-Z]*) *= *Character *\(",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static void ReadInitCharacter(LogicalLine statement,Action<string,string,string,int> emit)
    {
        // Only recognize a literal explicitly confirming its own display
        // label. This is never a variable binding or a trusted speaker.
        if (statement.Code.Length > 4096 || !statement.Code.Contains("Character",StringComparison.Ordinal)) return;
        var head = InitActor.Match(statement.Code);
        if (head.Success && TryCharacterName(statement,head.Length,out var name) &&
            head.Groups["symbol"].Value == name)
            emit(name,"name","character-display",statement.Strings[0].Number);
    }
    // The finite argument list includes several display-style grammars. It
    // exceeds the symbolic engine's 1000-node limit on .NET 8. Consume each
    // option atomically on bounded, already projected input.
    private static readonly Regex StaticCharacterArguments = CharacterArguments(false);
    private static readonly Regex DisplayCharacterArguments = CharacterArguments(true);
    private static Regex CharacterArguments(bool displayOnly) => new(
        @"\A *(?:""""|_{1,2} *\( *"""" *\))" +
        @"(?> *, *(?:(?:color|who_color|what_color) *= *(?:""""|\( *"""" *\)|" + CreatorRenPy.Id + @")|" +
        @"(?:image|voice_tag|who_style|what_style|window_style|who_font|what_font|what_prefix|what_suffix|gender) *= *""""|" +
        @"(?:who_kerning|what_kerning|who_xpos|who_ypos|window_top_padding) *= *-?[0-9]+(?:\.[0-9]+)?|" +
        @"(?:who_drop_shadow|what_drop_shadow) *= *\[ *\( *-?(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+) *, *-?(?:[0-9]+(?:\.[0-9]+)?|\.[0-9]+) *\) *\]|" +
        @"(?:(?:who_|what_)?outlines) *= *\[ *(?>\( *[0-9]+ *, *"""" *(?:, *-?[0-9]+ *, *-?[0-9]+ *)?\) *,? *)+\]|" +
        @"(?:who_size|what_size) *= *[0-9]+|(?:who_bold|what_bold|who_italic|what_italic|italics) *= *(?:True|False)|" +
        (displayOnly ? @"(?:callback|what_transition) *= *" + CreatorRenPy.Id +
            @"|(?:show_" + CreatorRenPy.Id + @"|phone_avatar|ctc|ctc_position|who_suffix) *= *""""|" : "") +
        @"kind *= *(?:adv|nvl)|dynamic *= *False))* *,? *\)\z",
        RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1));

    private static bool ReadCharacterDefinition(LogicalLine statement, Action<string,string,string,int> emit,
        bool displayOnly = false)
    {
        var head = CharacterHead.Match(statement.Code);
        if (!head.Success || !head.Groups["definition"].Success) return false;

        // Even an unsupported Character expression is not a say statement.
        // Do not collect nested calls, input prompts or keyword values as names.
        if (statement.Indent == 0 && !displayOnly && TryCharacterName(statement, head.Length, out var name))
            emit(name, "name", "character", statement.Strings[0].Number);
        else if (statement.Indent == 0 && TryCharacterName(statement, head.Length, out var shown, true))
            emit(shown, "name", "character-display", statement.Strings[0].Number);
        return true;
    }

    // The caller must establish the Define assignment before passing its RHS.
    internal static bool TryReadCharacterExpression(string expression, CancellationToken token, out string name,
        bool displayOnly = false)
    {
        token.ThrowIfCancellationRequested();
        name = string.Empty;
        if (expression.Length is 0 or > 16384 ||
            !expression.AsSpan().TrimStart().StartsWith("Character", StringComparison.Ordinal)) return false;
        using var input = new StringReader(expression);
        using var lines = ReadStatements(input.ReadLine, token).GetEnumerator();
        if (!lines.MoveNext()) return false;
        var statement = lines.Current;
        if (lines.MoveNext()) return false;
        var head = CharacterHead.Match(statement.Code);
        return head.Success && !head.Groups["definition"].Success && TryCharacterName(statement, head.Length, out name,displayOnly);
    }

    private static bool TryCharacterName(LogicalLine statement, int start, out string name,bool displayOnly = false)
    {
        name = string.Empty;
        if (statement.Code.Length > 4096 || statement.Strings.Count is 0 or > 24 ||
            !(displayOnly ? DisplayCharacterArguments : StaticCharacterArguments).IsMatch(statement.Code.AsSpan(start)) ||
            statement.Strings.Any(s => s.Raw || s.Triple || s.Quote is not ('\'' or '"') ||
                s.Body.AsSpan().IndexOfAny(displayOnly ? "[]%\r\n" : "[]{}%\r\n") >= 0)) return false;

        var literal = statement.Strings[0];
        if (literal.Body.Length > 128 || DecodeMarked(literal.Body) is not { } value) return false;
        if (displayOnly) value = value.Trim();
        if (!IsCharacterLabel(value) && !(displayOnly && IsSupplementalLabel(value))) return false;
        name = value;
        return true;
    }

    private static readonly Regex DisplaySuffix = CreatorRenPy.Pattern(
        @"(?<base>[^#(){}（）]+?) *(?:(?:#|№|[nN]°)[0-9]{1,3}|\([\p{L} '\-#.0-9]+\)|（[\p{L} ]+）|\{image=" + CreatorRenPy.Id + @"\})");
    private static readonly Regex ColoredLabelRun = new(
        @"\{color=#?(?:[a-fA-F0-9]{3,4}|[a-fA-F0-9]{6}|[a-fA-F0-9]{8})\}(?<body>[\p{L} &+'’.,\-]+)\{/color\}",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    private static readonly Regex SlashLabel = CreatorRenPy.Pattern(
        @"\p{Lu}[\p{L}'’\-]+/\p{Lu}[\p{L}'’\-]+");
    private static readonly Regex TitledLabel = CreatorRenPy.Pattern(
        @"(?:Mr|Ms|Mrs|Dr|Prof|Rev|Mx|St|Capt|Sgt|Lt|Col)\.\p{Lu}[\p{L}'’\-]+");
    private static readonly Regex HandleLabel = CreatorRenPy.Pattern(
        @"\p{Lu}[\p{L}0-9]+(?:_[\p{L}0-9]+)+");
    private static readonly Regex UnnamedLabel = CreatorRenPy.Pattern(
        @"\?{2,4} *\([\p{L} '\-]+\)");
    private static readonly Regex UncertainLabel = CreatorRenPy.Pattern(
        @"\p{Lu}[\p{L}]+\? +[\p{L}]+");

    // Generic UI filtering rejects paths and qualified symbols. Only a name
    // projected from a real Ren'Py declaration / quoted Say can opt in here.
    internal static bool IsDisplayNameException(string value) =>
        value.Length is > 0 and <= 96 && (TitledLabel.IsMatch(value) ||
            SlashLabel.IsMatch(value) && !value.StartsWith("Assets/",StringComparison.OrdinalIgnoreCase)
                && !value.StartsWith("Resources/",StringComparison.OrdinalIgnoreCase)
                && !value.StartsWith("Packages/",StringComparison.OrdinalIgnoreCase)
                && !value.StartsWith("ProjectSettings/",StringComparison.OrdinalIgnoreCase));

    private static bool IsSupplementalLabel(string value)
    {
        if (value.Length is < 1 or > 96) return false;
        if (value.Length == 1) return char.IsLetter(value[0]);
        if (IsDisplayNameException(value) || UnnamedLabel.IsMatch(value) || UncertainLabel.IsMatch(value))
            return true;
        if (HandleLabel.IsMatch(value) && value.Count(c=>c=='_') <= 3 &&
            value.Count(char.IsLetter)>=3 && !value.EndsWith("_name",StringComparison.OrdinalIgnoreCase))
            return true;
        if (value.Contains("{color=",StringComparison.Ordinal))
        {
            // Validate only the visible parts. Keep the *original* complete
            // marked label as the cache key for lossless marker protection.
            var plain = ColoredLabelRun.Replace(value, match => match.Groups["body"].Value);
            return plain != value && plain.AsSpan().IndexOfAny("{}") < 0 &&
                (IsCharacterLabel(plain) || IsSupplementalLabel(plain));
        }
        if (value.Length > 4 && value.StartsWith("**",StringComparison.Ordinal) &&
            value.EndsWith("**",StringComparison.Ordinal)) return IsCharacterLabel(value[2..^2]);
        if (value[0] is '\'' or '"' && value[^1] == value[0]) return IsCharacterLabel(value[1..^1]);
        var match = DisplaySuffix.Match(value);
        if (match.Success) return IsCharacterLabel(match.Groups["base"].Value);
        if (value[^1] is ':' or '?' or '!') return IsCharacterLabel(value[..^1]);
        if (value.EndsWith('\'') && value.Count(c=>c=='\'')==2 && value.Contains(" '",StringComparison.Ordinal))
            return IsCharacterLabel(value[..^1]);
        if (value.IndexOfAny(['&','+',',']) >= 0)
            return value.Split(new[] {'&','+',','},StringSplitOptions.TrimEntries).All(IsCharacterLabel);
        // Genuine numbered labels and mixed alphanumeric handles. A plain
        // identifier with underscores is never evidence of a display name.
        return value.Any(char.IsAsciiDigit) && value.Count(char.IsLetter)>=2 &&
            value.Count(c => c == ' ') <= 3 && value.All(c => char.IsLetterOrDigit(c) || c == ' ');
    }

    private static bool IsCharacterLabel(string value)
    {
        if (value.Length is < 2 or > 64 || !char.IsLetter(value[0])) return false;
        int end = value.Length;
        while (end > 0 && char.IsAsciiDigit(value[end-1])) end--;
        if (value.Length-end > 3) return false;
        var label = end == value.Length ? value : value[..end].TrimEnd(' ');
        return (char.IsLetter(label[^1]) || label[^1] == '.') &&
            label.Count(char.IsLetter) >= 2 && value.Count(c => c == ' ') <= 4 &&
            !label.Any(c => !char.IsLetter(c) && c is not (' ' or '-' or '\'' or '’' or '.' or '·' or '・')) &&
            GameTextCatalogScanner.IsPlayerVisibleCandidate(value);
    }
}
