using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static class RpgMakerPausedVoice
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Shape = new(
        @"\A\\\.([A-Za-z]{1,16})(\.{3,4})(?:([A-Za-z]{1,16})(\.{3,4}))?\z", Options);
    // Visible words in bracketed prose are evidence. A variable, control code
    // or identifier must not turn the first word of a line into a later word.
    private static readonly Regex Words = new(
        @"\\[A-Za-z]+(?:\[[^\r\n\]]*\])?|\[[A-Za-z_][A-Za-z0-9_]*\]|[\p{L}\p{N}_-]+(?:['’][\p{L}\p{N}_-]+)*", Options);

    internal static bool TryRender(string source, IReadOnlyList<string> context, out string value, bool traditional = false)
    {
        value = source;
        if (source is not { Length: >= 6 and <= 42 } || !source.StartsWith(@"\.",StringComparison.Ordinal)) return false;
        var match = Shape.Match(source);
        if (!match.Success) return false;
        string first = match.Groups[1].Value, second = match.Groups[3].Value;
        static string Lower(string word) => word == "OK" || !word.AsSpan(1).ContainsAnyInRange('A','Z')
            ? word.ToLowerInvariant() : "";
        string a = Lower(first), b = second.Length == 0 ? "" : Lower(second);
        if (a.Length == 0 || second.Length != 0 && b.Length == 0) return false;

        string? left = Voice(a), right = null;
        if (b.Length > 0)
        {
            // Require both halves to be accounted for. Never render a
            // recognizable sound and silently swallow an unknown word.
            if (left != null)
                right = Voice(b) ?? (b switch
                {
                    "guys" => traditional ? "你們" : "你们", "ok" => "好吧",
                    _ => IsAddress(second,context) ? second : null
                });
            else if (b == "but" && IsAddress(first,context))
                (left,right) = (first,"可是");
            else
            {
                left = a switch
                {
                    "jeez" or "gosh" => "天哪", "oh" => "哦", "hey" => "嘿", "shit" => "糟了",
                    _ => null
                };
                if (left != null)
                    right = b == "ok" ? "好吧" : IsAddress(second,context) ? second : null;
            }
            if (right == null) return false;
        }
        if (left == null) return false;
        value = @"\." + left + match.Groups[2].Value + right + match.Groups[4].Value;
        return true;
    }

    private static string? Voice(string word)
    {
        // Require an actual sustained sound, not an arbitrary vowel-heavy
        // word, an abbreviation, or a personal name with doubled letters.
        if (word.Length is < 3 or > 12) return null;
        if (word.EndsWith("hhh",StringComparison.Ordinal))
            return word.TrimEnd('h') switch
            {
                "a" or "aa" or "aaa" or "aaaa" or "aaaaa" => "啊",
                "o" => "哦", "u" => "呃", "m" or "mm" or "mmm" or "mmmm" or "mmmmm" => "唔",
                _ => null
            };
        if (word.EndsWith("mmm",StringComparison.Ordinal))
            return word.TrimEnd('m') switch
            {
                "" or "u" or "uh" or "uhh" or "mh" or "mhh" => "嗯",
                "ah" or "ahh" => "唔",
                _ => null
            };
        if (word.EndsWith("fff",StringComparison.Ordinal))
            return word.TrimEnd('f') switch
            {
                "uhmp" or "ump" => "唔", "hump" or "hmp" => "哼",
                _ => null
            };
        return null;
    }

    internal static bool IsAddress(string word, IReadOnlyList<string> context)
    {
        if (word.Length < 3 || !char.IsAsciiLetterUpper(word[0]) || context == null || context.Count < 5) return false;
        bool possessive = false;
        var evidence = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in context)
        {
            // Candidate fragments must not certify themselves or one another.
            if (string.IsNullOrEmpty(line) || line.Length > 4096 || !line.Contains(word,StringComparison.Ordinal)
                || Shape.IsMatch(line)) continue;
            bool priorWord = false;
            foreach (var hit in Words.EnumerateMatches(line))
            {
                var token = line.AsSpan(hit.Index,hit.Length);
                if (!char.IsLetter(token[0])) continue;
                if (priorWord && token.SequenceEqual(word)) evidence.Add(line);
                if (token.Length == word.Length + 2 && token.StartsWith(word,StringComparison.Ordinal)
                    && token[^2] is '\'' or '’' && token[^1] == 's') possessive = true;
                if (possessive && evidence.Count >= 5) return true;
                priorWord = true;
            }
        }
        return false;
    }
}
