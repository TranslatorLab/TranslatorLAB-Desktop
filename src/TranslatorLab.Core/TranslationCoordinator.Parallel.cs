namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator
{
    internal delegate Task GroupSubmit(IReadOnlyList<OfflineChapterInput> inputs, AppSettings settings,
        Action<int, IReadOnlyList<string>?, string?> completed, CancellationToken token,
        bool live, Action<int, int>? progress);

    internal delegate Task RollingSubmit(IReadOnlyList<OfflineChapterInput> inputs, AppSettings settings,
        Action<int, IReadOnlyList<string>?, string?> completed, CancellationToken token,
        bool live, Action<int, int>? progress, Func<int, OfflineChapterInput?> refill);

    private const int ChapterSlots = OfflineWorkerClient.InitialSlots;
    private long _offlineGenerationVersion;
    internal long OfflineGenerationVersion => Interlocked.Read(ref _offlineGenerationVersion)
        + (_localChapter?.GenerationVersion ?? 0);
    private GroupSubmit? _submitGroup;
    private RollingSubmit? _submitRolling;
    internal bool CanGroupLocalWork => _submitRolling != null || _submitGroup != null;

    private sealed record GroupJob(int Number, (CatalogEntry Entry, GameTranslationContext Context)[]? Ui = null);
    private sealed record PreparedJob(GroupJob Job, OfflineChapterInput Input, ChapterLine[] Lines,
        OfflineUiPlan? Ui, int Bytes, ChapterReuse? Reuse = null);

    // A visible waiter joins its own chapter, never the slowest chapter in the group.
    private sealed class ActiveGroup(CancellationTokenSource cancel, IReadOnlyList<PreparedJob> jobs,
        CancellationToken owner, string? directory, TranslationProgressTracker tracker, string layer)
    {
        internal readonly CancellationTokenSource Cancellation = cancel;
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<bool>> Chapters = new(
            jobs.Where(j => j.Job.Number >= 0).Select(j =>
                new KeyValuePair<int, TaskCompletionSource<bool>>(j.Job.Number, NewWaiter())));
        private static TaskCompletionSource<bool> NewWaiter() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _progressGate = new();
        private readonly List<PreparedJob> _slots = new(jobs);
        private readonly List<int> _done = new(new int[jobs.Count]);
        private int _focus = -1;
        private bool _closed;
        private TaskCompletionSource _changed = NewSignal();
        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Changed => Volatile.Read(ref _changed).Task;
        private long _advanceAt;

        // Display a verified 100% briefly, without delaying the worker. Once
        // the next live result arrives, follow the earliest unfinished story.
        private void AdvanceAfterCompletion()
        {
            if (_advanceAt == 0 || Environment.TickCount64 < _advanceAt || directory is null) return;
            int candidate = -1;
            for (int i = 0; i < _slots.Count; i++)
            {
                var chapter = _slots[i].Job.Number;
                if (chapter >= 0 && !Chapters[chapter].Task.IsCompleted &&
                    (candidate < 0 || chapter < _slots[candidate].Job.Number))
                    candidate = i;
            }
            if (candidate < 0) return;
            _advanceAt = 0;
            _focus = candidate;
            tracker.FocusChapter(layer, _slots[candidate].Job.Number);
            ChapterProgress.Write(directory, _done[candidate], _slots[candidate].Lines.Length);
        }

        // Only the reader installs jobs. Lookups and HUD focus can be on a
        // game thread. Retire the completed waiter before reusing its slot.
        internal void Replace(int slot, PreparedJob next)
        {
            lock (_progressGate)
            {
                if (slot == _slots.Count)
                {
                    _slots.Add(next);
                    _done.Add(0);
                }
                else
                {
                    var previous = _slots[slot].Job.Number;
                    if (previous >= 0) Chapters.TryRemove(previous, out _);
                    _slots[slot] = next;
                }
                _done[slot] = 0;
                if (next.Job.Number >= 0)
                {
                    tracker.BeginChapter(layer, next.Job.Number);
                    Chapters[next.Job.Number] = NewWaiter();
                }
                Interlocked.Exchange(ref _changed, NewSignal()).TrySetResult();
            }
        }

        internal bool TryFocus(int chapter, CancellationToken producer)
        {
            if (directory is null || owner != producer) return false;
            lock (_progressGate)
            {
                if (_closed || Cancellation.IsCancellationRequested || !Chapters.TryGetValue(chapter, out var waiter)) return false;
                _advanceAt = 0;
                if (_focus >= 0 && _slots[_focus].Job.Number == chapter) return true;
                if (waiter.Task.IsCompleted)
                {
                    if (_focus >= 0) ChapterProgress.Clear(directory);
                    _focus = -1;
                    tracker.FocusChapter(layer, -1);
                    return true;
                }
                _focus = _slots.FindIndex(s => s.Job.Number == chapter);
                tracker.FocusChapter(layer, chapter);
                ChapterProgress.Write(directory, _done[_focus], _slots[_focus].Lines.Length);
                return true;
            }
        }

        internal void Progress(int index, int done)
        {
            lock (_progressGate)
            {
                if (_closed || Cancellation.IsCancellationRequested || (uint)index >= (uint)_slots.Count
                    || done <= _done[index]) return;
                var job = _slots[index];
                if (job.Job.Number < 0 || done > job.Lines.Length || Chapters[job.Job.Number].Task.IsCompleted) return;
                tracker.ChapterWatermark(layer, job.Job.Number, done);
                if (done == job.Lines.Length) return; // Validation is still pending. The game HUD waits for commit.
                _done[index] = done;
                if (directory is null) return;
                if (_focus == index) ChapterProgress.Write(directory, done, job.Lines.Length);
                else AdvanceAfterCompletion();
            }
        }

        internal void Finish(int chapter, bool ok)
        {
            lock (_progressGate)
            {
                if (directory is not null && _focus >= 0 && _slots[_focus].Job.Number == chapter)
                {
                    int total = _slots[_focus].Lines.Length;
                    if (ok && !Cancellation.IsCancellationRequested) ChapterProgress.Write(directory, total, total);
                    else ChapterProgress.Clear(directory);
                    _focus = -1;
                    if (ok) _advanceAt = Environment.TickCount64 + 250;
                }
                if (Chapters.TryGetValue(chapter, out var waiter)) waiter.TrySetResult(ok);
            }
        }

        internal void Close()
        {
            lock (_progressGate)
            {
                _closed = true;
                _changed.TrySetResult();
                if (directory is not null && _focus >= 0) ChapterProgress.Clear(directory);
            }
        }

        internal void Interrupt()
        {
            try { Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private ActiveGroup? _activeGroup;

    internal bool TryFocusActiveChapter(int chapter, CancellationToken producer) => chapter >= 0
        && Volatile.Read(ref _activeGroup)?.TryFocus(chapter, producer) == true;

    // An attached project scan owns submission, but live lookups still need
    // the player's anchor to disambiguate repeated lines without a location.
    internal void TrackProjectChapter(int chapter)
    {
        lock (_chapterRouteGate)
        {
            if (_shutdown.IsCancellationRequested || _routeCancellation is not null) return;
            Volatile.Write(ref _currentChapter, chapter);
            Volatile.Write(ref _routeFrontier, -1);
        }
    }

    private void PrioritizeVisible(string kind, string text, string source, string node)
    {
        if (Volatile.Read(ref _activeGroup) is not { } group) return;
        var number = FindChapter(source, node, kind, TextIdentity.Canonicalize(text));
        if (!group.Chapters.ContainsKey(number)) group.Interrupt();
    }

    private bool HasUnrelatedLiveRequest(Func<int,bool> included) => _pending.Values.Any(item =>
        item.Priority == RequestPriority.Live && !item.Completion.Task.IsCompleted
        && !included(FindChapter(item.BranchPath, item.NodeId, item.Kind, item.SourceText)));

    private bool MissingLine(CatalogEntry e, string layer)
    {
        var text = TextIdentity.Canonicalize(e.Text);
        return !NativeLine(text) && !ChapterHit(e.Kind, layer, text, out _);
    }

    private PreparedJob PrepareGroupJob(GroupJob job, IReadOnlyList<int>? known, string layer)
    {
        var lines = MaskChapter(job.Ui is null ? _chapters[job.Number] : job.Ui.Select(x => x.Entry).ToArray(), story:job.Ui == null);
        OfflineUiPlan? ui = null;
        ChapterReuse? reuse = null;
        OfflineChapterInput input;
        if (job.Ui is null)
        {
            reuse = ReuseChapterRows(lines,known,layer);
            known = reuse?.Context ?? known;
            input = new OfflineChapterInput(lines.Select(row => row.Masked).ToArray(), "", Known:known);
            if (reuse?.Context.Count == lines.Length)
                return new PreparedJob(job,input,lines,null,0,reuse);
            OfflineTranslationProvider.ValidateChapter(input.Texts, input.Terms, known);
        }
        else
        {
            ui = PrepareGroupedUi(lines);
            input = ui.Input;
        }
        var size = input.Texts.Count == 0 ? 0 : OfflineWorkerClient.ChapterWireBytes(input);
        if (size > 255 * 1024) throw new InvalidDataException("单个请求超过本地传输容量。");
        return new PreparedJob(job, input, lines, ui, size, reuse);
    }

    private void PublishGroupResult(PreparedJob item, IReadOnlyList<string> result, string layer, CancellationToken token)
    {
        if (item.Ui == null)
        {
            if (item.Bytes != 0 && result.Count == item.Lines.Length)
                _progress.ChapterWatermark(layer, item.Job.Number, result.Count);
            CommitChapter(item.Lines, item.Bytes == 0 ? item.Input.Texts : result, layer, token,
                item.Reuse is { } plan ? plan.Original : item.Input.Known, item.Reuse);
            return;
        }
        var output = item.Ui.Restore(result);
        var changes = new List<(ChapterLine Line, string Translation)>();
        for (int i = 0; i < item.Lines.Length; i++)
        {
            var row = item.Lines[i];
            if (!output.TryGetValue(i.ToString(System.Globalization.CultureInfo.InvariantCulture), out var value)) continue;
            var text = RenPyTextProtector.Restore(value, row.Protected);
            if (string.IsNullOrWhiteSpace(text)
                || TargetLanguageValidation.HasUnexpectedKoreanText(row.Source, text, _settings.TargetLanguage, row.Entry.Kind)
                || _cache.UsesRpgMakerTextSyntax && RpgMakerTextSyntax.HasUntranslatedVisibleText(row.Source, text, _settings.TargetLanguage)
                || !_cache.CanPublishChapterLine(_settings.SourceLanguage, _settings.TargetLanguage, row.Entry.Kind,
                    layer, row.Source, text)) continue;
            changes.Add((row, text));
        }
        lock (_focusScheduleGate)
        {
            token.ThrowIfCancellationRequested();
            if (layer != NativeIdentityContext("dialogue")) return;
            foreach (var (row,text) in changes)
            {
                var update = _cache.Publish(_settings.SourceLanguage, _settings.TargetLanguage, row.Entry.Kind, layer,
                    row.Source, text, TranslationResultQuality.MachineDraft, replaceEqualQuality: false);
                if (update.TextChanged) Interlocked.Increment(ref _translated);
            }
        }
        if (changes.Count > 0) ScheduleCacheSave();
    }

    internal async Task RunCatalogGroupsAsync(IEnumerable<int> chapters,
        IEnumerable<(CatalogEntry Entry, GameTranslationContext Context)> other, bool live,
        Action<int, IReadOnlyList<CatalogEntry>?> finished, CancellationToken token,
        Action<OfflineChapterFailure>? chapterFailed = null)
    {
        // Establish the game's own speaker spellings before translating the
        // first story. Only non-story records have a row cap.
        if (CanReuseLocalRows && _speakerLabels.Count != 0)
        {
            var inventory = other.ToList();
            var names = inventory.Where(i => IsDeclaredSpeaker(i.Entry)).ToArray();
            if (names.Length != 0)
            {
                await PrepareSpeakersAsync(names,live,finished,token).ConfigureAwait(false);
                other = inventory.Where(i => !IsDeclaredSpeaker(i.Entry));
            }
        }
        var order = MixChapters(chapters, live, token);
        var window = !live && _submitRolling != null ? new OfflineChapterWindow() : null;
        if (window != null) order = window.Schedule(order, token);
        var jobs = order.Select(job => new GroupJob(job.Number))
            .Concat(other.Chunk(24).Select(rows => new GroupJob(-1, rows)));
        await RunGroupsAsync(jobs, live, finished, token, window, chapterFailed).ConfigureAwait(false);
    }

    // Estimate prompt and decode work separately. The worker owns the exact
    // tokenizer, context reservation and hard limits. Here a rough UTF-8
    // estimate is enough to interleave independent jobs before the worker
    // starts. Cached lines only consume prompt space. Decode is more costly
    // than prefill. Quantize small differences to preserve script order.
    private ChapterEstimate ChapterWork(int number, string layer, CancellationToken token)
    {
        long prompt = 0, pending = 0;
        int count = 0;
        foreach (var row in _chapters[number])
        {
            token.ThrowIfCancellationRequested();
            var units = 4L + (System.Text.Encoding.UTF8.GetByteCount(row.Text) + 3L) / 4;
            prompt += units;
            if (!MissingLine(row, layer)) continue;
            pending += units;
            count++;
        }
        var work = count == 0 ? 0 : 1 + (prompt / 6 + Math.Max(pending * 135 / 100, count * 10L)) / 64;
        return new ChapterEstimate(number, work, count);
    }

    private IEnumerable<ChapterEstimate> MixChapters(IEnumerable<int> chapters, bool live, CancellationToken token)
    {
        // Keep the player's current and next missing chapters first. Only
        // mix nearby prefetches. Detached scans can look further ahead.
        foreach (var window in chapters.Chunk(live ? 12 : 128))
        {
            var layer = NativeIdentityContext("dialogue");
            int priority = live ? 2 : 0;
            var bands = new SortedList<long, Queue<ChapterEstimate>>();
            foreach (var number in window)
            {
                var job = ChapterWork(number, layer, token);
                if (priority > 0)
                {
                    if (job.Work > 0) priority--;
                    yield return job;
                    continue;
                }
                if (!bands.TryGetValue(job.Work, out var jobs)) bands.Add(job.Work, jobs = new());
                jobs.Enqueue(job);
            }
            // Rotate large, small and intermediate jobs. A bounded window
            // drains fully before the next one, so no band can starve.
            for (int turn = 0; bands.Count > 0; turn = (turn + 1) % 3)
            {
                var index = turn == 0 ? bands.Count - 1 : turn == 1 ? 0 : bands.Count / 2;
                var jobs = bands.Values[index];
                yield return jobs.Dequeue();
                if (jobs.Count == 0) bands.RemoveAt(index);
            }
        }
    }

    private async Task RunGroupsAsync(IEnumerable<GroupJob> jobs, bool live,
        Action<int, IReadOnlyList<CatalogEntry>?> finished, CancellationToken token, OfflineChapterWindow? window,
        Action<OfflineChapterFailure>? chapterFailed = null)
    {
        using var it = jobs.GetEnumerator();
        // Keep only jobs still outstanding, in submission order. A live
        // preemption resumes these before pulling further from the catalog.
        var queue = new LinkedList<GroupJob>();
        bool more = true;
        while (more || queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            while (more && queue.Count < ChapterSlots)
            {
                more = it.MoveNext();
                if (more) queue.AddLast(it.Current);
            }
            if (queue.Count == 0) break;
            if (live && HasUnrelatedLiveRequest(n => n >= 0 && queue.Any(job => job.Number == n)))
            {
                await Task.Delay(20, token).ConfigureAwait(false);
                continue;
            }
            await _chapterGate.WaitAsync(token).ConfigureAwait(false);
            using var slice = CancellationTokenSource.CreateLinkedTokenSource(token);
            ActiveGroup? active = null;
            var layer = NativeIdentityContext("dialogue");
            var slots = new Dictionary<int, PreparedJob>(ChapterSlots);
            var next = queue.First;
            void Finish(GroupJob job, bool ok, string? error = null, string? code = null)
            {
                if (!queue.Remove(job)) return;
                if (job.Number >= 0)
                {
                    _progress.EndChapter(layer, job.Number);
                    window?.Finish(job.Number);
                    if (!ok)
                    {
                        _failedChapters.TryAdd((job.Number, layer), Environment.TickCount64 + 30000);
                        chapterFailed?.Invoke(new(job.Number, _chapters[job.Number].Count, code));
                        StatusChanged?.Invoke($"第 {job.Number+1} 章未完成，保留原文。{error}");
                    }
                    active?.Finish(job.Number, ok);
                }
                else if (job.Ui != null)
                    foreach (var row in job.Ui) MarkUnresolvedGroupRow(row.Entry, layer);
                finished(job.Number, job.Ui?.Select(x => x.Entry).ToArray());
            }

            // On initial admission the envelope has a shared byte budget.
            // Each replacement is its own bounded frame, even for a large chapter.
            PreparedJob? Take(int budget, bool extend)
            {
                while (true)
                {
                    slice.Token.ThrowIfCancellationRequested();
                    if (next == null)
                    {
                        if (!extend || !more) return null;
                        more = it.MoveNext();
                        if (!more) return null;
                        next = queue.AddLast(it.Current);
                        // A refill callback runs inside the worker exchange. Leave
                        // this chapter queued and drain before requesting names.
                        if (live && _speakerLabels.Count!=0 && next.Value.Number>=0 &&
                            MissingSpeakers([next.Value.Number],layer,slice.Token).Count!=0) return null;
                    }
                    var job = next.Value;
                    var current = next;
                    next = current.Next;
                    IReadOnlyList<int>? known = null;
                    if (job.Number >= 0)
                    {
                        var rows = _chapters[job.Number];
                        known = KnownLines(rows, layer);
                        if (known?.Count == rows.Count)
                        {
                            Finish(job, true);
                            continue;
                        }
                        if (window != null && window.NeedsUpdate(job.Number, rows.Count - (known?.Count ?? 0)))
                            window.Update(ChapterWork(job.Number, layer, slice.Token));
                        if (_failedChapters.TryGetValue((job.Number,layer), out var until) && Environment.TickCount64 < until)
                        {
                            Finish(job, false, "等待下次重试。", "COOLDOWN");
                            continue;
                        }
                        _failedChapters.Remove((job.Number,layer));
                    }
                    try
                    {
                        var entry = PrepareGroupJob(job, known, layer);
                        if (entry.Bytes == 0)
                        {
                            PublishGroupResult(entry, [], layer, slice.Token);
                            if (job.Number >= 0) _progress.BeginChapter(layer, job.Number);
                            Finish(job, true);
                            continue;
                        }
                        if (entry.Bytes > budget)
                        {
                            next = current;
                            return null;
                        }
                        return entry;
                    }
                    catch (Exception ex) when (ex is TranslationProviderException or InvalidDataException)
                    {
                        Finish(job, false, ex.Message, (ex as TranslationProviderException)?.ErrorCode);
                    }
                }
            }
            try
            {
                if (queue.Any(job => job.Number >= 0)) EnsureGroupChapters(layer, slice.Token);
                if (live && _speakerLabels.Count!=0 && queue.FirstOrDefault(job=>job.Number>=0) is { } first)
                {
                    // A visible miss for another chapter can preempt the name
                    // request before the main group has registered its waiters.
                    Volatile.Write(ref _runningChapter, new BackgroundChapter(first.Number,slice));
                    try { await WarmLiveSpeakersAsync(queue.Select(job=>job.Number),layer,slice.Token).ConfigureAwait(false); }
                    finally { Volatile.Write(ref _runningChapter,null); }
                    if (layer!=NativeIdentityContext("dialogue")) return;
                }
                var budget = 255 * 1024;
                var ready = new List<PreparedJob>(ChapterSlots);
                while (ready.Count < ChapterSlots && Take(budget, extend:false) is { } entry)
                {
                    budget -= entry.Bytes;
                    slots.Add(ready.Count, entry);
                    ready.Add(entry);
                }
                if (ready.Count == 0) continue;
                active = new ActiveGroup(slice, ready, token, live ? _chapterDirectory : null, _progress, layer);
                foreach (var item in ready)
                    if (item.Job.Number >= 0) _progress.BeginChapter(layer, item.Job.Number);
                lock (_chapterRouteGate)
                {
                    slice.Token.ThrowIfCancellationRequested();
                    if (live && active.Chapters.Count > 0)
                    {
                        if (_routeCancellation?.Token == token)
                        {
                            // Do not include jobs that did not fit on this wire request.
                            Volatile.Write(ref _routeFrontier, Math.Max(_routeFrontier, active.Chapters.Keys.Max()));
                        }
                        active.TryFocus(active.Chapters.ContainsKey(_currentChapter) ? _currentChapter : ready[0].Job.Number, token);
                    }
                    Volatile.Write(ref _activeGroup, active);
                }
                if (live && HasUnrelatedLiveRequest(active.Chapters.ContainsKey))
                {
                    active.Interrupt();
                    slice.Token.ThrowIfCancellationRequested();
                }
                StatusChanged?.Invoke($"本地并行翻译已提交 {ready.Count} 个独立请求，共 {ready.Sum(x => x.Lines.Length)} 行。");
                void Complete(int index, IReadOnlyList<string>? result, string? error)
                {
                    if (slice.IsCancellationRequested || layer != NativeIdentityContext("dialogue")) return;
                    var item = slots[index];
                    bool ok = false;
                    var code = error;
                    try
                    {
                        if (result != null)
                        {
                            PublishGroupResult(item, result, layer, slice.Token);
                            ok = true;
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or TranslationProviderException)
                    {
                        code = (ex as TranslationProviderException)?.ErrorCode ?? "CHAPTER_OUTPUT_REJECTED";
                        error = ex.Message;
                    }
                    if (ok) Interlocked.Increment(ref _offlineGenerationVersion);
                    slots.Remove(index);
                    Finish(item.Job, ok, error, code);
                }
                var inputs = ready.Select(e => e.Input).ToArray();
                if (_submitRolling != null)
                {
                    int added = 0;
                    OfflineChapterInput? Refill(int slot)
                    {
                        slice.Token.ThrowIfCancellationRequested();
                        if (layer != NativeIdentityContext("dialogue")) return null;
                        var item = Take(255 * 1024, extend:true);
                        if (item == null) return null;
                        lock (_chapterRouteGate)
                        {
                            slice.Token.ThrowIfCancellationRequested();
                            slots.Add(slot, item);
                            active.Replace(slot, item);
                            if (live && item.Job.Number >= 0 && _routeCancellation?.Token == token)
                            {
                                Volatile.Write(ref _routeFrontier, Math.Max(_routeFrontier, item.Job.Number));
                                if (_currentChapter == item.Job.Number) active.TryFocus(_currentChapter, token);
                            }
                        }
                        if (++added == 1 || added % ChapterSlots == 0)
                            StatusChanged?.Invoke($"本地翻译已滚动补入 {added} 个任务，当前在途 {slots.Count} 个。");
                        return item.Input;
                    }
                    void Activity(int slot, int done)
                    {
                        Interlocked.Increment(ref _offlineGenerationVersion);
                        active.Progress(slot, done);
                    }
                    await _submitRolling(inputs, _settings, Complete, slice.Token, live,
                        Activity, Refill).ConfigureAwait(false);
                }
                else
                {
                    await _submitGroup!(inputs, _settings, Complete, slice.Token, live,
                        live && active.Chapters.Count > 0 ? active.Progress : null).ConfigureAwait(false);
                }
                slice.Token.ThrowIfCancellationRequested();
                if (layer != NativeIdentityContext("dialogue")) return;
                foreach (var item in slots.Values) Finish(item.Job, false, "未收到完整译文。");
            }
            catch (OperationCanceledException) when (slice.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // A new foreground miss preempted the group. Only unfinished
                // independent jobs are retained, never a partial chapter.
            }
            catch (TranslationProviderException exception) when (!exception.IsConfigurationError)
            {
                token.ThrowIfCancellationRequested();
                StatusChanged?.Invoke("本地翻译进程未完成本组任务。" + exception.Message);
                if (!exception.IsTransient)
                {
                    // Only the submitted jobs were rejected. The remainder may
                    // have been deferred solely by the current request's size.
                    foreach (var item in slots.Values) Finish(item.Job, false, exception.Message, exception.ErrorCode);
                }
                else throw;
            }
            finally
            {
                active?.Close();
                Volatile.Write(ref _activeGroup, null);
                var withdrawn = slice.IsCancellationRequested || layer != NativeIdentityContext("dialogue");
                foreach (var item in slots.Values)
                {
                    if (item.Job.Number >= 0) _progress.EndChapter(layer, item.Job.Number, cancelled:withdrawn);
                    else if (!withdrawn && item.Job.Ui != null)
                        foreach (var row in item.Job.Ui) MarkUnresolvedGroupRow(row.Entry, layer);
                }
                if (active != null)
                    foreach (var waiter in active.Chapters.Values) waiter.TrySetCanceled();
                _chapterGate.Release();
            }
            if (slice.IsCancellationRequested) await Task.Delay(50,token).ConfigureAwait(false);
        }
    }
}
