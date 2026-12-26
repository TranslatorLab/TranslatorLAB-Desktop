namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator
{
    // Declarations are evidence. A capitalized word or an arbitrary database
    // field called "name" is not sufficient to turn it into a speaker.
    private readonly HashSet<string> _speakerWords = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,CatalogEntry> _speakerLabels = new(StringComparer.OrdinalIgnoreCase);
    // Accessed under _chapterGate. Never retry a rejected optional name on every
    // refill of a long route. A new language layer gets its own attempt.
    private readonly HashSet<string> _speakerAttempts = new(StringComparer.OrdinalIgnoreCase);
    private string? _speakerAttemptLayer;

    private void IndexSpeakers(IReadOnlyList<CatalogEntry> entries, GameEngineKind engine)
    {
        _cache.TranslationPublished-=OnSpeakerPublished;
        _speakerStateDependents.Clear();
        _speakerUiAliases.Clear();
        _speakerUiStates.Clear();
        _speakerLabels.Clear();
        _speakerWords.Clear();
        _speakerAttempts.Clear();
        if (!CanReuseLocalRows) return;
        // A runtime capture of a display-only label still is not a character
        // declaration. An explicit declaration below may override this hint.
        var displayOnly = engine == GameEngineKind.RenPy
            ? entries.Where(e => e.Kind == "name" && e.Context == "character-display")
                .Select(e => TextIdentity.Canonicalize(e.Text)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        foreach (var e in entries)
        {
            if (!CatalogSpeaker.IsSpeaker(e)) continue;
            bool declared = engine switch
            {
                // The bridge records the actual say label as kind=name. A
                // matching UI button or an arbitrary name field is not proof.
                GameEngineKind.RenPy => e.Context == "character"
                    || string.Equals(e.Source,"LiveTranslatorData/runtime-misses.tsv",StringComparison.OrdinalIgnoreCase)
                        && !displayOnly!.Contains(TextIdentity.Canonicalize(e.Text))
                        && (e.Context == "renpy-speaker" || System.Text.RegularExpressions.Regex.IsMatch(
                            e.Context ?? "", @"\.rpyc?(?::[1-9][0-9]*)?\z",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)),
                GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz =>
                    e.Context is "event:show-text" or "event:change-name" or "event:change-nickname"
                    || string.Equals(Path.GetFileName(e.Source),"Actors.json",StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
            if (!declared) continue;
            var text = TextIdentity.Canonicalize(e.Text);
            if (!TranslationCache.SimpleLabel(text) || !_speakerLabels.TryAdd(text,e with { Text=text })) continue;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text,@"[A-Za-z]+"))
                _speakerWords.Add(m.Value);
        }
        if (engine==GameEngineKind.RenPy) IndexSpeakerUi(entries);
    }

    private bool MentionsSpeaker(string text) => _speakerWords.Count != 0 &&
        System.Text.RegularExpressions.Regex.Matches(text,@"[A-Za-z]+").Any(m=>_speakerWords.Contains(m.Value));

    // All verified name rows share the name-box cache, including dynamic
    // display labels. Only IndexSpeakers can admit a term into story prose.
    private static string SpeakerBatchKey(CatalogEntry entry)
    {
        var text = TextIdentity.Canonicalize(entry.Text);
        return TranslationCache.SimpleLabel(text) ? text.ToUpperInvariant() : text;
    }

    private async Task PrepareSpeakersAsync((CatalogEntry Entry,GameTranslationContext Context)[] rows,
        bool live, Action<int,IReadOnlyList<CatalogEntry>?> finished, CancellationToken token,
        Func<bool>? yieldAdmission = null, int batchSize = 24)
    {
        var aliases = rows.GroupBy(x => SpeakerBatchKey(x.Entry),StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(),StringComparer.Ordinal);
        var separate = new List<(CatalogEntry Entry,GameTranslationContext Context)>();
        var initialLayer = NativeIdentityContext("name");
        // Wait for the independent owner even when its batch finishes last.
        var states = new Dictionary<string,SpeakerNamePolicy.State>(StringComparer.Ordinal);
        if (SpeakerNamePolicy.ChineseTarget(_settings.SourceLanguage, _settings.TargetLanguage))
        {
            foreach (var (key, group) in aliases)
            {
                var label=group[0].Entry.Text;
                if (SpeakerNamePolicy.ParseState(label,_settings.TargetLanguage) is not {} state) continue;
                if (SpeakerNamePolicy.ThoughtOwner(label)==null && !_speakerUiStates.Contains(label)) continue;
                if (aliases.ContainsKey(state.Owner.ToUpperInvariant()) || ChapterHit("name",initialLayer,state.Owner,out _))
                    states.Add(key,state);
            }
        }
        var jobs = aliases.Where(pair => !states.ContainsKey(pair.Key))
            .Select(pair => pair.Value[0]).Chunk(batchSize).Select(g => new GroupJob(-1,g));
        await RunGroupsAsync(jobs,live,(number,items) =>
        {
            var expanded = new List<CatalogEntry>();
            var layer=NativeIdentityContext("name");
            foreach (var e in items!)
            foreach (var row in aliases[SpeakerBatchKey(e)])
            {
                var entry = row.Entry;
                // Normal cache lookup materializes unambiguous spelling aliases.
                if (!ChapterHit("name",layer,entry.Text,out _))
                {
                    // A non-simple result or conflicting existing edits cannot
                    // seed an alias. Submit only the unserved spelling once.
                    if (entry.Text != e.Text && ChapterHit("name",layer,e.Text,out _))
                    {
                        separate.Add(row);
                        continue;
                    }
                    MarkUnresolvedGroupRow(entry, layer);
                    var text = TextIdentity.Canonicalize(entry.Text);
                    if (live && _speakerLabels.ContainsKey(text)) SpeakerAttempts(layer).Add(text);
                }
                expanded.Add(entry);
            }
            finished(-1,expanded);
        },token,yieldAdmission:yieldAdmission).ConfigureAwait(false);
        if (states.Count > 0 && initialLayer == NativeIdentityContext("name") && yieldAdmission?.Invoke()!=true)
        {
            var resolved = new List<CatalogEntry>();
            var changed = false;
            lock (_focusScheduleGate)
            {
                if (initialLayer != NativeIdentityContext("name")) return;
                foreach (var (key, state) in states)
                foreach (var row in aliases[key])
                {
                    token.ThrowIfCancellationRequested();
                    var entry = row.Entry;
                    if (ComposeSpeakerState(initialLayer,state) is {} value)
                    {
                        var result = _cache.Publish(_settings.SourceLanguage,_settings.TargetLanguage,
                            "name",initialLayer,entry.Text,value,TranslationResultQuality.MachineDraft,true);
                        if (result.TextChanged)
                        {
                            changed = true;
                            Interlocked.Increment(ref _translated);
                        }
                    }
                    if (ChapterHit("name",initialLayer,entry.Text,out _)) resolved.Add(entry);
                    else separate.Add(row);
                }
            }
            if (changed) ScheduleCacheSave();
            if (resolved.Count > 0) finished(-1,resolved);
        }
        if (separate.Count > 0 && initialLayer == NativeIdentityContext("name"))
            await RunGroupsAsync(separate.Chunk(24).Select(batch => new GroupJob(-1,batch)),
                live, finished, token).ConfigureAwait(false);
    }

    private HashSet<string> SpeakerAttempts(string layer)
    {
        if (_speakerAttemptLayer != layer)
        {
            _speakerAttempts.Clear();
            _speakerAttemptLayer=layer;
        }
        return _speakerAttempts;
    }

    // Direct play has no UI inventory. Anchored continuation can also omit the
    // file declaring a speaker. Only inspect missing prose in the admitted jobs.
    private List<CatalogEntry> MissingSpeakers(IEnumerable<int> chapters,string layer,CancellationToken token)
    {
        var wanted=new List<CatalogEntry>();
        var tried=SpeakerAttempts(layer);
        if (tried.Count==_speakerLabels.Count) return wanted;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var number in chapters)
        {
            token.ThrowIfCancellationRequested();
            if (number<0 || _failedChapters.TryGetValue((number,layer),out var until) && Environment.TickCount64<until)
                continue;
            var prose=new List<TranslationRequestItem>();
            foreach (var entry in _chapters[number])
            {
                token.ThrowIfCancellationRequested();
                if (entry.Kind is "dialogue" or "menu" && MentionsSpeaker(entry.Text) && MissingLine(entry,layer))
                    prose.Add(new TranslationRequestItem("",entry.Kind,SpeakerLookupText(entry.Text)));
            }
            // The existing terminology parser already handles word boundaries,
            // ambiguous words and interpolation. Keep its exact candidate rules.
            GameNameTerminology.ResolveWithLookup(_settings,prose,s =>
            {
                if (wanted.Count<GameNameTerminology.MaximumQueries && _speakerLabels.TryGetValue(s,out var declaration)
                    && seen.Add(s) && !tried.Contains(s) && !ChapterHit("name",layer,declaration.Text,out _))
                    wanted.Add(declaration);
                return null;
            });
            if (wanted.Count==GameNameTerminology.MaximumQueries) break;
        }
        return wanted;
    }

    // Both callers already own the chapter writer. Do not re-enter RunGroupsAsync
    // or wait for a live request whose own chapter is waiting for this writer.
    private async Task WarmLiveSpeakersAsync(IEnumerable<int> chapters,string layer,CancellationToken token)
    {
        if (_speakerLabels.Count==0 || !CanGroupLocalWork || layer!=NativeIdentityContext("name")) return;
        var names=MissingSpeakers(chapters,layer,token);
        if (names.Count==0) return;
        try
        {
            var prepared=names.Chunk(24).Select(batch=>PrepareGroupJob(new GroupJob(-1,
                batch.Select(e=>(e,new GameTranslationContext(Kind:"name"))).ToArray()),null,layer))
                .Where(job=>job.Bytes>0).ToArray();
            if (prepared.Length>0)
            {
                var inputs=prepared.Select(job=>job.Input).ToArray();
                void Complete(int index,IReadOnlyList<string>? result,string? error)
                {
                    if (result==null || token.IsCancellationRequested || layer!=NativeIdentityContext("name")) return;
                    try { PublishGroupResult(prepared[index],result,layer,token); }
                    catch (InvalidDataException) { /* Invalid names cannot seed the story. */ }
                }
                token.ThrowIfCancellationRequested();
                if (_submitRolling!=null)
                    await _submitRolling(inputs,_settings,Complete,token,true,null,_=>null).ConfigureAwait(false);
                else await _submitGroup!(inputs,_settings,Complete,token,true,null).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or
            TranslationProviderException { IsConfigurationError:false, IsTransient:false })
        {
            // No story has been admitted to the worker yet. Keep the original
            // words in the chapter instead of resubmitting a rejected UI batch.
            StatusChanged?.Invoke("本地角色名预译未完成，继续翻译正文。"+ex.Message);
        }
        token.ThrowIfCancellationRequested();
        if (layer==NativeIdentityContext("name"))
            foreach (var entry in names)
                if (!ChapterHit("name",layer,entry.Text,out _))
                {
                    MarkUnresolvedGroupRow(entry, layer);
                    SpeakerAttempts(layer).Add(entry.Text);
                }
    }

    private string SpeakerLookupText(string text) => _cache.UsesRenPySyntax && text.IndexOfAny(['\'', '’'])>=0
        ? System.Text.RegularExpressions.Regex.Replace(text,@"(?<=[A-Za-z])['’]s\b","") : text;

    private Dictionary<string,string>? ResolveChapterSpeakers(IReadOnlyList<CatalogEntry> chapter)
    {
        if (_speakerLabels.Count == 0) return null;
        var layer = NativeIdentityContext("name");
        var names = GameNameTerminology.ResolveWithLookup(_settings,
            chapter.Select(e => new TranslationRequestItem("",e.Kind,SpeakerLookupText(e.Text))).ToArray(),
            s => _speakerLabels.ContainsKey(s)
                ? _cache.UniformName(_settings.SourceLanguage,_settings.TargetLanguage,layer,s) : null);
        var eligible = names.Where(n => n.Target.Length <= Math.Min(32,n.Source.Length*2)
                && n.Target.All(c => c is >= '\u3400' and <= '\u9fff' or '·' or '・'))
            .ToDictionary(n=>n.Source,n=>n.Target,StringComparer.Ordinal);
        return eligible.Count == 0 ? null : eligible;
    }

    private void CheckChapterSpeakers(ChapterLine[] lines)
    {
        var seen = new HashSet<GameNameTerm>();
        foreach (var line in lines)
        {
            if (line.Names == null) continue;
            foreach (var name in line.Names)
                if (seen.Add(name) && _cache.UniformName(_settings.SourceLanguage,_settings.TargetLanguage,
                    NativeIdentityContext("name"),name.Source)?.Text != name.Target)
                    throw new InvalidDataException("角色译名已变化，整章未写入。");
        }
    }
}
