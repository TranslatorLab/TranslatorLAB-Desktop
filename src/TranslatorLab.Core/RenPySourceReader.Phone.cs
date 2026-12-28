namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    internal static string? PhoneLiteral(LogicalLine line, int offset)
    {
        var value = line.Strings.FirstOrDefault(s => s.Offset == offset);
        return value is { Raw: false, Triple: false, Quote: '\'' or '"', Body.Length: <= 4096 }
            ? DecodeMarked(value.Body) : null;
    }

    // Preserve physical ranges so the generic RPYC scanner can still
    // inspect unrelated display fields in the same Python container.
    internal static Queue<(int Start, int End)>? PhoneCallRanges(
        string text, string source, int offset, Action<CatalogEntry>? emit, CancellationToken token)
    {
        if (text.Length > MaxContainerBytes || !text.Contains("send_phone_message", StringComparison.Ordinal))
            return null;
        int cursor = 0, start = 0;
        string? Next()
        {
            if (cursor >= text.Length) return null;
            int from = cursor, end = text.IndexOf('\n', from);
            cursor = end < 0 ? text.Length : end + 1;
            return end < 0 ? text[from..] : text[from..end];
        }
        var reader = new RenPyCompiledChat.Phone(source, emit, offset, compiled: true);
        Queue<(int, int)>? calls = null;
        foreach (var statement in ReadStatements(Next, token))
        {
            if (reader.Read(statement)) (calls ??= new()).Enqueue((start, cursor));
            start = cursor;
        }
        return calls;
    }
}
