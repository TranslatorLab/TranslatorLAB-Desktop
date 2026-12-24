using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    // ReadStatements has already isolated the literal bodies and discarded
    // comments. Match the complete projected call, never Python source text.
    private static readonly Regex CharacterHead = new(
        @"\A(?<definition>define +" + CreatorRenPy.Id + @" *= *)?Character *\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex StaticCharacterArguments = CreatorRenPy.Pattern(
        @" *(?:""""|_ *\( *"""" *\))" +
        @"(?: *, *(?:(?:color|who_color|what_color|image|voice_tag|who_style|what_style|window_style|who_font|what_font) *= *""""|" +
        @"(?:who_size|what_size) *= *[0-9]+|(?:who_bold|what_bold|who_italic|what_italic) *= *(?:True|False)|" +
        @"kind *= *(?:adv|nvl)|dynamic *= *False))* *,? *\)");

    private static bool ReadCharacterDefinition(LogicalLine statement, Action<string,string,string,int> emit)
    {
        var head = CharacterHead.Match(statement.Code);
        if (!head.Success || !head.Groups["definition"].Success) return false;

        // Even an unsupported Character expression is not a say statement.
        // Do not collect nested calls, input prompts or keyword values as names.
        if (statement.Indent == 0 && TryCharacterName(statement, head.Length, out var name))
            emit(name, "name", "character", statement.Strings[0].Number);
        return true;
    }

    // The caller must establish the Define assignment before passing its RHS.
    internal static bool TryReadCharacterExpression(string expression, CancellationToken token, out string name)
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
        return head.Success && !head.Groups["definition"].Success && TryCharacterName(statement, head.Length, out name);
    }

    private static bool TryCharacterName(LogicalLine statement, int start, out string name)
    {
        name = string.Empty;
        if (statement.Code.Length > 4096 || statement.Strings.Count is 0 or > 24 ||
            !StaticCharacterArguments.IsMatch(statement.Code.AsSpan(start)) ||
            statement.Strings.Any(s => s.Raw || s.Triple || s.Quote is not ('\'' or '"') ||
                s.Body.AsSpan().IndexOfAny("[]{}%\r\n") >= 0)) return false;

        var literal = statement.Strings[0];
        if (literal.Body.Length > 128 || DecodeMarked(literal.Body) is not { Length: >= 2 and <= 64 } value ||
            !char.IsLetter(value[0]) || (!char.IsLetter(value[^1]) && value[^1] != '.') ||
            value.Count(char.IsLetter) < 2 || value.Count(c => c == ' ') > 4 ||
            value.Any(c => !char.IsLetter(c) && c is not (' ' or '-' or '\'' or '’' or '.' or '·' or '・')) ||
            !GameTextCatalogScanner.IsPlayerVisibleCandidate(value)) return false;
        name = value;
        return true;
    }
}
