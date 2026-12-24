namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator
{
    // Only the source index lives for the duration of a game. Translation values
    // are resolved from the active language layer for each request, not copied
    // into a second cache that could outlive a correction or cache clear.
    private readonly record struct SlotScope(string File, string Kind, string Shape);
    private readonly Dictionary<SlotScope, Dictionary<string, ChapterSlotTemplate>> _slotSources = new();
    private const int MaxVariants = 128;

    private bool CanReuseLocalRows => _localChapter != null
        && ConfiguredResultQuality == TranslationResultQuality.MachineDraft
        && _settings.SourceLanguage is "auto" or "en" && _settings.TargetLanguage is "zh-CN" or "zh-TW";

    private void IndexChapterSlots(CatalogEntry entry, string source)
    {
        if (!CanReuseLocalRows || !_cache.UsesRenPySyntax || string.IsNullOrEmpty(entry.Source)
            || entry.Kind is not ("dialogue" or "menu") || source.AsSpan().IndexOfAny('[','{') < 0) return;
        var shape = ChapterSlotTemplate.Create(RenPyTextProtector.Protect(source, renPySyntax:true));
        if (shape == null) return;
        var scope = new SlotScope(entry.Source, entry.Kind, shape.Key);
        if (!_slotSources.TryGetValue(scope, out var group)) _slotSources[scope] = group = new(StringComparer.Ordinal);
        if (group.Count <= MaxVariants) group.TryAdd(source,shape);
    }

    // A link is either a previous still-to-be-generated row, or a validated
    // cache hit. In both cases the target remains a NEW cache key at commit.
    private sealed record RowLink(int Leader, bool Rebind = false, ChapterSlotTemplate? To = null,
        string? Text = null, SlotScope Scope = default);
    private sealed record ChapterReuse(IReadOnlyList<int>? Original, List<int> Context, Dictionary<int,RowLink> Links);

    private bool TryResolveSlot(SlotScope scope, string layer, ChapterSlotTemplate target, out string? bound)
    {
        bound = null;
        if (!_slotSources.TryGetValue(scope, out var group) || group.Count is < 2 or > MaxVariants) return false;
        foreach (var (source,shape) in group)
        {
            if (!ChapterHit(scope.Kind, layer, source, out var cached)) continue;
            if (cached.Quality != TranslationResultQuality.MachineDraft) return false;
            var value = shape.Bind(cached.Text,target);
            if (value == null || bound != null && bound != value) return false;
            bound = value;
        }
        return true;
    }

    private ChapterReuse? ReuseChapterRows(ChapterLine[] lines, IReadOnlyList<int>? known, string layer)
    {
        if (!CanReuseLocalRows) return null;
        var exact = new Dictionary<(string Kind,string Text),int>();
        var leaders = new Dictionary<SlotScope,int>();
        var links = new Dictionary<int,RowLink>();
        var context = new List<int>();
        int next = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (known != null && next < known.Count && i == known[next])
            {
                next++;
                context.Add(i);
                continue;
            }
            var row = lines[i];
            var key = (row.Entry.Kind,row.Source);
            if (exact.TryGetValue(key, out var previous))
            {
                // Same cache identity. Per-chapter [Vnnn] IDs are deliberately
                // ignored: reuse the restored value only AFTER validating it.
                links.Add(i,new RowLink(previous));
                context.Add(i);
                continue;
            }
            exact.Add(key,i);
            if (_slotSources.Count == 0 || row.Markers.Count == 0) continue;
            var target = ChapterSlotTemplate.Create(row.Protected);
            if (target == null) continue;
            var scope = new SlotScope(row.Entry.Source,row.Entry.Kind,target.Key);
            if (!TryResolveSlot(scope,layer,target,out var bound)) continue;
            if (bound != null)
            {
                // Never import an earlier prose spelling of a declared name.
                if (row.Names != null || MentionsSpeaker(row.Source)) continue;
                if (!_cache.CanPublishChapterLine(_settings.SourceLanguage, _settings.TargetLanguage,
                        row.Entry.Kind, layer, row.Source, bound)) continue;
                links.Add(i,new RowLink(-1,To:target,Text:bound,Scope:scope));
            }
            else if (leaders.TryGetValue(scope,out var leader))
                links.Add(i,new RowLink(leader, Rebind:true));
            else
            {
                leaders.Add(scope,i);
                continue;
            }
            context.Add(i);
        }
        return links.Count == 0 ? null : new(known,context,links);
    }

    private string ResolveChapterLink(RowLink link, string?[] restored, ChapterLine target, int index,
        IReadOnlyList<string> result)
    {
        if (link.Leader < 0) return link.Text!;
        if (!link.Rebind) return restored[link.Leader]!;
        // The leader was already restored and checked. Renumber its validated
        // raw slots by position, then apply the target's own controls, source
        // checks and glossary. Never replace arbitrary substrings in a draft.
        int pos = 0;
        var remapped = ChapterTag.Replace(result[link.Leader], _ => pos < target.Markers.Count
            ? target.Markers[pos++].Id
            : throw new InvalidDataException("模板占位符数量不一致。"));
        return RestoreChapterLine(target,remapped,index + 1);
    }

    private void CheckChapterReuse(ChapterReuse? reuse, string layer)
    {
        if (reuse == null) return;
        foreach (var link in reuse.Links.Values)
            if (link.Leader < 0 && (!TryResolveSlot(link.Scope,layer,link.To!,out var current) || current != link.Text))
                throw new InvalidDataException("章节模板缓存已失效，整章未写入。");
    }
}
