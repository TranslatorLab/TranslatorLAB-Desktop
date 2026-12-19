namespace TranslatorLab.App;

// Only the type of protected item crosses into the offline text plan. Never
// send a variable name, expression, value or control tag to the model.
internal sealed record OfflineVariableSentence(string Text, string[] Placeholders)
{
    private const string Stem = "ZXV";

    internal static OfflineVariableSentence? Create(string kind, ProtectedText source)
    {
        if (kind is not ("dialogue" or "menu") || source.RpgMakerSyntax ||
            source.Text.Length > 400 || source.Tokens.Count is < 1 or > 4 ||
            source.Text.AsSpan().IndexOfAny("\r\n[{") >= 0 ||
            source.Text.Contains(Stem, StringComparison.OrdinalIgnoreCase)) return null;
        var text = source.Text;
        var keys = new string[source.Tokens.Count];
        int index = 0;
        foreach (var (key, value) in source.Tokens)
        {
            // Keep formatting, waits, escaped literals and compound templates
            // on the literal-preserving segmented path.
            if (value.Length < 3 || value[0] != '[' || value[1] == '[' || value[^1] != ']') return null;
            int pos = text.IndexOf(key, StringComparison.Ordinal);
            if (pos < 0 || Joined(text, pos, key.Length)) return null;
            keys[index] = key;
            text = text.Remove(pos, key.Length).Insert(pos, Marker(index++));
        }
        var visible = text;
        for (int i = 0; i < keys.Length; i++)
            visible = visible.Replace(Marker(i), "", StringComparison.Ordinal);
        return visible.Any(char.IsLetter) ? new(text, keys) : null;
    }

    private static string Marker(int index) => Stem + (char)('A' + index);
    private static bool Joined(string value, int position, int length) =>
        position > 0 && char.IsAsciiLetterOrDigit(value[position - 1]) ||
        position + length < value.Length && char.IsAsciiLetterOrDigit(value[position + length]);

    internal string? Restore(string translated)
    {
        if (string.IsNullOrWhiteSpace(translated) || translated.Length > 8000 ||
            translated.AsSpan().IndexOfAny("\r\n[{") >= 0 ||
            translated.Contains("__RPT_", StringComparison.OrdinalIgnoreCase)) return null;
        // Verify the complete ordered marker set before exposing an item to
        // either streaming consumers or terminal reconciliation.
        int cursor = 0;
        for (int i = 0; i < Placeholders.Length; i++)
        {
            int pos = translated.IndexOf(Stem, cursor, StringComparison.OrdinalIgnoreCase);
            var marker = Marker(i);
            if (pos < 0 || !translated.AsSpan(pos).StartsWith(marker, StringComparison.Ordinal)
                || Joined(translated, pos, marker.Length)) return null;
            cursor = pos + marker.Length;
        }
        if (translated.IndexOf(Stem, cursor, StringComparison.OrdinalIgnoreCase) >= 0) return null;
        var visible = translated;
        for (int i = 0; i < Placeholders.Length; i++)
        {
            var marker = Marker(i);
            translated = translated.Replace(marker, Placeholders[i], StringComparison.Ordinal);
            visible = visible.Replace(marker, "", StringComparison.Ordinal);
        }
        return visible.Any(char.IsLetter) ? translated : null;
    }
}

