using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class TranslationCache
{
    // Exact destination keys only. Historical snapshots remain read-only,
    // and curated translations can still supersede a quarantined draft.
    private readonly HashSet<string> _shiftedDrafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string,ChapterRowLeak.Ids> _removedRowIds = new(StringComparer.Ordinal);
    // A rejected bare ID has no adjacent wire sequence to continue.
    private HashSet<string>? _removedBareFirstIds;
    private static readonly Regex EmbeddedRow = new(
        @"[0-9０-９]{3,6}\s*[/／]\s*[(（“「]?\s*[\u3400-\u9fff]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Called during startup, after recall but before the runtime is attached.
    // Only examine the selected language layer. Identify leaked wire IDs
    // by position, repeated clauses by chapter, and slash-separated rows
    // by consecutive echoes. Never promote unverified memory in bulk.
    internal int QuarantineShiftedDialogue(IReadOnlyList<CatalogEntry> entries, string source, string target,
        string layer, CancellationToken token, GameEngineKind engine = GameEngineKind.RenPy,
        StoryChapterIndex? storyIndex = null)
    {
        if (source is not ("auto" or "en") || target is not ("zh-CN" or "zh-TW")) return 0;
        string language = "";
        if (engine == GameEngineKind.RenPy)
        {
            if (!RenPyNativeLanguageContext.TryRead(layer,out language,out var inner) || inner.Length != 0) return 0;
        }
        else if (engine is not (GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
            || !UsesRpgMakerTextSyntax || layer.Length != 0) return 0;
        // This runs under the startup writer lease. Look up a candidate
        // without publishing it, using RecallMemory's exact layer order.
        string? Preview(string text,string key)
        {
            if (_entries.TryGetValue(key,out var current))
                return _qualities.GetValueOrDefault(key,TranslationResultQuality.CodexFinal)
                    == TranslationResultQuality.MachineDraft ? current : null;
            if (_memory == null || _shiftedDrafts.Contains(key)) return null;
            if (!_memory.Entries.TryGetValue(key,out var old))
            {
                if (_formerLayer == null || language != _libraryLayer) return null;
                key = Key(source,target,"dialogue",RenPyNativeLanguageContext.Scope(_formerLayer,""),text);
                if (!_memory.Entries.TryGetValue(key,out old))
                {
                    if (language != "") return null;
                    key = Key(source,target,"dialogue",text);
                    if (!_memory.Entries.TryGetValue(key,out old)) return null;
                }
            }
            return _memory.Qualities.GetValueOrDefault(key,TranslationResultQuality.CodexFinal)
                == TranslationResultQuality.MachineDraft ? old : null;
        }
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        bool Draft(CatalogEntry e, out string translated)
        {
            translated = "";
            if (e.Kind != "dialogue" || !TryGetEntry(source, target, e.Kind, layer, e.Text, out var hit)
                || hit.Quality != TranslationResultQuality.MachineDraft) return false;
            translated = hit.Text.Trim();
            return true;
        }
        static bool Echo(string text, string original) => text.Length >= 3
            && text.Any(char.IsAsciiLetter) && text.Equals(original.Trim(), StringComparison.OrdinalIgnoreCase);

        bool checkDashes = engine == GameEngineKind.RenPy
            && (language.Length == 0 || RenPySourceLanguageLayer.LanguageAliases("en").Contains(language));
        foreach (var group in (storyIndex ?? new StoryChapterIndex(entries, engine)).Chapters)
        {
            token.ThrowIfCancellationRequested();
            var lines = new List<(string Source,string Target)>(group.Count);
            int draftCount = 0;
            int prior = 0;
            bool priorPrefix = false;
            HashSet<int>? candidates = null;
            List<(int Index, bool Exact)>? tails = null;
            for (int n = 0; n < group.Count; n++)
            {
                token.ThrowIfCancellationRequested();
                // Preserve chapter offsets across choices, manual edits and missing drafts.
                lines.Add((string.Empty, string.Empty));
                var row = group[n];
                if (row.Kind != "dialogue") { prior = 0; continue; }
                var key = Key(source,target,"dialogue",layer,row.Text);
                var value = Preview(row.Text,key);
                ChapterRowLeak.Ids ids = default;
                if (value != null)
                {
                    bool confirmed = ChapterRowLeak.Inspect(row.Text,value,n+1<group.Count ? n+2 : 0,out ids);
                    if (confirmed) rejected.Add(row.Text);
                    if (engine == GameEngineKind.RenPy && ChapterRowLeak.BrokenNumberTail(row.Text,value))
                        (tails ??= []).Add((n,confirmed));
                    if (value.AsSpan().IndexOfAny('/','／') >= 0 && EmbeddedRow.IsMatch(value))
                        (candidates ??= []).Add(n);
                    if (UsesRpgMakerTextSyntax && ChapterRowLeak.PossibleCopy(row.Text,value))
                    {
                        for (int j = n-1; j >= Math.Max(0,n-8); --j)
                        {
                            var cue = group[j];
                            if (!cue.Text.Any(char.IsDigit)) continue;
                            var cueKey = Key(source,target,cue.Kind,layer,cue.Text);
                            if (_entries.TryGetValue(cueKey,out var translated)
                                && ChapterRowLeak.CopiedQuantity(row.Text,value,cue.Text,translated,j+1==n))
                            {
                                rejected.Add(row.Text);
                                break;
                            }
                        }
                    }
                    lines[n] = (row.Text, value);
                    draftCount++;
                }
                else if (!_entries.ContainsKey(key)) _removedRowIds.TryGetValue(key,out ids);
                if (prior != 0 && group[n-1].Text != row.Text
                    && (ChapterRowLeak.Continues(prior,ids.First,n+1,group.Count)
                        || priorPrefix && ids.Prefix && prior == n && ids.First == n + 1))
                {
                    rejected.Add(group[n-1].Text);
                    rejected.Add(row.Text);
                }
                prior = ids.Last;
                priorPrefix = ids.Prefix;
            }
            // Repeated damaged suffixes can include a single mistyped ID.
            // Never let an inferred match support another one.
            if (tails is {Count: >= 3})
                for (int j = 1; j < tails.Count-1; j++)
                {
                    var (index, exact) = tails[j];
                    var left = tails[j-1]; var right = tails[j+1];
                    if (exact || !left.Exact || !right.Exact || index-left.Index > 8 || right.Index-index > 8) continue;
                    if (group[left.Index].Text != group[right.Index].Text)
                        rejected.Add(group[index].Text);
                }
            if (engine == GameEngineKind.RenPy && draftCount >= 4)
            {
                rejected.UnionWith(ChapterRowLeak.NearbyWireTails(lines));
                RejectShiftedTail(group, lines, source, target, layer, rejected);
            }
            if (draftCount >= 20) rejected.UnionWith(CollapsedDialogue.Detect(lines));
            if (engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz && draftCount >= 12)
                rejected.UnionWith(RpgMakerAsideEcho.Detect(lines));
            if (engine == GameEngineKind.RenPy && draftCount >= 5)
                rejected.UnionWith(TargetLanguageValidation.EnglishDraftCluster(lines));
            if (checkDashes && draftCount >= 8)
                rejected.UnionWith(DashDialogueCluster(lines));
            if (candidates == null) continue;
            var speech = new List<int>();
            for (int pos = 0; pos < group.Count; ++pos)
            {
                var e = group[pos];
                if (e.Kind != "dialogue") continue;
                speech.Add(pos);
                var i = speech.Count - 1;
                if (i < 2 || !candidates.Contains(pos) || e.Text.Any(char.IsDigit)
                    || !Draft(e, out var joined)) continue;
                var marker = EmbeddedRow.Match(joined);
                var previous = group[speech[i - 1]];
                if (!marker.Success || !Echo(joined[..marker.Index].Trim(), previous.Text)
                    || !Draft(previous, out var carry) || !Echo(carry, group[speech[i - 2]].Text)
                    || previous.Text == e.Text || previous.Text == group[speech[i - 2]].Text) continue;
                rejected.Add(e.Text);
                rejected.Add(previous.Text);

                // Proceed backwards only as far as a confirmed duplicated
                // choice. Two short commands can legitimately have the same
                // translation. Require a much longer line with lost sentence
                // structure, close to the two independent echoes.
                for (int first = i - 2; first >= 0 && i - first <= 4; --first)
                {
                    var j = speech[first];
                    if (j == 0 || !Draft(group[j], out var duplicate)) break;
                    var choice = group[j - 1];
                    var sentence = group[j].Text.Trim();
                    if (choice.Kind != "menu" || sentence.Length < 18 || sentence.Length < 2 * choice.Text.Length
                        || !(sentence.StartsWith('(') && sentence.EndsWith(')') && !duplicate.StartsWith('(')
                            && !duplicate.StartsWith('（') || sentence.EndsWith('?') && !duplicate.EndsWith('?')
                            && !duplicate.EndsWith('？'))
                        || !TryGetEntry(source, target, "menu", layer, choice.Text, out var menu)
                        || !duplicate.Equals(menu.Text.Trim(), StringComparison.Ordinal)) continue;
                    for (int n = first; n <= i - 2; ++n) rejected.Add(group[speech[n]].Text);
                    break;
                }
            }
        }
        if (rejected.Count == 0) return 0;
        token.ThrowIfCancellationRequested();
        // Persisted drafts need a byte-for-byte backup. Recalled-only
        // candidates still have their source snapshot in historical memory.
        byte[]? raw = null;
        try
        {
            using var input = OpenSnapshotForRead(_path);
            raw = new byte[checked((int)input.Length)];
            input.ReadExactly(raw);
        }
        catch (FileNotFoundException) when (raw == null) { }
        if (raw != null) PreserveLanguageRepairJson(_path, raw);
        _nativeStore?.PreserveBeforeLanguageRepair();
        int removed = 0;
        foreach (var text in rejected)
        {
            // An inherited draft may not be published yet. Materialize only
            // the verified key, preserving any user edit or better candidate.
            if (!TryGetEntry(source,target,"dialogue",layer,text,out var candidate)
                || candidate.Quality != TranslationResultQuality.MachineDraft) continue;
            var key = Key(source, target, "dialogue", layer, text);
            lock (_gate)
            {
                if (!_qualities.TryGetValue(key, out var quality) || quality != TranslationResultQuality.MachineDraft)
                    continue;
                _shiftedDrafts.Add(key);
            }
            if (Remove(source, target, "dialogue", layer, text)) removed++;
        }
        return removed;
    }

    // Two rejected 001s alone say nothing about earlier rows. Walk back
    // only through consecutive drafts from this chapter and branch, stopping
    // at the pair of exact English echoes. Never shift a translation in place.
    private void RejectShiftedTail(IReadOnlyList<CatalogEntry> group, List<(string Source,string Target)> lines,
        string source, string target, string layer, HashSet<string> rejected)
    {
        static int Questions(string s) => s.AsSpan().Count('?') + s.AsSpan().Count('？');
        static string NormalizeEcho(string s) => s.Replace('？','?').Replace("? ","?");
        static bool Plain(string s) => s.Length is > 0 and <= 2400
            && !s.AsSpan().ContainsAny("[]{}\r\n\\") && !s.Any(char.IsDigit);

        if (_removedBareFirstIds is not { Count: >= 2 } removed || group.Count < 10) return;
        var last = group[^1];
        if (last.StoryChapter <= 0 || last.ChoiceFlow <= 0) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? echo = null;
        int mismatches = 0;
        for (int i = group.Count - 1; i >= Math.Max(0,group.Count - 18); --i)
        {
            var row = group[i];
            if (row.Kind != "dialogue" || row.ChoiceMenu != 0 || row.ChoiceFlow != last.ChoiceFlow || row.Source != last.Source
                || !Plain(row.Text) || !row.Text.Any(char.IsAsciiLetter)
                || row.Text.AsSpan().ContainsAnyInRange('\u3400','\u9fff')) return;
            if (i + 1 < group.Count && row.Node == group[i+1].Node && row.StorySequence == group[i+1].StorySequence) return;
            var key = Key(source,target,row.Kind,layer,row.Text);
            if (!seen.Add(key)) return;
            if (i >= group.Count - 2)
            {
                if (!removed.Contains(key) || _entries.ContainsKey(key)) return;
                continue;
            }
            var value = lines[i].Target;
            // A missing draft, a human correction or an unmaterialized
            // historical candidate cannot establish a continuous offset.
            if (!Plain(value) || !_entries.ContainsKey(key)) return;
            var later = group[i+2].Text;
            int marks = Questions(value);
            if (marks != Questions(later)) return;
            if (marks != Questions(row.Text)) mismatches++;
            if (value.AsSpan().ContainsAnyInRange('\u3400','\u9fff'))
            {
                if (echo != null) return;
                continue;
            }
            if (marks == 0 || Questions(row.Text) != 0 || row.Text.Length < 60 || later.Length > 40
                || later.Count(char.IsAsciiLetter) < 4 || NormalizeEcho(value) != NormalizeEcho(later)) return;
            if (echo == null) { echo = NormalizeEcho(value); continue; }
            if (echo == NormalizeEcho(value)) return;
            // Require the same offset for every question, including at
            // least four independent disagreements beyond the two echoes.
            if (mismatches >= 6 && group.Count - i >= 10)
                for (int j = i; j < group.Count - 2; j++) rejected.Add(group[j].Text);
            return;
        }
    }
}
