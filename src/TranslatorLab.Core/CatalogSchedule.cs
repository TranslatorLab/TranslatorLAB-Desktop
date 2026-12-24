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
    internal static Func<CatalogEntry,CatalogEntry> MatchRoles(
        IReadOnlyList<CatalogEntry> entries, AppSettings settings, CancellationToken token,
        Func<CatalogEntry,int> chapterNumber, bool standaloneOnly=false)
    {
        var names = new Dictionary<string,CatalogEntry>(StringComparer.Ordinal);
        var choices = new Dictionary<string,CatalogEntry>(StringComparer.Ordinal);
        foreach (var row in entries)
        {
            token.ThrowIfCancellationRequested();
            if (row.Kind=="menu" && (!standaloneOnly || chapterNumber(row)<0)
                && (CatalogChoice.IsChoice(row) || chapterNumber(row)>=0))
            {
                var key=TextIdentity.Canonicalize(row.Text);
                if (!choices.TryGetValue(key,out var previous)
                    || chapterNumber(previous)<0 && chapterNumber(row)>=0)
                    choices[key]=row with {Text=key};
                continue;
            }
            if (row.Kind != "name") continue;
            var text = TextIdentity.Canonicalize(row.Text);
            if (!names.TryGetValue(text,out var existing)
                || !CatalogSpeaker.IsSpeaker(existing) && CatalogSpeaker.IsSpeaker(row))
                names[text] = row with { Text = text };
        }
        return row =>
        {
            // Keep an exact story position, especially when the player joined
            // midway. A generic screen alias must not hide a real choice.
            if (row.Kind=="menu" && choices.TryGetValue(row.Text,out var choice)
                && chapterNumber(row)<0 && (settings.SequentialTranslation
                    || row.Source==choice.Source && row.Node==choice.Node))
                return choice;
            return settings.SequentialTranslation && row.Kind=="name" && names.TryGetValue(row.Text,out var original)
                && CatalogSpeaker.IsSpeaker(original)!=CatalogSpeaker.IsSpeaker(row) ? original : row;
        };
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
        AppSettings settings,bool sequential, bool choice, HashSet<CatalogEntry>? admitted)
    {
        internal readonly (CatalogEntry Entry,GameTranslationContext Context)[] Rows=rows;
        internal readonly bool Sequential=sequential;
        internal readonly bool Choice=choice;
        private bool _yielded;
        internal void Completed(CatalogEntry entry) => admitted?.Add(entry);
        internal bool Yield() => _yielded |= admitted!=null && settings.SequentialTranslation!=Sequential;
    }

    // Story options are extra attempts at the existing menu keys. Disabling
    // ordering drops only unsubmitted attempts, never their intact chapters.
    internal static async Task RunAsync(
        IEnumerable<(CatalogEntry Entry, GameTranslationContext Context)> standalone,
        Func<Phase,Task> runRows, Func<Task> runChapters, AppSettings settings, CancellationToken token,
        IEnumerable<(CatalogEntry Entry, GameTranslationContext Context)>? chapterChoices=null)
    {
        token.ThrowIfCancellationRequested();
        var inventory=standalone.ToArray();
        var dialogue=inventory.Where(x=>x.Entry.Kind=="dialogue").ToArray();
        var admitted=new HashSet<CatalogEntry>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            bool sequential=settings.SequentialTranslation;
            var work=inventory.Where(x=>x.Entry.Kind!="dialogue")
                .Select(x=>(Row:x,Role:sequential && CatalogChoice.IsChoice(x.Entry) ? "choice" : Role(x.Entry)));
            if (sequential && chapterChoices!=null)
                work=work.Concat(chapterChoices.Select(x=>(Row:x,Role:"choice")));
            var batches=work.Where(x=>!admitted.Contains(x.Row.Entry))
                .GroupBy(x=>(x.Row.Entry.Kind,x.Role))
                .OrderBy(group=>sequential ? OrderedRank(group.Key.Role) : Rank(group.Key.Role));
            bool changed=false;
            foreach (var batch in batches)
            {
                token.ThrowIfCancellationRequested();
                var phase=new Phase(batch.Select(x=>x.Row).ToArray(),settings,sequential,batch.Key.Role=="choice",admitted);
                await runRows(phase).ConfigureAwait(false);
                if (phase.Yield()) { changed=true; break; }
            }
            if (!changed) break;
        }
        token.ThrowIfCancellationRequested();
        await runChapters().ConfigureAwait(false);
        if (dialogue.Length!=0)
        {
            token.ThrowIfCancellationRequested();
            await runRows(new Phase(dialogue,settings,settings.SequentialTranslation,false,null)).ConfigureAwait(false);
        }
    }

    internal static int OrderedRank(string role) => role switch
    {
        "name"=>0, "menu"=>1, "ui"=>2, "choice"=>3, "dialogue"=>5, _=>4
    };
}
