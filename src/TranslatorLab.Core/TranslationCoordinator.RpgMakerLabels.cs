using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator
{
    // A numbered caption is often copied verbatim when it is surrounded by
    // more control slots than words. Keep the frame here, including its
    // own serial, and submit only the caption in its original chapter row.
    private static readonly Regex NumberedHeading = new(
        @"\A\[(?:[A-Z]{1,5}[ -])*(?<body>[A-Za-z]+(?:[ -][A-Za-z]+){0,7})(?:-[A-Z]{2,5}| (?:[①-⑳]|[0-9]{1,4})(?:-[0-9]{1,4})?)\]\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex DecoratedCaption = new(
        @"\A\\[cC]\[[0-9]{1,4}\](?<ornament>[♥♡❤★☆♪♫])(?<body>[A-Za-z]{3,32}(?: [A-Za-z]+){0,3}) ?[0-9]{1,4}\k<ornament>\\[cC]\[0\]\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex PlainCaption = new(
        @"\A(?<body>[A-Z][a-z]+(?: [A-Z][a-z]+){1,3}) [0-9]{1,4}\z", RegexOptions.CultureInvariant);
    private static readonly Regex CaptionLetters = new("[A-Za-z]+", RegexOptions.CultureInvariant);

    // No surrounding decoration means a name followed by a count could
    // look like a heading. Only infer a frame for a full series of labels
    // with the same title and at least two distinct numbers. Scan once.
    private static string? PlainRpgSeries(IReadOnlyList<CatalogEntry> chapter)
    {
        if (chapter.Count < 2) return null;
        string? body = null;
        bool distinct = false;
        foreach (var row in chapter)
        {
            if (row.Kind != "dialogue" || row.Text.Length is < 5 or > 128 || !char.IsAsciiDigit(row.Text[^1]))
                return null;
            var match = PlainCaption.Match(row.Text);
            if (!match.Success) return null;
            var caption = match.Groups["body"].Value;
            body ??= caption;
            if (caption != body) return null;
            distinct |= row.Text != chapter[0].Text;
        }
        return distinct ? body : null;
    }

    private static ChapterLine? NumberedRpgLabel(CatalogEntry entry, string source, ProtectedText p,
        string? plainSeries, ref int serial)
    {
        if (!p.RpgMakerSyntax || p.RpgNarration || source.Length is < 5 or > 128) return null;
        if (source.EndsWith('?') && source.Contains('['))
            return NumberedRpgQuestion(entry, source, p, ref serial);
        string body;
        if (source[0] == '[' && p.Tokens.Count >= 2 && p.Tokens.First().Value == "[" && p.Tokens.Last().Value == "]")
            body = NumberedHeading.Match(source).Groups["body"].Value;
        else if (source[0] == '\\' && p.Tokens.Count == 2)
            body = DecoratedCaption.Match(source).Groups["body"].Value;
        else if (plainSeries != null && p.Tokens.Count == 0 && source.StartsWith(plainSeries, StringComparison.Ordinal))
            body = plainSeries;
        else return null;
        if (!body.Any(char.IsAsciiLetterLower)) return null;
        int start = p.Text.IndexOf(body, StringComparison.Ordinal);
        if (start < 0) return null;
        // Keep protected keys (not raw control bytes) for the ordinary Restore
        // pass to check the original token count, order and bracket boundaries.
        return new ChapterLine(entry, source, p, body, [], null,
            (p.Text[..start], p.Text[(start + body.Length)..]), NumberedLabel: true);
    }

    // Restore prompts contain two independently visible spans. Keep the
    // serial/acronyms at the edges of the label, not in the translated body.
    private static readonly Regex EmbeddedCode = new(@" [A-Z]{1,5}[ -]", RegexOptions.CultureInvariant);
    private static ChapterLine? NumberedRpgQuestion(CatalogEntry entry, string source, ProtectedText p, ref int serial)
    {
        int left = source.IndexOf('[');
        if (left <= 0 || source[^2] != ']' || p.Tokens.Count < 2 || p.Tokens.First().Value != "["
            || p.Tokens.Last().Value != "]" || !source.AsSpan(0, left).Contains(' ')
            || !source.Take(left).All(c => char.IsAsciiLetter(c) || c is ' ' or '\'')) return null;
        var heading = NumberedHeading.Match(source[left..^1]);
        if (!heading.Success) return null;
        var body = heading.Groups["body"].Value;
        if (!body.Any(char.IsAsciiLetterLower)) return null;
        var codes = EmbeddedCode.Matches(body);
        int start = p.Text.IndexOf(body, left, StringComparison.Ordinal);
        if (start < 0) return null;

        // Every slot holds protected text, so final restoration checks
        // placeholder sequence against the original source, including numbers.
        var tags = new List<(string Id, string Token)>();
        var prompt = new System.Text.StringBuilder(source[..left]);
        var position = left;
        var next = serial;
        void Slot(int index, int length)
        {
            prompt.Append(p.Text.AsSpan(position, index - position));
            var id = FormattableString.Invariant($"[V{++next:D3}]");
            tags.Add((id, p.Text.Substring(index, length)));
            prompt.Append(id);
            position = index + length;
        }
        Slot(left, start - left);
        foreach (Match code in codes)
            Slot(start + code.Index, code.Length);
        Slot(start + body.Length, p.Text.Length - 1 - start - body.Length);
        serial = next;
        return new ChapterLine(entry, source, p, prompt.Append('?').ToString(), tags, null, null, NumberedLabel: true);
    }

    private static bool ValidRpgQuestionBody(ChapterLine row, string value)
    {
        int previous = -1;
        foreach (var (id, _) in row.Markers)
        {
            int index = value.IndexOf(id, StringComparison.Ordinal);
            if (index <= previous) return false;
            if (previous >= 0 && !ValidRpgLabelBody("", value[previous..index])) return false;
            if (previous == -1 && !value.AsSpan(0,index).ContainsAnyInRange('\u3400', '\u9fff')) return false;
            previous = index + id.Length;
        }
        return true;
    }

    private static bool ValidRpgLabelBody(string body, string value)
    {
        if (!value.AsSpan().ContainsAnyInRange('\u3400', '\u9fff')
            || value.Any(c => char.IsNumber(c) || c is '♥' or '♡' or '❤' or '★' or '☆' or '♪' or '♫')) return false;
        // Preserve meaningful uppercase initials, without accepting untranslated prose.
        var initials = CaptionLetters.Matches(body).Select(m => m.Value).Where(w => w.All(char.IsAsciiLetterUpper));
        return CaptionLetters.Matches(value).Select(m => m.Value).SequenceEqual(initials);
    }
}

