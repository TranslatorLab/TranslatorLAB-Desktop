namespace TranslatorLab.App;

// Preserve the original spelling of literal HTTP(S) addresses. This scanner
// never resolves a host, decodes escapes or normalizes case-sensitive paths.
internal static class DisplayWebAddress
{
    internal static int Length(ReadOnlySpan<char> value)
    {
        int start = value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8
            : value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        if (start == 0 || value.Length == start || !char.IsAsciiLetterOrDigit(value[start])) return 0;
        int end = start, depth = 0;
        for (; end < value.Length; end++)
        {
            char c = value[end];
            if (char.IsAsciiLetterOrDigit(c) || "-._~:/?#@!&*+,;=".Contains(c)) continue;
            if (c == '(') { depth++; continue; }
            if (c == ')' && depth > 0) { depth--; continue; }
            // Don't consume printf fields or a following game control.
            if (c == '%' && end + 2 < value.Length
                && char.IsAsciiHexDigit(value[end+1]) && char.IsAsciiHexDigit(value[end+2]))
            {
                end += 2;
                continue;
            }
            break;
        }
        while (end > start && ".,;:!?".Contains(value[end - 1])) end--;
        return end;
    }

    private static ReadOnlySpan<char> Next(string text, ref int offset)
    {
        while (offset < text.Length)
        {
            int i = text.AsSpan(offset).IndexOfAny('h','H');
            if (i < 0) break;
            int start = offset + i;
            int length = Length(text.AsSpan(start));
            offset = start + Math.Max(length, 1);
            if (length != 0) return text.AsSpan(start, length);
        }
        return default;
    }

    // Older UI labels can intentionally display just the host. Do not
    // extend this exception to a path, query, second link or dialogue.
    internal static bool IsHostLabel(string source, string value)
    {
        var label = value.AsSpan().Trim();
        if (!label.Contains('.') || label.IndexOfAnyExcept(
            "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.-") >= 0) return false;
        int i = 0;
        var address = Next(source, ref i);
        return !address.IsEmpty && address[(address.IndexOf("://")+3)..].SequenceEqual(label)
            && Next(source, ref i).IsEmpty;
    }

    internal static bool Changed(string source, string value)
    {
        if (!source.Contains("://", StringComparison.Ordinal)
            && !value.Contains("://", StringComparison.Ordinal)) return false;
        int a = 0, b = 0;
        while (true)
        {
            var left = Next(source, ref a);
            if (!left.SequenceEqual(Next(value, ref b))) return true;
            if (left.IsEmpty) return false;
        }
    }
}
