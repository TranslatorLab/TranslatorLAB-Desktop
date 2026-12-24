namespace TranslatorLab.App;

internal static class CatalogSchedule
{
    // Keep the original cache kind. Only the model's display role is normalized.
    internal static string Role(string kind) => kind is "menu" or "ui" or "name" or "dialogue" ? kind : "other";
    internal static string Role(CatalogEntry entry) =>
        entry.Kind == "name" && !CatalogSpeaker.IsSpeaker(entry) ? "other" : Role(entry.Kind);

    internal static int Rank(string kind) => kind switch
    {
        "menu" => 0,
        "ui" => 1,
        "name" => 2,
        "dialogue" => 4,
        _ => 3,
    };

    // Dynamic requests usually arrive as one kind. Also protect direct
    // provider callers and keep every ID with its original source row.
    internal static IEnumerable<IGrouping<string, TranslationRequestItem>> Requests(
        IReadOnlyList<TranslationRequestItem> items) =>
        items.GroupBy(item => item.Kind, StringComparer.Ordinal).OrderBy(group => Rank(group.Key));

    // The caller has already removed every position owned by an intact
    // chapter. Keep standalone dialogue in original order after the story.
    internal static async Task RunAsync(
        IEnumerable<(CatalogEntry Entry, GameTranslationContext Context)> standalone,
        Func<(CatalogEntry Entry, GameTranslationContext Context)[], Task> runRows,
        Func<Task> runChapters, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var batches = standalone.GroupBy(row => (row.Entry.Kind, Role: Role(row.Entry)))
            .OrderBy(batch => Rank(batch.Key.Role));
        (CatalogEntry Entry, GameTranslationContext Context)[]? dialogue = null;
        foreach (var batch in batches)
        {
            token.ThrowIfCancellationRequested();
            if (batch.Key.Role == "dialogue") dialogue = batch.ToArray();
            else await runRows(batch.ToArray()).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        await runChapters().ConfigureAwait(false);
        if (dialogue != null)
        {
            token.ThrowIfCancellationRequested();
            await runRows(dialogue).ConfigureAwait(false);
        }
    }
}
