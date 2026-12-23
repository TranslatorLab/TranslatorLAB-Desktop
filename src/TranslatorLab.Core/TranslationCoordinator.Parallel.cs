namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator
{
    internal delegate Task GroupSubmit(IReadOnlyList<OfflineChapterInput> inputs, AppSettings settings,
        Action<int, IReadOnlyList<string>?, string?> completed, CancellationToken token,
        bool live, Action<int, int>? progress);

    private GroupSubmit? _submitGroup;
    internal bool CanGroupLocalWork => _submitGroup != null;

    private sealed record GroupJob(int Number, (CatalogEntry Entry, GameTranslationContext Context)[]? Ui = null);
    private sealed record PreparedJob(GroupJob Job, OfflineChapterInput Input, ChapterLine[] Lines,
        OfflineUiPlan? Ui, int Bytes);

    // A visible waiter joins its own chapter, never the slowest chapter in the group.
    private sealed class ActiveGroup(CancellationTokenSource cancel, IReadOnlyList<PreparedJob> jobs,
        CancellationToken owner, string? directory)
    {
        internal readonly CancellationTokenSource Cancellation = cancel;
        internal readonly Dictionary<int, TaskCompletionSource<bool>> Chapters = jobs.Select(j => j.Job.Number).Where(n => n >= 0)
            .ToDictionary(n => n, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        private readonly object _progressGate = new();
        private readonly int[] _done = new int[jobs.Count];
        private int _focus = -1;
        private bool _closed;

        // The worker can report any chapter before the player reaches it.
        // Anchor changes and callbacks must agree on which job owns the HUD.
        internal bool TryFocus(int chapter, CancellationToken producer)
        {
            if (directory is null || owner != producer || !Chapters.TryGetValue(chapter, out var waiter)) return false;
            lock (_progressGate)
            {
                if (_closed || Cancellation.IsCancellationRequested) return false;
                if (_focus >= 0 && jobs[_focus].Job.Number == chapter) return true;
                if (waiter.Task.IsCompleted)
                {
                    if (_focus >= 0) ChapterProgress.Clear(directory);
                    _focus = -1;
                    return true;
                }
                _focus = 0;
                while (jobs[_focus].Job.Number != chapter) _focus++;
                ChapterProgress.Write(directory, _done[_focus], jobs[_focus].Lines.Length);
                return true;
            }
        }

        internal void Progress(int index, int done)
        {
            if (directory is null || (uint)index >= (uint)jobs.Count) return;
            var job = jobs[index];
            if (job.Job.Number < 0 || done < 0 || done >= job.Lines.Length) return;
            lock (_progressGate)
            {
                if (_closed || Cancellation.IsCancellationRequested || done <= _done[index]
                    || Chapters[job.Job.Number].Task.IsCompleted) return;
                _done[index] = done;
                if (_focus == index) ChapterProgress.Write(directory, done, job.Lines.Length);
            }
        }

        internal void Finish(int chapter, bool ok)
        {
            lock (_progressGate)
            {
                if (directory is not null && _focus >= 0 && jobs[_focus].Job.Number == chapter)
                {
                    int total = jobs[_focus].Lines.Length;
                    if (ok && !Cancellation.IsCancellationRequested) ChapterProgress.Write(directory, total, total);
                    else ChapterProgress.Clear(directory);
                    _focus = -1; // Let the completed ring fade without a sibling overwriting it.
                }
                Chapters[chapter].TrySetResult(ok);
            }
        }

        internal void Close()
        {
            lock (_progressGate)
            {
                _closed = true;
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

    private PreparedJob PrepareGroupJob(GroupJob job)
    {
        var lines = MaskChapter(job.Ui is null ? _chapters[job.Number] : job.Ui.Select(x => x.Entry).ToArray());
        OfflineUiPlan? ui = null;
        OfflineChapterInput input;
        if (job.Ui is null)
        {
            input = new OfflineChapterInput(lines.Select(row => row.Masked).ToArray(), "");
            OfflineTranslationProvider.ValidateChapter(input.Texts, input.Terms);
        }
        else
        {
            var items = lines.Select((row, i) => new TranslationRequestItem(
                i.ToString(System.Globalization.CultureInfo.InvariantCulture), row.Entry.Kind, row.Protected.Text,
                NodeId: row.Entry.Node, BranchPath: row.Entry.Source, ProtectedPlaceholderPrefix: row.Protected.PlaceholderPrefix,
                GameContext: job.Ui[i].Context, NativeSourceLanguageHint: NativeSourceLanguageHint)).ToArray();
            ui = OfflineTranslationProvider.PrepareOfflineUi(items, _settings);
            input = ui.Input;
        }
        var size = input.Texts.Count == 0 ? 0 : OfflineWorkerClient.ChapterWireBytes(input);
        if (size > 255 * 1024) throw new InvalidDataException("单个请求超过本地传输容量。");
        return new PreparedJob(job, input, lines, ui, size);
    }

    private void PublishGroupResult(PreparedJob item, IReadOnlyList<string> result, string layer, CancellationToken token)
    {
        if (item.Ui == null)
        {
            CommitChapter(item.Lines, result, layer, token);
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

    internal Task RunCatalogGroupsAsync(IEnumerable<int> chapters,
        IEnumerable<(CatalogEntry Entry, GameTranslationContext Context)> other, bool live,
        Action<int, IReadOnlyList<CatalogEntry>?> finished, CancellationToken token)
    {
        // Only non-story UI has a row cap. No prompt contains two chapters.
        // A long tail otherwise leaves the device decoding one chapter
        // while every short one in its cohort has already completed.
        // Keep player order for live work. In a detached run, start large
        // scripts first within a bounded lookahead, without reordering lines.
        var order = live ? chapters : chapters.Chunk(128).SelectMany(window =>
            window.OrderByDescending(n => _chapters[n].Count / 8));
        var jobs = order.Select(n => new GroupJob(n))
            .Concat(other.Chunk(24).Select(rows => new GroupJob(-1, rows)));
        return RunGroupsAsync(jobs, live, finished, token);
    }

    private async Task RunGroupsAsync(IEnumerable<GroupJob> jobs, bool live,
        Action<int, IReadOnlyList<CatalogEntry>?> finished, CancellationToken token)
    {
        using var it = jobs.GetEnumerator();
        var queue = new Queue<GroupJob>();
        bool more = true;
        bool firstWave = true;
        while (more || queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            // Keep the initial screen responsive. Once the player has an
            // intact chapter, use more slots to build the read-ahead buffer.
            int limit = live ? (firstWave ? 4 : 16) : 32;
            while (more && queue.Count < limit)
            {
                more = it.MoveNext();
                if (more) queue.Enqueue(it.Current);
            }
            if (queue.Count == 0) break;
            // Do not submit work while an unrelated screen is waiting for
            // the shared worker. The foreground path has its own priority queue.
            if (live && HasUnrelatedLiveRequest(n => n >= 0 && queue.Any(job => job.Number == n)))
            {
                await Task.Delay(20, token).ConfigureAwait(false);
                continue;
            }
            await _chapterGate.WaitAsync(token).ConfigureAwait(false);
            using var slice = CancellationTokenSource.CreateLinkedTokenSource(token);
            ActiveGroup? active = null;
            var completed = new HashSet<GroupJob>();
            var layer = NativeIdentityContext("dialogue");
            var ready = new List<PreparedJob>(queue.Count);
            void Finish(GroupJob job, bool ok, string? error = null)
            {
                if (!completed.Add(job)) return;
                if (job.Number >= 0)
                {
                    if (!ok)
                    {
                        _failedChapters.TryAdd((job.Number, layer), Environment.TickCount64 + 30000);
                        StatusChanged?.Invoke($"第 {job.Number+1} 章未完成，保留原文。{error}");
                    }
                    active?.Finish(job.Number, ok);
                }
                finished(job.Number, job.Ui?.Select(x => x.Entry).ToArray());
            }
            try
            {
                var budget = 255 * 1024;
                foreach (var job in queue)
                {
                    slice.Token.ThrowIfCancellationRequested();
                    if (job.Number >= 0)
                    {
                        if (!_chapters[job.Number].Any(e => MissingLine(e, layer)))
                        {
                            Finish(job, true);
                            continue;
                        }
                        if (_failedChapters.TryGetValue((job.Number,layer), out var until) && Environment.TickCount64 < until)
                        {
                            Finish(job, false, "等待下次重试。");
                            continue;
                        }
                        _failedChapters.Remove((job.Number,layer));
                    }
                    try
                    {
                        var entry = PrepareGroupJob(job);
                        if (entry.Bytes == 0)
                        {
                            PublishGroupResult(entry, [], layer, slice.Token);
                            Finish(job, true);
                            continue;
                        }
                        if (entry.Bytes > budget) break;
                        budget -= entry.Bytes;
                        ready.Add(entry);
                    }
                    catch (Exception ex) when (ex is TranslationProviderException or InvalidDataException)
                    {
                        Finish(job, false, ex.Message);
                    }
                }
                if (ready.Count == 0) continue;
                firstWave = false;
                active = new ActiveGroup(slice, ready, token, live ? _chapterDirectory : null);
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
                    var item = ready[index];
                    bool ok = false;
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
                        error = ex.Message;
                    }
                    Finish(item.Job, ok, error);
                }
                await _submitGroup!(ready.Select(e => e.Input).ToArray(), _settings, Complete, slice.Token,
                    live, live && active.Chapters.Count > 0 ? active.Progress : null).ConfigureAwait(false);
                slice.Token.ThrowIfCancellationRequested();
                if (layer != NativeIdentityContext("dialogue")) return;
                foreach (var item in ready)
                    if (!completed.Contains(item.Job)) Finish(item.Job, false, "未收到完整译文。");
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
                    foreach (var item in ready) Finish(item.Job, false, exception.Message);
                }
                else throw;
            }
            finally
            {
                active?.Close();
                Volatile.Write(ref _activeGroup, null);
                if (active != null)
                    foreach (var waiter in active.Chapters.Values) waiter.TrySetCanceled();
                _chapterGate.Release();
                queue = new Queue<GroupJob>(queue.Where(job => !completed.Contains(job)));
            }
            if (slice.IsCancellationRequested) await Task.Delay(50,token).ConfigureAwait(false);
        }
    }
}
