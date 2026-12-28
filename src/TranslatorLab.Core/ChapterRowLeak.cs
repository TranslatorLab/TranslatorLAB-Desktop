using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// HY's two compact chapter passes permute their row identifiers. A decimal
// in ordinary prose is not enough to assume the model copied another row.
internal static class ChapterRowLeak
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex NumberWords = new(
        @"\b(?:hundreds?|thousands?|millions?|billions?|trillions?|percent|postcode|passcode|pin|serial)\b",
        Options | RegexOptions.IgnoreCase);
    private static readonly Regex OnlyId = new(
        @"\A\s*[0-9０-９]{3}[\s.?!。？！—－〇-]*\z",Options);
    private static readonly Regex NumberLabel = new(
        @"\b(?:zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|[a-z]+teen|twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety|code|phone|date|year|room|number|id|level|score)\b",
        Options | RegexOptions.IgnoreCase);
    private static readonly Regex Word = new("[a-zA-Z]+",Options);
    private static readonly Regex ThreeDigits = new(@"[0-9０-９]{3}",Options);
    private static readonly Regex Markup = new(@"\{[^{}\r\n]*\}|\[[^\[\]\r\n]*\]",Options);
    private static readonly string[] DigitNames = ["zero","one","two","three","four","five","six","seven","eight","nine"];
    private static readonly string DigitWord = @"\b(?:oh|" + string.Join('|',DigitNames) + @")\b";
    private static readonly Regex SpokenRun = new(DigitWord + @"(?:[ \t]+" + DigitWord + @"){2,}", Options | RegexOptions.IgnoreCase);
    private static readonly Regex DigitRun = new(@"\d+",Options);

    private static int Wire(int ordinal,int step) => ordinal * step % 997 + 1;

    private static string Visible(string text) =>
        text.AsSpan().IndexOfAny('[','{') < 0 ? text : Markup.Replace(text," ");

    internal readonly record struct Ids(int First,int Last,bool Prefix);

    // A continuation can start in the next response row. Require the
    // matching permutation AND positions close to these exact two rows.
    internal static bool Continues(int previous,int current,int ordinal,int count)
    {
        if (previous == 0 || current == 0) return false;
        var step = (current - previous + 997) % 997;
        if (step is not (619 or 379)) return false;
        for (int i = Math.Max(1,ordinal-10); i <= Math.Min(997,Math.Min(count,ordinal+10)); i++)
            if (Wire(i,step) == current && i > 1) return true;
        return false;
    }

    internal static bool IsLeak(string original,string translation,int nextOrdinal = 0) =>
        Inspect(original,translation,nextOrdinal,out _);

    // "Two oh one and eight two zero" legitimately produces a pair of wire
    // numbers. Exempt only a complete, ordered match. Skipping just the first
    // number could conceal an extra generated ID or a cross-row continuation.
    private static bool ExactSpokenTriples(string original, string value)
    {
        // A marker separates words even when Visible would leave only spaces.
        if (original.AsSpan().IndexOfAny('[','{') >= 0) original = Markup.Replace(original, "#");
        var numbers = DigitRun.EnumerateMatches(value);
        bool matched = false;
        foreach (Match run in SpokenRun.Matches(original))
        {
            var words = run.Value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length != 3 || !numbers.MoveNext() || numbers.Current.Length != 3) return false;
            int start = numbers.Current.Index, end = start + 3;
            if (start > 0 && char.IsAsciiLetter(value[start - 1])
                || end < value.Length && char.IsAsciiLetter(value[end])) return false;
            var suffix = value.AsSpan(end).TrimStart();
            if (!suffix.IsEmpty && suffix[0] is '│' or '┃' or '｜' or '|') return false;
            for (int i = 0; i < 3; i++)
            {
                char c = value[start + i];
                if (c is not (>= '0' and <= '9' or >= '０' and <= '９')) return false;
                int digit = c - (c >= '０' ? '０' : '0');
                if (!words[i].Equals(DigitNames[digit], StringComparison.OrdinalIgnoreCase)
                    && !(digit == 0 && words[i].Equals("oh", StringComparison.OrdinalIgnoreCase))) return false;
            }
            matched = true;
        }
        return matched && !numbers.MoveNext();
    }

    internal static bool Inspect(string original,string translation,int nextOrdinal,out Ids ids)
    {
        ids = default;
        // Only consider the exact three-digit IDs used in the first 997
        // rows. Do not infer an ID from a date, amount or variable index.
        if (original.Length > 4096 || translation.Length is < 3 or > 8192
            || !ThreeDigits.IsMatch(translation)) return false;
        string source = Visible(original), value = Visible(translation);
        if (source.Any(char.IsDigit) || !source.Any(char.IsAsciiLetter) || NumberWords.IsMatch(source)) return false;
        if (ExactSpokenTriples(original,value)) return false;
        // Some generated rows consist solely of the three-digit wire key.
        // Never discard a spelled-out number, a date or a short label.
        if (OnlyId.IsMatch(value) && source.Length >= 15 && source.Count(char.IsAsciiLetter) >= 12
            && !NumberLabel.IsMatch(source) && Word.Matches(source).Count >= 3
            && Word.Matches(source).Select(m=>m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).Count() == 2)
            return true;
        if (!value.AsSpan().ContainsAnyInRange('\u3400','\u9fff')) return false;
        int prior = 0, consecutive = 0;
        bool leaked = false;
        foreach (var hit in ThreeDigits.EnumerateMatches(value))
        {
            int start = hit.Index, end = start + 3;
            if (start > 0 && char.IsAsciiLetter(value[start - 1])
                || end < value.Length && (char.IsAsciiLetter(value[end]) || char.IsDigit(value[end]))
                || start > 0 && char.IsDigit(value[start - 1])) continue;
            var number = 0;
            for (int k = start; k < end; k++)
                number = number * 10 + value[k] - (value[k] >= '０' ? '０' : '0');
            if (number is < 1 or > 997) continue;
            var suffix = value.AsSpan(end).TrimStart();
            if (suffix.Length != 0 && suffix[0] is '│' or '┃' or '｜' or '|'
                && !source.Contains(suffix[0])) leaked = true;
            if (prior != 0 && (number - prior + 997) % 997 is 619 or 379) leaked = true;
            consecutive = number == prior + 1 && prior != 0 ? consecutive + 1 : 1;
            if (consecutive >= 4) leaked = true;
            if (!LooksLikeQuantity(value,start,end))
            {
                if (nextOrdinal is >= 2 and <= 997
                    && (number == Wire(nextOrdinal,619) || number == Wire(nextOrdinal,379))) leaked = true;
                bool prefix = start == 0 && number < 100;
                if (prefix && nextOrdinal == number && suffix.Length > 0 && suffix[0] is '/' or '／' or '?' or '？')
                    leaked = true;
                ids = new(ids.First == 0 ? number : ids.First,number,prefix);
            }
            prior = number;
        }
        return leaked;
    }

    // A number on its own is not evidence. Require a Chinese sentence
    // ending, one unmatched closing parenthesis and an isolated wire-size
    // suffix. The caller also requires two confirmed neighboring wire IDs.
    internal static bool BrokenNumberTail(string original, string translation) =>
        TryNumberTail(original, translation, out _);

    private static bool TryNumberTail(string original, string translation, out int n)
    {
        n = 0;
        if (translation.Length is < 8 or > 8192 || original.Length is < 16 or > 4096
            || translation[^4] != ')' || translation[^5] != '。'
            || translation.AsSpan(^3).ContainsAnyExceptInRange('0','9')
            || !int.TryParse(translation.AsSpan(^3),out n) || n is < 1 or > 997) return false;
        string value = Visible(translation);
        if (value.Length < 8 || !value.AsSpan().ContainsAnyInRange('\u3400','\u9fff')
            || value.AsSpan(..^4).IndexOfAny("()（）0123456789") >= 0) return false;
        string source = Visible(original);
        return source.Count(char.IsAsciiLetter) >= 12 && !source.Any(char.IsDigit)
            && source.AsSpan().IndexOfAny("()（）") < 0
            && !NumberWords.IsMatch(source) && !NumberLabel.IsMatch(source);
    }

    // A damaged run can include mistyped suffixes even when the chapter's
    // shuffled row IDs are still recognizable. Only exact wire positions can
    // support another line. Never infer a number from its neighbors' text.
    internal static IEnumerable<string> NearbyWireTails(IReadOnlyList<(string Source, string Target)> lines)
    {
        var anchors = new List<(int Index, int Step, string Source)>();
        var candidates = new List<(int Index, string Source)>();
        for (int i = 0; i < lines.Count; ++i)
        {
            var (source, target) = lines[i];
            if (target.Length < 8 || target[^4] != ')' || target[^5] != '。') continue;
            if (!TryNumberTail(source,target,out int id))
            {
                // Also allow a single, matched, full-line aside with the
                // digits appended outside it. Exclude other bracket shapes.
                if (source.Length is < 18 or > 4096 || target.Length > 8192
                    || source[0] != '(' || source[^1] != ')' || target[0] != '('
                    || !TryNumberTail(source[1..^1],target[1..],out id)) continue;
            }
            int step = 0;
            if (i + 2 <= Math.Min(lines.Count,997))
            {
                if (id == Wire(i+2,619)) step = 619;
                else if (id == Wire(i+2,379)) step = 379;
            }
            if (step != 0) anchors.Add((i,step,source));
            else candidates.Add((i,source));
        }
        if (anchors.Count < 3) yield break;
        int first = 0;
        foreach (var (index,source) in candidates)
        {
            while (first < anchors.Count && anchors[first].Index < index - 48) ++first;
            var independent = new HashSet<(int Step, string Source)>();
            int initial = 0, retry = 0;
            for (int j = first; j < anchors.Count && anchors[j].Index <= index + 48; ++j)
            {
                var a = anchors[j];
                if (a.Source == source || !independent.Add((a.Step,a.Source))) continue;
                if ((a.Step == 619 ? ++initial : ++retry) < 3) continue;
                yield return source;
                break;
            }
        }
    }

    private static readonly Regex LargeQuantity = new("[0-9]{3,6}",Options);

    internal static bool PossibleCopy(string original,string target) =>
        original.Length is >= 15 and <= 4096 && target.Length is >= 5 and <= 2048
        && target.AsSpan().ContainsAnyInRange('\u3400','\u9fff') && LargeQuantity.IsMatch(target)
        && !original.Any(char.IsDigit) && original.Count(char.IsAsciiLetter) >= 10
        && original.AsSpan().IndexOfAny('[','{','\\') < 0 && !NumberWords.IsMatch(original);

    // Never infer a new fact from the sentence length alone. The same
    // number must be explicit in a nearby source. Normally require an
    // exact duplicate. For the preceding line only, also detect a closely
    // matching long sentence with no shared English content words.
    internal static bool CopiedQuantity(string original,string target,string previous,string previousTarget,
        bool adjacent = false)
    {
        if (previous == original || NumberLabel.IsMatch(original) || previous.Length > 4096
            || previousTarget.Length > 2048 || !previous.Any(char.IsDigit) || !PossibleCopy(original,target)) return false;
        var numbers = LargeQuantity.Matches(previous).Select(m=>m.Value).ToHashSet(StringComparer.Ordinal);
        numbers.IntersectWith(LargeQuantity.Matches(previousTarget).Select(m=>m.Value));
        if (!LargeQuantity.Matches(target).Any(m=>numbers.Contains(m.Value))) return false;
        if (target.Equals(previousTarget,StringComparison.Ordinal)) return true;
        if (!adjacent || target.Length < 18 || previousTarget.Length < 18
            || original.Count(char.IsAsciiLetter)<32 || previous.Count(char.IsAsciiLetter)<32) return false;
        static IEnumerable<string> Words(string s) => Word.Matches(s).Where(m=>m.Length>=4).Select(m=>m.Value);
        if (Words(original).Intersect(Words(previous),StringComparer.OrdinalIgnoreCase).Any()) return false;
        static HashSet<int> Pairs(string s)
        {
            var pairs = new HashSet<int>();
            for (int i=1; i<s.Length; i++)
                if (s[i-1] is >= '\u3400' and <= '\u9fff' && s[i] is >= '\u3400' and <= '\u9fff')
                    pairs.Add(s[i-1]<<16 | s[i]);
            return pairs;
        }
        var a=Pairs(target);
        var b=Pairs(previousTarget);
        return a.Count>=14 && b.Count>=14 && 200*a.Intersect(b).Count() >= 45*(a.Count+b.Count);
    }

    private static bool LooksLikeQuantity(string text,int start,int end)
    {
        if (start > 0 && text[start-1] is '$' or '¥' or '￥' or '€' or '£') return true;
        var suffix = text.AsSpan(end).TrimStart();
        if (suffix.Length == 0)
        {
            var prefix = text.AsSpan(0,start).TrimEnd();
            return prefix.Length == 0 || !"。.!?！？)）…".Contains(prefix[^1]);
        }
        return "%％年月日时時分秒万萬亿億元美块塊岁歲公里斤米磅人个個号號点點".Contains(suffix[0])
            || suffix.Length > 1 && suffix[0] is '.' or ',' or ':' && char.IsDigit(suffix[1]);
    }
}
