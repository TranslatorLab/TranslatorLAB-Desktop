using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    // A quoted speaker in a Say statement is a display label, not a Python
    // variable or an authority for replacing words in unrelated dialogue.
    private static readonly Regex SpeakerStyle = new(
        @"\A\{(?<tag>b|i|u|s|color|font|size|outlinecolor)(?:=[^{}\r\n]+)?\}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.IgnoreCase);
    private static readonly Regex SpeakerColor = new(
        @"\A\{color=#?(?:[a-fA-F0-9]{3,4}|[a-fA-F0-9]{6}|[a-fA-F0-9]{8})\}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.IgnoreCase);
    private static readonly Regex SpeakerPair = new(
        @"\A\[(\w+)\]( and | & | \+ )\[(\w+)\]\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex SpeakerLiteral = new(
        @"\A[uU]?(?<quoted>" + StringToken + @")\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string? CompiledSpeaker(string expression, int line, CharacterDefinitions? scope=null, string source="")
    {
        var match = SpeakerLiteral.Match(expression.Trim());
        return !match.Success ? null :
            DisplaySpeaker(DecodeMarked(match.Groups["quoted"].Value[1..^1]), scope, source, line);
    }

    internal static string? DisplaySpeaker(string? value, CharacterDefinitions? scope, string source, int line)
    {
        if (value is not { Length: > 0 and <= 512 }) return null;
        while (SpeakerStyle.Match(value) is { Success:true } tag)
        {
            var close = "{/" + tag.Groups["tag"].Value + "}";
            value = value[tag.Length..];
            if (value.EndsWith(close,StringComparison.OrdinalIgnoreCase))
                value = value[..^close.Length];
            else if (!SpeakerColor.IsMatch(tag.Value)) return null;
        }
        value = value.Trim();
        // Some scripts put two complete narration sentences in the who and
        // what slots. Keep a full paragraph out of the speaker glossary.
        if (value.Length > 96 || !value.Any(char.IsLetter) ||
            value.Length > 40 && value.Count(c => c == ' ') > 6 ||
            value.Length > 24 && value.EndsWith('.') && value.Contains(". ",StringComparison.Ordinal)) return null;
        if (scope != null && value.Contains('['))
            scope.UseTemplate(value,source,$"line:{line}");
        if (scope != null && SpeakerPair.Match(value) is { Success:true } pair)
            scope.QuotedPair(pair.Groups[1].Value,pair.Groups[2].Value,pair.Groups[3].Value,source,$"line:{line}");
        return value.AsSpan().IndexOfAny("[]{}%\\\r\n\t") < 0 ? value : null;
    }
}
