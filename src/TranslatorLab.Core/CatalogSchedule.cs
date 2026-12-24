namespace TranslatorLab.App;

internal static class CatalogSchedule
{
    // Keep the original cache kind. Only the model's display role is normalized.
    internal static string Role(string kind) => kind is "menu" or "ui" or "name" or "dialogue" ? kind : "other";
    internal static string Role(CatalogEntry entry) =>
        entry.Kind == "name" && !CatalogSpeaker.IsSpeaker(entry) ? "other" : Role(entry.Kind);

    // Match the progress tracker before a source index drops Context or an
    // earlier item absorbs an actor's identical name key. Only substitute an
    // original row with the same canonical text, never invent a declaration.
    internal static Func<CatalogEntry,CatalogEntry> MatchNameRoles(
        IReadOnlyList<CatalogEntry> entries, AppSettings settings, CancellationToken token)
    {
        if (!settings.SequentialTranslation) return static row => row;
        var names = new Dictionary<string,CatalogEntry>(StringComparer.Ordinal);
        foreach (var row in entries)
        {
            token.ThrowIfCancellationRequested();
            if (row.Kind != "name") continue;
            var text = TextIdentity.Canonicalize(row.Text);
            if (!names.TryGetValue(text,out var existing)
                || !CatalogSpeaker.IsSpeaker(existing) && CatalogSpeaker.IsSpeaker(row))
                names[text] = row with { Text = text };
        }
        return row => row.Kind == "name" && names.TryGetValue(row.Text,out var original)
            && CatalogSpeaker.IsSpeaker(original) != CatalogSpeaker.IsSpeaker(row) ? original : row;
    }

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

    // Change the ordering only at admission boundaries. The worker finishes
    // every accepted slot. Case aliases can finish out of source order, so a
    // count alone cannot identify the untouched part of a name batch.
    internal sealed class Phase((CatalogEntry Entry,GameTranslationContext Context)[] rows,
        AppSettings settings,bool sequential,bool canSwitch)
    {
        internal readonly (CatalogEntry Entry,GameTranslationContext Context)[] Rows=rows;
        internal readonly bool Sequential=sequential;
        private readonly HashSet<string>? _done=canSwitch ? new(StringComparer.Ordinal) : null;
        private bool _yielded;
        internal void Completed(CatalogEntry entry) => _done?.Add(entry.Text);
        internal bool Yield() => _yielded |= canSwitch && settings.SequentialTranslation!=Sequential;
        internal (CatalogEntry Entry,GameTranslationContext Context)[] Remaining() =>
            _yielded ? Rows.Where(x=>!_done!.Contains(x.Entry.Text)).ToArray() : [];
    }

    // The caller has already removed every position owned by an intact
    // chapter. Keep standalone dialogue in original order after the story.
    internal static async Task RunAsync(
        IEnumerable<(CatalogEntry Entry, GameTranslationContext Context)> standalone,
        Func<Phase,Task> runRows, Func<Task> runChapters, AppSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var batches = standalone.GroupBy(row => (row.Entry.Kind, Role: Role(row.Entry)))
            .OrderBy(batch => Rank(batch.Key.Role))
            .Select(group=>(group.Key.Role,Rows:group.ToArray())).ToList();
        (CatalogEntry Entry, GameTranslationContext Context)[]? dialogue = null;
        while (batches.Count!=0)
        {
            token.ThrowIfCancellationRequested();
            bool sequential=settings.SequentialTranslation;
            int names=batches.FindIndex(b=>b.Role=="name");
            int index=sequential && names>=0 ? names : 0;
            var batch=batches[index];
            if (batch.Role=="dialogue") { dialogue=batch.Rows; break; }
            var phase=new Phase(batch.Rows,settings,sequential,names>0);
            await runRows(phase).ConfigureAwait(false);
            var rest=phase.Remaining();
            if (rest.Length==0) batches.RemoveAt(index);
            else batches[index]=(batch.Role,rest);
        }
        token.ThrowIfCancellationRequested();
        await runChapters().ConfigureAwait(false);
        if (dialogue != null)
        {
            token.ThrowIfCancellationRequested();
            await runRows(new Phase(dialogue,settings,settings.SequentialTranslation,false)).ConfigureAwait(false);
        }
    }
}
