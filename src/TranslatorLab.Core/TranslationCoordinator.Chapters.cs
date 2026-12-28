using System.Text;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator
{
    internal delegate Task<IReadOnlyList<string>> ChapterSubmit(
        IReadOnlyList<string> texts, string terms, AppSettings settings, Action<int> progress, CancellationToken token);

    private readonly SemaphoreSlim _chapterGate = new(1, 1);
    private readonly Dictionary<(string Kind, string Text), List<int>> _byStoryText = new();
    private readonly Dictionary<(string File, string Node, string Kind, string Text), int> _byStoryLocation = new();
    private readonly Dictionary<(int Number, string Layer), long> _failedChapters = new();

    internal async Task ResetSharedRetryCooldownsAsync(string layer, CancellationToken token)
    {
        await _chapterGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (layer != NativeIdentityContext("dialogue")) return;
            foreach (var key in _failedChapters.Keys.Where(k => k.Layer == layer).ToArray())
                _failedChapters.Remove(key);
        }
        finally { _chapterGate.Release(); }
    }

    private sealed record BackgroundChapter(int Number, CancellationTokenSource Cancellation);
    private BackgroundChapter? _runningChapter;
    private long _lastChapterFinished;
    internal bool HasStoryChapters => _chapters.Count > 0;
    private IReadOnlyList<IReadOnlyList<CatalogEntry>> _chapters = [];
    private string _chapterDirectory = "";
    private ChapterSubmit? _submitChapter;
    private OfflineTranslationProvider? _localChapter;
    private readonly object _chapterRouteGate = new();
    private CancellationTokenSource? _routeCancellation;
    private Task _chapterRoute = Task.CompletedTask;
    private int _currentChapter = -1;
    private int _routeFrontier = -1;

    internal void AttachChapters(IReadOnlyList<CatalogEntry> entries, string directory, GameEngineKind engine,
        ChapterSubmit? submit = null, GroupSubmit? submitGroup = null, RollingSubmit? rolling = null,
        CatalogSourceBatchIndex? catalogIndex = null, CancellationToken catalogToken = default,
        StoryChapterIndex? storyIndex = null)
    {
        _cache.IndexRpgDisplays(entries, engine, _settings.SourceLanguage, _settings.TargetLanguage, catalogToken);
        IndexRuntimeUiTemplates(entries,engine,catalogToken);
        var provider = _provider is ResilientTranslationProvider wrapped ? wrapped.Inner : _provider;
        _localChapter = submit == null ? provider as OfflineTranslationProvider : null;
        _submitChapter = submit ?? (provider switch
        {
            OfflineTranslationProvider local => (ChapterSubmit)local.TranslateChapterAsync,
            ApiTranslationProvider api => api.TranslateChapterAsync,
            _ => null
        });
        if (_submitChapter is null)
        {
            IndexTranslationGroups(entries, catalogIndex ?? new CatalogSourceBatchIndex(entries), catalogToken);
            return;
        }
        _submitGroup = submitGroup;
        _submitRolling = rolling;
        if (_localChapter != null && submitGroup == null && rolling == null)
            _submitRolling = _localChapter.TranslateRollingAsync;
        _slotSources.Clear();
        IndexSpeakers(entries,engine);
        _chapterDirectory = directory;
        catalogToken.ThrowIfCancellationRequested();
        _chapters = (storyIndex ?? new StoryChapterIndex(entries, engine)).Chapters;
        IndexChoiceHistory(catalogToken);
        IndexNameLinks(entries,catalogToken);
        int capacity = CatalogCachePlan.Current.Capacity(_chapters.Sum(static rows => rows.Count), 256);
        _byStoryLocation.EnsureCapacity(capacity);
        _byStoryText.EnsureCapacity(capacity);
        for (int n = 0; n < _chapters.Count; n++)
        {
            catalogToken.ThrowIfCancellationRequested();
            foreach (var e in _chapters[n])
            {
                var text = TextIdentity.Canonicalize(e.Text);
                _byStoryLocation.TryAdd((e.Source, e.Node, e.Kind, text), n);
                IndexChapterSlots(e,text);
                if (!_byStoryText.TryGetValue((e.Kind, text), out var hits))
                    _byStoryText[(e.Kind, text)] = hits = new List<int>(1);
                if (hits.Count == 0 || hits[^1] != n) hits.Add(n);
            }
        }
        IndexTranslationGroups(entries, catalogIndex ?? new CatalogSourceBatchIndex(entries), catalogToken);
    }

    internal int ChapterNumber(CatalogEntry entry) =>
        _byStoryLocation.TryGetValue((entry.Source, entry.Node, entry.Kind, TextIdentity.Canonicalize(entry.Text)), out var n) ? n : -1;

    private int FindChapter(string source, string node, string kind, string text)
    {
        if (!_byStoryText.TryGetValue((kind, text), out var hits)) return -1;
        foreach (var prefix in new[] { "runtime-template:", "focused-catalog:" })
            if (node.StartsWith(prefix, StringComparison.Ordinal)) node = node[prefix.Length..];
        if (_byStoryLocation.TryGetValue((source, node, kind, text), out var exact)) return exact;
        if (kind != "dialogue" && _currentChapter < 0) return -1;
        if (hits.Count == 1) return hits[0];
        var current = Volatile.Read(ref _currentChapter);
        if (current >= 0 && hits.BinarySearch(current) >= 0) return current;
        // A repeated short line alone cannot identify the player's branch.
        return -1;
    }

    internal int AnchorChapter(CatalogSourceAnchor? anchor) =>
        anchor is not null && (uint)anchor.Ordinal < (uint)anchor.Batch.Entries.Count
            ? ChapterNumber(anchor.Batch.Entries[anchor.Ordinal]) : -1;

    // The screen may already be translated and therefore never create a cache
    // miss. Follow the resolved script position independently of visible waiters.
    internal void FollowChapter(int chapter)
    {
        lock (_chapterRouteGate)
        {
            if (_shutdown.IsCancellationRequested || chapter == _currentChapter &&
                (chapter < 0 || _routeCancellation != null || _routeFrontier == _chapters.Count)) return;
            var previousNumber = _currentChapter;
            Volatile.Write(ref _currentChapter, chapter);
            if (_routeCancellation is not null && TryFocusActiveChapter(chapter, _routeCancellation.Token)) return;
            // Mixed prefetch can have an unsent chapter below the highest
            // admitted one. It must still preempt if the player jumps there.
            if (chapter >= 0 && previousNumber >= 0 && chapter > previousNumber
                && chapter <= Volatile.Read(ref _routeFrontier) && _routeCancellation is not null
                && (!CanGroupLocalWork || !_chapters[chapter].Any(e => MissingLine(e, NativeIdentityContext("dialogue")))))
                return;
            _routeCancellation?.Cancel();
            _routeCancellation = null;
            if (chapter < 0) return;
            var previous = _chapterRoute;
            var cts = _routeCancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            Volatile.Write(ref _routeFrontier, chapter);
            _chapterRoute = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    if (CanGroupLocalWork)
                    {
                        await RunCatalogGroupsAsync(Enumerable.Range(chapter, _chapters.Count - chapter), [], true,
                            (_, _) => { }, cts.Token).ConfigureAwait(false);
                    }
                    else for (int i = chapter; i < _chapters.Count; i++)
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        Volatile.Write(ref _routeFrontier, i);
                        if (!await EnsureChapterAsync(i, cts.Token).ConfigureAwait(false)) return;
                    }
                    lock (_chapterRouteGate)
                        if (ReferenceEquals(_routeCancellation, cts) && !cts.IsCancellationRequested)
                            Volatile.Write(ref _routeFrontier, _chapters.Count);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                catch (Exception ex) { StatusChanged?.Invoke("章节预翻译已停止。" + ex.Message); }
                finally
                {
                    lock (_chapterRouteGate)
                        if (ReferenceEquals(_routeCancellation, cts)) _routeCancellation = null;
                    cts.Dispose();
                }
            });
        }
    }

    private Task DrainChapterRoute()
    {
        lock (_chapterRouteGate) return _manualRetry == null ? _chapterRoute : Task.WhenAll(_chapterRoute, _manualRetry.Task);
    }

    private sealed record ChapterLine(CatalogEntry Entry, string Source, ProtectedText Protected,
        string Masked, List<(string Id, string Token)> Markers, List<GameNameTerm>? Names,
        (string Open, string Close)? WholeStyle, bool NumberedLabel = false);

    private static readonly Regex ChapterTag = new(@"\[V[0-9]{3,7}\]", RegexOptions.CultureInvariant);

    // HY can read the two markers around a whole sentence as two speakers.
    // Keep the original protected slots locally. The source, cache identity
    // and chapter template still include the exact original markup.
    private static (string Open, string Close)? WholeDialogueStyle(ProtectedText p, string source)
    {
        if (p.RpgMakerSyntax && !p.RpgNarration && RpgMakerTextSyntax.TryAsideFragment(source, out var opening))
        {
            if (!opening && p.Tokens.Count == 0 && p.Text.EndsWith(']'))
                return ("", RpgMakerTextSyntax.ShortAsideTail(source) ? "...]" : "]");
            if (opening && p.Tokens.Count == 1 && p.Tokens.First().Value == @"\.")
            {
                string left = p.Tokens.First().Key + "[";
                if (p.Text.StartsWith(left, StringComparison.Ordinal)) return (left, "");
            }
        }
        if (p.Tokens.Count != 2) return null;
        var open = p.Tokens.First();
        var close = p.Tokens.Last();
        if (!p.Text.StartsWith(open.Key, StringComparison.Ordinal)
            || !p.Text.EndsWith(close.Key, StringComparison.Ordinal)) return null;
        // Literal dialogue frames are not two extra speakers. The RPG
        // protector revalidates the complete body after restoring the frame.
        if (p.RpgMakerSyntax && p.RpgNarration && (open.Value == "<" && close.Value.StartsWith('>')
            || open.Value is @"\.[" or @"\[" && (p.Text.AsSpan(open.Key.Length).StartsWith("..", StringComparison.Ordinal)
                || RpgMakerTextSyntax.TryPausedAside(source, out _, out _))))
            return (open.Key, close.Key);
        // Some scripts spell the closing letter in uppercase. Keep both
        // original tokens, including their case, outside the model request.
        if (!p.RenPySyntax || p.RpgMakerSyntax
            || (open.Value, close.Value) is not (("{i}", "{/i}" or "{/I}")
                or ("{b}", "{/b}" or "{/B}") or ("{u}", "{/u}" or "{/U}"))) return null;
        var body = p.Text.AsSpan(open.Key.Length, p.Text.Length - open.Key.Length - close.Key.Length);
        if (body.IndexOfAny("[]{}<>\\%\u2028\u2029") >= 0 || body.Contains("__RPT_", StringComparison.Ordinal))
            return null;
        bool english = false;
        foreach (char c in body)
        {
            if (char.IsAsciiLetter(c)) english = true;
            else if (char.IsLetter(c) || char.IsControl(c)) return null;
        }
        return english ? (open.Key, close.Key) : null;
    }

    private const string RpgPauseMark = @"(?:[♡♥❤][\uFE0E\uFE0F]?)+";
    private static readonly Regex RpgPauseRun = new(RpgPauseMark,RegexOptions.CultureInvariant);

    // Short voices with many uncoloured pauses can swallow adjacent prose.
    // Use the local chapter's ordered slots, never change an older cache key
    // or treat a single heart in a message as a mandatory control code.
    internal static bool HasRpgPauseMarks(ProtectedText p) =>
        p.RpgMakerSyntax && p.Tokens.Count==0 && p.Text.Length is >=8 and <=240
        && (p.Text.Contains("...",StringComparison.Ordinal) || p.Text.Contains('…'))
        && p.Text.AsSpan().IndexOfAny('♡','♥','❤')>=0 && p.Text.Any(char.IsAsciiLetter)
        && p.Text.All(c=>char.IsAsciiLetter(c) || " .,!?'’~…-♡♥❤\uFE0E\uFE0F".Contains(c))
        && RpgPauseRun.Matches(p.Text) is { Count: >= 2 and <= 12 } marks
        && marks.All(m=>m.Index>0 && ".!?…~".Contains(p.Text[m.Index-1]));

    private ChapterLine[] MaskChapter(IReadOnlyList<CatalogEntry> chapter, bool story = true)
    {
        int serial = 0;
        bool localStory = story && CanReuseLocalRows && NativeSourceLanguageHint is "" or "en";
        var plainSeries = localStory && _cache.UsesRpgMakerTextSyntax ? PlainRpgSeries(chapter) : null;
        var terms = story ? ResolveChapterSpeakers(chapter) : ChoiceNameTerms(chapter);
        var namePattern = terms == null ? null : string.Join("|",terms.Keys.OrderByDescending(x=>x.Length).Select(Regex.Escape));
        return chapter.Select(e =>
        {
            var source = TextIdentity.Canonicalize(e.Text);
            var p = RenPyTextProtector.Protect(source, _cache.UsesRpgMakerTextSyntax, renPySyntax: _cache.UsesRenPySyntax);
            if (localStory && e.Kind == "dialogue" && NumberedRpgLabel(e, source, p, plainSeries, ref serial) is { } label)
                return label;
            var tags = new List<(string Id, string Token)>();
            // RPG Maker can split bracketed narration across message commands.
            // Escape only the literal delimiters left by the syntax protector.
            var pattern = Regex.Escape(p.PlaceholderPrefix) + @"[0-9]+__|\r\n?|\n";
            if (p.RpgMakerSyntax)
            {
                pattern += @"|[\[\]{}]";
                if (!story && e.Kind=="ui") pattern += @"|\t+";
            }
            if (localStory && e.Kind=="dialogue" && HasRpgPauseMarks(p))
                pattern += "|"+RpgPauseMark;
            List<GameNameTerm>? names = null;
            // Some authored screens close an existing style with /color}
            // instead of {/color}. Preserve that literal suffix byte-for-byte.
            // Never invent the opening brace or send the fragment to HY.
            if (!story && p.RenPySyntax && e.Kind=="ui" && p.Text.Contains("/color}",StringComparison.Ordinal)
                && p.Tokens.Values.Any(token=>token.StartsWith("{color=",StringComparison.Ordinal)))
                pattern += @"|/color\}";
            if (namePattern != null && (story ? e.Kind is "dialogue" or "menu" : CatalogChoice.IsChoice(e)))
            {
                // Placeholder underscores are delimiters, not part of a name.
                var control = Regex.Escape(p.PlaceholderPrefix) + @"[0-9]+__";
                var possessive = p.RenPySyntax || !story && e.Kind=="menu" ? @"|(?=['’]s\b)" : "";
                pattern += @"|(?:(?<![\w'’-])|(?<=" + control + "))(?:" + namePattern +
                    @")(?:(?![\w'’-])|(?=" + control + ")" + possessive + ")";
            }
            var style = localStory && e.Kind == "dialogue" ? WholeDialogueStyle(p, source) : null;
            var body = style is { } pair ? p.Text[pair.Open.Length..^pair.Close.Length] : p.Text;
            var masked = Regex.Replace(body, pattern, m =>
            {
                var id = FormattableString.Invariant($"[V{++serial:D3}]");
                if (terms != null && terms.TryGetValue(m.Value,out var display))
                {
                    tags.Add((id,display));
                    (names ??= []).Add(new GameNameTerm(m.Value,display));
                }
                else tags.Add((id, m.Value));
                return id;
            });
            return new ChapterLine(e, source, p, masked, tags, names, style);
        }).ToArray();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern int LCMapStringEx(string locale, uint flags, string input, int inputLength,
        [System.Runtime.InteropServices.Out] char[] output, int outputLength,
        IntPtr version, IntPtr reserved, IntPtr sortHandle);

    private static string SimplifyDraft(string value)
    {
        // Windows LCMAP_SIMPLIFIED_CHINESE is available independently of
        // installed language packs. If no mapping is available, keep the draft.
        var buffer = new char[value.Length];
        int length = LCMapStringEx("zh-CN", 0x02000000, value, value.Length, buffer, buffer.Length,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return length == value.Length && !value.AsSpan().SequenceEqual(buffer)
            ? new string(buffer) : value;
    }

    private string RestoreChapterLine(ChapterLine row, string value, int line)
    {
        var pos = 0;
        InvalidDataException BadLine() => new($"第 {line} 行译文或控制符未通过校验，整章未写入。");
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['\r','\n']) >= 0) throw BadLine();
        if (row.Protected.RpgMakerSyntax && ChapterTag.Replace(value, string.Empty).IndexOfAny(['[', ']', '{', '}']) >= 0)
            throw BadLine();
        // HY can change script partway through a long chapter. Convert only
        // new, local zh-CN output, while names and engine syntax are masked.
        // Known rows, cache hits, manual edits and API translations bypass this.
        if (CanReuseLocalRows && _settings.TargetLanguage == "zh-CN" && OperatingSystem.IsWindows())
        {
            value = SimplifyDraft(value);
        }
        if (row.Protected.RpgMakerSyntax && value.AsSpan().IndexOfAny('♡','♥','❤') >= 0
            && HasRpgPauseMarks(row.Protected) && row.Markers.Any(m => RpgPauseRun.IsMatch(m.Token)))
            throw BadLine();
        var unmasked = ChapterTag.Replace(value, match =>
        {
            if (pos >= row.Markers.Count || row.Markers[pos].Id != match.Value) throw BadLine();
            return row.Markers[pos++].Token;
        });
        if (pos != row.Markers.Count) throw BadLine();
        if (row.NumberedLabel && !(row.WholeStyle == null ? ValidRpgQuestionBody(row, value)
            : ValidRpgLabelBody(row.Masked, unmasked))) throw BadLine();
        if (row.WholeStyle is { } pair)
        {
            // Only the prevalidated name substitutions belong inside this pair.
            if (unmasked.AsSpan().IndexOfAny("[]{}<>\\\u2028\u2029") >= 0 || unmasked.Any(char.IsControl)
                || RenPyTextProtector.Protect(unmasked, renPySyntax:true).Tokens.Count != 0) throw BadLine();
            unmasked = pair.Open + unmasked + pair.Close;
        }
        var text = RenPyTextProtector.Restore(unmasked, row.Protected) ?? throw BadLine();
        if (_settings.SourceLanguage is "en" or "auto")
        {
            if (row.Protected.RenPySyntax && row.Entry.Kind=="dialogue" && CanReuseLocalRows)
            {
                text = ChapterQuality.ReviewSpeaker(row.Source, text, _settings.TargetLanguage);
                if (!row.Protected.RpgMakerSyntax && row.Protected.Tokens.Count == 0
                    && row.Markers.Count == 0 && NativeSourceLanguageHint is "" or "en")
                    text = RenPyChapterParentheses.Review(row.Source, text);
            }
            text = ChapterQuality.Review(row.Source, text, _settings.TargetLanguage);
        }
        if (string.IsNullOrWhiteSpace(text)
            || TargetLanguageValidation.HasUnexpectedKoreanText(row.Source, text, _settings.TargetLanguage, row.Entry.Kind)
            || _cache.UsesRpgMakerTextSyntax && RpgMakerTextSyntax.HasUntranslatedVisibleText(row.Source, text, _settings.TargetLanguage, row.Entry.Kind, _settings.SourceLanguage)
            || TranslationCache.HasDefiniteDraftError(_settings.SourceLanguage, _settings.TargetLanguage, row.Entry.Kind, row.Source, text))
            throw BadLine();
        return text;
    }

    private bool NativeLine(string text) =>
        NativeTextPolicy.IsAlreadyChinese(text, _settings.TargetLanguage, _settings.SourceLanguage, NativeSourceLanguageHint);
    private bool ChapterHit(string kind, string layer, string source, out CachedTranslation cached) =>
        _cache.TryGetEntry(_settings.SourceLanguage, _settings.TargetLanguage, kind, layer, source, out cached)
        && cached.Quality >= ConfiguredResultQuality;

    private IReadOnlyList<int>? KnownLines(IReadOnlyList<CatalogEntry> chapter, string layer)
    {
        List<int>? known = null;
        for (int i = 0; i < chapter.Count; i++)
            if (!MissingLine(chapter[i], layer)) (known ??= []).Add(i);
        return known;
    }

    private string ChapterTerms(ChapterLine[] lines)
    {
        var records = lines.Select((row,i) => new TranslationRequestItem(i.ToString(), row.Entry.Kind, row.Masked)).ToArray();
        var terms = new StringBuilder();
        foreach (var term in GameNameTerminology.Resolve(_cache, _settings, records))
        {
            var pair = GameTranslationContext.Visible(term.Source, 80) + " = " + GameTranslationContext.Visible(term.Target, 80) + "; ";
            if (terms.Length + pair.Length <= 2048) terms.Append(pair);
        }
        return terms.ToString().TrimEnd();
    }

    // Live and offline producers share this single writer. Recheck the entire
    // chapter after admission, so concurrent callers and resumed runs cost no
    // second model turn. A partial hit still contributes every line as context.
    internal async Task<bool> EnsureChapterAsync(int number, CancellationToken token, bool live = false,
        Action<OfflineChapterFailure>? chapterFailed = null)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _activeGroup) is { } active)
            {
                // A rolling session can own the writer for the entire game.
                // Subscribe before lookup so even a fast refill is observed.
                var changed = active.Changed;
                if (active.Chapters.TryGetValue(number, out var waiter))
                {
                    try { return await waiter.Task.WaitAsync(token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                }
                else if (live || _submitRolling != null)
                {
                    // A slot may already have been recycled between the cache
                    // miss and this waiter being scheduled.
                    var layer = NativeIdentityContext("dialogue");
                    if (!_chapters[number].Any(e => MissingLine(e, layer))) return true;
                    if (!live)
                    {
                        await changed.WaitAsync(token).ConfigureAwait(false);
                        continue;
                    }
                    active.Interrupt();
                }
            }
            if (live && Volatile.Read(ref _runningChapter) is { } other && other.Number != number)
            {
                try { other.Cancellation.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            // A group may acquire the writer before publishing its chapter map.
            // Recheck during admission so the visible waiter can join its slot.
            if (_submitRolling != null || live && CanGroupLocalWork)
            {
                if (!await _chapterGate.WaitAsync(25, token).ConfigureAwait(false)) continue;
            }
            else await _chapterGate.WaitAsync(token).ConfigureAwait(false);
            using var slice = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                if (!live) Volatile.Write(ref _runningChapter, new BackgroundChapter(number, slice));
                return await SubmitChapterAsync(number, slice.Token, chapterFailed).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (slice.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // A different visible chapter preempted this speculative turn.
                // Release the writer and yield to it before checking the cache again.
            }
            finally
            {
                Volatile.Write(ref _runningChapter, null);
                _chapterGate.Release();
            }
            await Task.Delay(150, token).ConfigureAwait(false);
        }
    }

    private async Task<bool> SubmitChapterAsync(int number, CancellationToken token,
        Action<OfflineChapterFailure>? chapterFailed, string? retryLayer = null)
    {
        var layer = NativeIdentityContext("dialogue");
        if (retryLayer != null && layer != retryLayer) return false;
        var began = false;
        var terminal = false;
        try
        {
            var chapter = _chapters[number];
            EnsureGroupChapters(layer, token);
            if (_failedChapters.TryGetValue((number, layer), out var retryAt) && Environment.TickCount64 < retryAt)
            {
                chapterFailed?.Invoke(new(number, chapter.Count, "COOLDOWN"));
                return false;
            }
            _failedChapters.Remove((number, layer));
            var known = KnownLines(chapter, layer);
            if (known?.Count == chapter.Count) return true;
            token.ThrowIfCancellationRequested();
            // Give the completed ring a paint frame before the next resets it.
            var delay = CanGroupLocalWork ? 0 : 250 - (Environment.TickCount64 - _lastChapterFinished);
            if (delay > 0) await Task.Delay((int)delay, token).ConfigureAwait(false);
            // A manual retry may use accepted speaker terms but must never
            // submit extra jobs or translate anything outside the selected chapter.
            if (retryLayer == null && _speakerLabels.Count!=0 && CanGroupLocalWork)
            {
                await WarmLiveSpeakersAsync([number],layer,token).ConfigureAwait(false);
                if (layer!=NativeIdentityContext("dialogue")) return false;
            }
            var lines = MaskChapter(chapter);
            var total = lines.Length;
            began = true;
            _progress.BeginChapter(layer, number, focused:retryLayer != null || Volatile.Read(ref _runningChapter) is null);
            ChapterProgress.Write(_chapterDirectory, 0, total);
            StatusChanged?.Invoke($"正在整章翻译第 {number + 1}/{_chapters.Count} 章，共 {total} 行。");
            int observed = 0;
            void Progress(int done)
            {
                if (!token.IsCancellationRequested && done >= 0 && done <= total)
                {
                    if (retryLayer != null && done > observed)
                    {
                        observed = done;
                        Interlocked.Increment(ref _offlineGenerationVersion);
                    }
                    _progress.ChapterWatermark(layer, number, done);
                    if (done < total) ChapterProgress.Write(_chapterDirectory, done, total);
                }
            }
            var texts = lines.Select(l => l.Masked).ToArray();
            var reuse = ReuseChapterRows(lines,known,layer);
            var result = reuse?.Context.Count == total ? texts : _localChapter != null
                ? await _localChapter.TranslateChapterAsync(texts, "", _settings, Progress, token, reuse?.Context ?? known).ConfigureAwait(false)
                : await _submitChapter!(texts, CanGroupLocalWork ? "" : ChapterTerms(lines),
                    _settings, Progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result.Count == total) _progress.ChapterWatermark(layer, number, total);
            CommitChapter(lines, result, layer, token, known, reuse);
            terminal = true;
            _lastChapterFinished = Environment.TickCount64;
            ChapterProgress.Write(_chapterDirectory, total, total);
            began = false;
            StatusChanged?.Invoke($"第 {number + 1}/{_chapters.Count} 章翻译完成，共 {total} 行。");
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or TranslationProviderException)
        {
            token.ThrowIfCancellationRequested();
            terminal = true;
            _failedChapters[(number, layer)] = ex is TranslationProviderException { IsTransient: true }
                ? Environment.TickCount64 + 10000 : long.MaxValue;
            chapterFailed?.Invoke(new(number, _chapters[number].Count,
                (ex as TranslationProviderException)?.ErrorCode ?? "CHAPTER_OUTPUT_REJECTED"));
            StatusChanged?.Invoke($"第 {number + 1} 章未完成，保留原文。{ex.Message}");
            return false;
        }
        finally
        {
            if (began || terminal) _progress.EndChapter(layer, number, cancelled:!terminal);
            if (began) ChapterProgress.Clear(_chapterDirectory);
        }
    }

    private void CommitChapter(ChapterLine[] lines, IReadOnlyList<string> result, string layer, CancellationToken token,
        IReadOnlyList<int>? known, ChapterReuse? reuse)
    {
        var total = lines.Length;
        if (result.Count != total) throw new InvalidDataException("行数不符，整章未写入。");
        var restored = new string?[total];
        int nextKnown = 0;
        for (int i = 0; i < total; i++)
        {
            // Context rows are returned as masked input. Older workers may
            // translate them, but neither form is a candidate for publication.
            if (known != null && nextKnown < known.Count && known[nextKnown] == i)
            {
                nextKnown++;
                continue;
            }
            var row = lines[i];
            var text = reuse != null && reuse.Links.TryGetValue(i,out var link)
                ? ResolveChapterLink(link,restored,row,i,result)
                : RestoreChapterLine(row, result[i], i + 1);
            if (!_cache.CanPublishChapterLine(_settings.SourceLanguage, _settings.TargetLanguage,
                    row.Entry.Kind, layer, row.Source, text))
                throw new InvalidDataException($"第 {i + 1} 行包含无效译文，整章未写入。");
            restored[i] = text;
        }
        if (_cache.UsesRenPySyntax && total >= 8 && ConfiguredResultQuality == TranslationResultQuality.MachineDraft
            && _settings.SourceLanguage is "auto" or "en" && _settings.TargetLanguage is "zh-CN" or "zh-TW"
            && NativeSourceLanguageHint is "" or "en"
            && TranslationCache.DashDialogueCluster(lines.Select((row,i)=>(row,i))
                .Where(x=>x.row.Entry.Kind=="dialogue" && x.row.Markers.Count==0
                    && x.row.WholeStyle==null && restored[x.i]!=null && reuse?.Links.ContainsKey(x.i)!=true)
                .Select(x=>(x.row.Source,restored[x.i]!))).Count>0)
            throw new InvalidDataException("同一章内多条不同的英文对白仅译成横线，整章未写入。");
        // Only newly restored event dialogue can vote. Existing rows may
        // supply original character spellings, never their cached translations.
        if (_cache.UsesRpgMakerTextSyntax && layer.Length == 0 && total >= 12
            && _settings.SourceLanguage is "en" or "auto" && _settings.TargetLanguage is "zh-CN" or "zh-TW"
            && NativeSourceLanguageHint is "" or "en"
            && RpgMakerAsideEcho.Detect(lines.Select((row,i)=>(row,i))
                .Where(x=>x.row.Entry.Kind=="dialogue" && x.row.Entry.Node.StartsWith('$'))
                .Select(x=>(x.row.Source,restored[x.i] ?? ""))).Count>0)
            throw new InvalidDataException("多条第三人称旁白出现相同的第一人称译文，整章未写入。");
        lock (_focusScheduleGate)
        lock (_cache.NameCommitGate)
        {
            token.ThrowIfCancellationRequested();
            if (layer != NativeIdentityContext("dialogue")) throw new InvalidDataException("当前游戏语言已切换。");
            CheckChapterReuse(reuse,layer);
            CheckChapterSpeakers(lines);
            if (known != null && known.Any(i => MissingLine(lines[i].Entry, layer)))
                throw new InvalidDataException("章节缓存已失效，整章未写入。");
            for (int i = 0; i < total; i++)
            {
                var row = lines[i];
                if (restored[i] is not { } text || NativeLine(row.Source)) continue;
                var published = _cache.Publish(_settings.SourceLanguage, _settings.TargetLanguage, row.Entry.Kind,
                    layer, row.Source, text, TranslationResultQuality.MachineDraft, replaceEqualQuality: false);
                if (published.TextChanged) Interlocked.Increment(ref _translated);
            }
        }
        ScheduleCacheSave();
        if (lines.Any(row => MissingLine(row.Entry, layer))) throw new InvalidDataException("部分译文未达到缓存要求。");
    }

    private async Task<IReadOnlyDictionary<string, string>> TranslateWithRepairAsync(
        IReadOnlyList<ProtectedPendingItem> protectedItems, RequestPriority batchPriority, long focusGeneration,
        ActiveBatchAttempt batchAttempt, int laneNumber, long batchNumber, DateTimeOffset batchStartedAt,
        CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        var unstructured = new List<ProtectedPendingItem>();
        foreach (var group in protectedItems.GroupBy(v =>
            FindChapter(v.Item.BranchPath, v.Item.NodeId, v.Item.Kind, v.Item.SourceText)))
        {
            if (group.Key < 0)
            {
                unstructured.AddRange(group);
                continue;
            }
            var layer = NativeIdentityContext("dialogue");
            var success = await EnsureChapterAsync(group.Key, cancellationToken,
                group.Any(r => r.Item.Priority == RequestPriority.Live)).ConfigureAwait(false);
            lock (_focusScheduleGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (layer != NativeIdentityContext("dialogue")) continue;
                foreach (var request in group)
                {
                    var item = request.Item;
                    if (!CanDeliverAttempt(request, batchPriority, focusGeneration, batchAttempt)) continue;
                    if (!success || !ChapterHit(item.Kind, layer, item.SourceText, out var hit)) continue;
                    // Runtime identities can carry a speaker or scene in addition
                    // to the native language layer. Publish only the requested alias.
                    results[request.Id] = item.Context == layer ? hit.Text :
                        _cache.Publish(_settings.SourceLanguage, _settings.TargetLanguage, item.Kind, item.Context,
                            item.SourceText, hit.Text, hit.Quality, replaceEqualQuality:false).Translation;
                }
            }
            // A verified foreground chapter can be delivered while unrelated
            // UI or later chapters are still queued in this same live batch.
            if (CanGroupLocalWork && protectedItems.Count > group.Count() &&
                group.Any(r => r.Item.Priority == RequestPriority.Live && results.ContainsKey(r.Id)))
            {
                await _cache.SavePendingAsync(cancellationToken).ConfigureAwait(false);
                lock (_focusScheduleGate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (layer != NativeIdentityContext("dialogue")) continue;
                    foreach (var row in group)
                        if (row.Item.Priority == RequestPriority.Live && results.TryGetValue(row.Id, out var text)
                            && CanDeliverAttempt(row, batchPriority, focusGeneration, batchAttempt))
                            Complete(row.Key, row.Item, text);
                }
            }
        }
        if (unstructured.Count > 0)
        {
            var extra = await TranslateUnstructuredAsync(unstructured, batchPriority, focusGeneration, batchAttempt,
                laneNumber, batchNumber, batchStartedAt, cancellationToken).ConfigureAwait(false);
            foreach (var pair in extra) results[pair.Key] = pair.Value;
        }
        return results;
    }
}
