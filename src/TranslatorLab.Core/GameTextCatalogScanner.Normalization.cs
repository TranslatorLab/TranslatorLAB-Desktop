namespace TranslatorLab.App;

internal sealed partial class GameTextCatalogScanner
{
    private readonly record struct PreparedRow(CatalogEntry? Entry, bool Phone = false);

    private static PreparedRow PrepareRow(CatalogEntry? entry)
    {
        if (entry is null) return default;
        var text = NormalizeText(entry.Text);
        if (!IsStructurallyValidText(RpgMakerTextSyntax.MessageValidationText(entry.Kind, entry.Context, text)))
            return default;
        var kind = SanitizeKind(entry.Kind);
        var context = RuntimePriorityRank(entry) == 0
            ? NormalizeRuntimeIdentity(entry.Context) : SanitizeProvenance(entry.Context);
        var source = SanitizeSource(entry.Source);
        var node = SanitizeProvenance(entry.Node);
        var normalized = text == entry.Text && kind == entry.Kind && context == entry.Context
            && source == entry.Source && node == entry.Node ? entry
            : entry with { Kind = kind, Text = text, Context = context, Source = source, Node = node };
        if (RenPyCompiledMetadata.IsControl(normalized) || DiagnosticTextPolicy.IsRenPyParseReport(text))
            return default;
        if (!RenPyCompiledChat.TryReadPhoneAppend(normalized, out var message))
            return new(RenPyCompiledChat.MarkPhoneBody(normalized));
        return message == null ? default : new(RenPyCompiledChat.MarkPhoneBody(normalized with
            { Kind = "ui", Context = "compiled-chat", Text = NormalizeText(message) }), Phone: true);
    }

    private static IReadOnlyList<CatalogEntry> NormalizeEntries(
        IReadOnlyList<CatalogEntry> entries, CancellationToken token) =>
        NormalizeCatalog(entries, CatalogCachePlan.Current, token);

    internal static IReadOnlyList<CatalogEntry> NormalizeCatalog(
        IReadOnlyList<CatalogEntry> entries, CatalogCachePlan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Catalog rows describe occurrences. A shared translation does not
        // erase a later line/event that anchors playback.
        var selected = new Dictionary<
            (string Kind, string Text, string Context, string Source, string Node, int Sequence), CatalogEntry>(
                plan.Capacity(entries.Count, 192));
        Dictionary<string, CatalogEntry>? phoneMessages = null;
        string? lastSource = null;
        string upperSource = "";
        void Accept(PreparedRow prepared)
        {
            if (prepared.Entry is not { } row) return;
            if (prepared.Phone)
            {
                (phoneMessages ??= new(StringComparer.Ordinal)).TryAdd(row.Text, row);
                return;
            }
            if (lastSource != row.Source)
            {
                lastSource = row.Source;
                upperSource = lastSource.ToUpperInvariant();
            }
            var key = (row.Kind, row.Text, row.Context, upperSource, row.Node, row.StorySequence);
            if (!selected.TryGetValue(key, out var current) || CompareCatalogProvenance(row, current) < 0)
                selected[key] = row;
        }

        // Custom lists can have stateful indexers. Parallelize only frozen
        // arrays and the scanner's own lists, never a caller's enumerator.
        if (plan.Workers <= 1 || plan.L2BlockBytes <= 0 || plan.L3WindowBytes < 256 || entries.Count < 4096 ||
            entries is not CatalogEntry[] && entries.GetType() != typeof(List<CatalogEntry>))
        {
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                Accept(PrepareRow(entry));
            }
        }
        else
        {
            PrepareWindows(entries, plan, token, Accept);
        }
        token.ThrowIfCancellationRequested();
        var rows = RenPyCompiledMetadata.WithoutAssetSeries(selected.Values);
        if (RenPyCompiledMetadata.FindTemplateIds(selected.Values) is { } templateIds)
            rows = rows.Where(row => !templateIds.Contains(row));
        token.ThrowIfCancellationRequested();
        if (RenPyTranslationArtifacts.Find(selected.Values) is { } artifacts)
            rows = rows.Where(row => !artifacts.Contains(row));
        token.ThrowIfCancellationRequested();
        if (RenPySupporterCredits.Find(selected.Values) is { } credits)
            rows = rows.Where(row => !credits.Contains(row));
        if (phoneMessages != null)
        {
            foreach (var row in selected.Values)
                if (row.Kind == "ui" && phoneMessages.ContainsKey(row.Text)
                    && RenPyCompiledChat.IsIndependentUi(row))
                    phoneMessages.Remove(row.Text);
            rows = rows.Concat(phoneMessages.Values);
        }
        token.ThrowIfCancellationRequested();
        var ordered = rows
            .OrderBy(RuntimePriorityRank)
            .ThenBy(entry => entry.Source, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Node, StringComparer.Ordinal)
            .ThenBy(entry => entry.StorySequence)
            .ThenBy(entry => entry.Kind, StringComparer.Ordinal)
            .ThenBy(entry => entry.Text, StringComparer.Ordinal)
            .ToArray();
        token.ThrowIfCancellationRequested();
        return ordered;
    }

    // Bound temporary storage per scan, even for a million-row catalog.
    // Account for the row, object headers, scratch and UTF-16 payload. A
    // single unusually long string may exceed a block but is never split.
    private static void PrepareWindows(IReadOnlyList<CatalogEntry> entries, CatalogCachePlan plan,
        CancellationToken token, Action<PreparedRow> accept)
    {
        const int overhead = 256;
        var rows = new PreparedRow[plan.Capacity(entries.Count, overhead)];
        var blocks = new List<(int Start, int End)>();
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Min(plan.Workers, 6) };
        for (int first = 0; first < entries.Count;)
        {
            blocks.Clear();
            long bytes = 0;
            int end = first;
            while (end < entries.Count && end - first < rows.Length && bytes < plan.L3WindowBytes)
            {
                token.ThrowIfCancellationRequested();
                int start = end;
                long stop = Math.Min(bytes + plan.L2BlockBytes, plan.L3WindowBytes);
                do
                {
                    var e = entries[end++];
                    bytes += overhead;
                    if (e != null)
                        bytes += 2L * ((long)(e.Text?.Length ?? 0) + (e.Context?.Length ?? 0)
                            + (e.Source?.Length ?? 0) + (e.Node?.Length ?? 0) + (e.Kind?.Length ?? 0));
                } while (bytes < stop && end < entries.Count && end - first < rows.Length);
                blocks.Add((start, end));
            }
            Parallel.For(0, blocks.Count, options, block =>
            {
                var (start, limit) = blocks[block];
                for (int i = start; i < limit; i++)
                {
                    token.ThrowIfCancellationRequested();
                    rows[i - first] = PrepareRow(entries[i]);
                }
            });
            // The serial merge keeps the first occurrence, phone aliases,
            // source preference and stable ordering independent of timing.
            for (int i = 0; i < end - first; i++)
            {
                token.ThrowIfCancellationRequested();
                accept(rows[i]);
                rows[i] = default;
            }
            first = end;
        }
    }
}
