using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator : IAsyncDisposable
{
    internal enum RequestPriority
    {
        Background = 0,
        Lookahead = 1,
        Live = 2,
    }

    internal enum RequestDisposition
    {
        Stopped,
        CacheHit,
        Queued,
        JoinedPending,
        Rejected,
    }

    internal readonly record struct RequestHandle(
        Task<string?> Completion,
        RequestDisposition Disposition,
        string TraceId = "",
        string TextId = "",
        DateTimeOffset RequestedAtUtc = default);

    private sealed class PendingItem
    {
        private int _priority;
        private int _claimed;
        private int _hasBackgroundInterest;
        private long _focusGeneration;
        private long _scheduleVersion = 1;
        private string _existingTranslation = string.Empty;
        private int _existingQuality = -1;

        public PendingItem(
            string kind,
            string sourceText,
            string context,
            string speakerKey,
            string speakerDisplay,
            string nodeId,
            string branchPath,
            string traceId,
            string textId,
            DateTimeOffset requestedAtUtc,
            RequestPriority priority,
            long focusGeneration,
            CachedTranslation? existingTranslation,
            TaskCompletionSource<string?> completion)
        {
            Kind = kind;
            SourceText = sourceText;
            Context = context;
            SpeakerKey = speakerKey;
            SpeakerDisplay = speakerDisplay;
            NodeId = nodeId;
            BranchPath = branchPath;
            TraceId = traceId;
            TextId = textId;
            RequestedAtUtc = requestedAtUtc;
            _priority = (int)priority;
            _focusGeneration = focusGeneration;
            _hasBackgroundInterest = priority == RequestPriority.Background ? 1 : 0;
            Completion = completion;
            if (existingTranslation is { } existing)
            {
                SeedExistingTranslation(existing);
            }
        }

        public string Kind { get; }
        public string SourceText { get; }
        public string Context { get; }
        public string SpeakerKey { get; }
        public string SpeakerDisplay { get; }
        public string NodeId { get; }
        public string BranchPath { get; }
        public GameTranslationContext? CatalogContext { get; set; }
        public void RemoveBackgroundInterest() => Volatile.Write(ref _hasBackgroundInterest, 0);
        public string TraceId { get; }
        public string TextId { get; }
        public DateTimeOffset RequestedAtUtc { get; }
        public TaskCompletionSource<string?> Completion { get; }
        public RequestPriority Priority => (RequestPriority)Volatile.Read(ref _priority);
        public long FocusGeneration => Volatile.Read(ref _focusGeneration);
        public long ScheduleVersion => Volatile.Read(ref _scheduleVersion);
        public bool HasBackgroundInterest => Volatile.Read(ref _hasBackgroundInterest) != 0;
        public bool IsClaimed => Volatile.Read(ref _claimed) != 0;
        public string ExistingTranslation => Volatile.Read(ref _existingTranslation);
        public TranslationResultQuality? ExistingQuality
        {
            get
            {
                var quality = Volatile.Read(ref _existingQuality);
                return quality < 0 ? null : (TranslationResultQuality)quality;
            }
        }

        public void SeedExistingTranslation(CachedTranslation existing)
        {
            var currentQuality = Volatile.Read(ref _existingQuality);
            if (currentQuality >= 0
                && currentQuality >= (int)existing.Quality)
            {
                Completion.TrySetResult(ExistingTranslation);
                return;
            }

            Volatile.Write(ref _existingTranslation, existing.Text);
            Volatile.Write(ref _existingQuality, (int)existing.Quality);
            Completion.TrySetResult(existing.Text);
        }

        public bool AddInterest(RequestPriority priority, long focusGeneration)
        {
            if (priority == RequestPriority.Background)
            {
                Volatile.Write(ref _hasBackgroundInterest, 1);
                return false;
            }

            var changed = false;
            if (focusGeneration > FocusGeneration)
            {
                Volatile.Write(ref _focusGeneration, focusGeneration);
                changed = true;
            }

            if ((int)priority > (int)Priority)
            {
                Volatile.Write(ref _priority, (int)priority);
                changed = true;
            }

            if (changed)
            {
                Interlocked.Increment(ref _scheduleVersion);
            }

            return changed;
        }

        public bool DemoteToBackground()
        {
            if (!HasBackgroundInterest)
            {
                return false;
            }

            Volatile.Write(ref _priority, (int)RequestPriority.Background);
            Volatile.Write(ref _focusGeneration, 0);
            Interlocked.Increment(ref _scheduleVersion);
            return true;
        }

        public bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;

        public void ReleaseClaim() => Volatile.Write(ref _claimed, 0);
    }

    private sealed record QueuedItem(
        string Key,
        PendingItem Item,
        RequestPriority Priority,
        long FocusGeneration,
        long ScheduleVersion);

    private sealed record ProtectedPendingItem(
        string Key,
        PendingItem Item,
        long ScheduleVersion,
        string Id,
        ProtectedText Protected);

    private sealed record AcceptedTranslation(
        string Text,
        TranslationResultQuality Quality);

    private sealed record TranslationBatch(
        long Number,
        RequestPriority Priority,
        long FocusGeneration,
        IReadOnlyList<QueuedItem> Items);

    private sealed class ActiveBatchAttempt : IDisposable
    {
        private int _focusInvalidated;
        private int _cancellationIssued;
        private long _focusGeneration;

        public ActiveBatchAttempt(
            RequestPriority priority,
            long focusGeneration,
            IReadOnlyList<PendingItem> items,
            CancellationToken pipelineCancellation)
        {
            Priority = priority;
            Items = items;
            _focusGeneration = focusGeneration;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(pipelineCancellation);
        }

        public long FocusGeneration => Volatile.Read(ref _focusGeneration);
        public RequestPriority Priority { get; }
        public IReadOnlyList<PendingItem> Items { get; }
        public bool HasLiveInterest => Items.Any(item => item.Priority == RequestPriority.Live);
        public void RetainFocus(long generation) => Volatile.Write(ref _focusGeneration, generation);
        public CancellationTokenSource Cancellation { get; }
        public bool IsFocusInvalidated => Volatile.Read(ref _focusInvalidated) != 0;
        public bool IsRequeueRequested => IsFocusInvalidated;
        private int _discardCancelledResults;
        public bool DiscardCancelledResults => Volatile.Read(ref _discardCancelledResults) != 0;
        public bool EnableBackgroundRefinement { get; init; }
        public TaskCompletionSource? FirstStageCompleted { get; init; }

        public void InvalidateFocus(bool discardResults = false, bool asynchronousCancellation = false)
        {
            MarkFocusInvalidated(discardResults);
            Cancel(asynchronousCancellation);
        }

        public void MarkFocusInvalidated(bool discardResults = false)
        {
            if (discardResults) Volatile.Write(ref _discardCancelledResults, 1);
            Volatile.Write(ref _focusInvalidated, 1);
        }

        private void Cancel(bool asynchronousCancellation)
        {
            if (Interlocked.Exchange(ref _cancellationIssued, 1) != 0)
            {
                return;
            }

            try
            {
                if (asynchronousCancellation) _ = ObserveAdmissionCancellationAsync(Cancellation.CancelAsync());
                else Cancellation.Cancel();
            }
            catch (AggregateException)
            {
            }
            catch (ObjectDisposedException)
            {
                // The worker may finish and dispose the per-batch source
                // between a focus-generation snapshot and this cancellation.
            }
        }

        public void Dispose() => Cancellation.Dispose();
    }

    private sealed class LaneDeactivatedException : Exception
    {
    }

    private const int MaximumBatchSize = 600;
    // One phone/menu screen can expose substantially more than four labels at
    // once. Keep the visible screen and the next window together without
    // waiting to fill the batch (LiveBatchDelay remains only 10 ms). Cold
    // catalog work uses a larger throughput-oriented slice on helper lanes.
    private const int MaximumLiveBatchSize = 10;
    private const int MaximumLookaheadBatchSize = 10;
    private const int MaximumBackgroundBatchSize = 20;
    private const int LiveQueueCapacity = 256;
    private const int LookaheadQueueCapacity = 256;
    private const int BackgroundQueueCapacity = 1_200;
    internal const int MaximumBackgroundRefinementBatches = 128;
    internal const int MaximumParallelism = 3;
    private const int MaximumTransientAttempts = 4;
    private const long BatchEnvelopeUtf8Bytes = 1024;
    private static readonly TimeSpan BatchDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan LiveBatchDelay = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan PriorityQueuePollDelay = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan DefaultPlaybackActivityHold = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CacheSaveDebounce = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultRateLimitDelay = TimeSpan.FromSeconds(65);
    private static readonly TimeSpan DefaultTransientRetryBaseDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaximumTransientRetryDelay = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DefaultStatusHeartbeatInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MinimumStreamingStatusInterval = TimeSpan.FromMilliseconds(200);

    private readonly TranslationCache _cache;
    private readonly TranslationProgressTracker _progress;
    private readonly ITranslationProvider _provider;
    private readonly AppSettings _settings;
    private readonly TranslationTimeline? _timeline;
    private readonly Channel<QueuedItem> _liveQueue;
    private readonly Channel<QueuedItem> _lookaheadQueue;
    private readonly Channel<QueuedItem> _backgroundQueue;
    private readonly Channel<TranslationBatch> _liveBatches;
    private readonly Channel<TranslationBatch> _lookaheadBatches;
    private readonly Channel<TranslationBatch> _backgroundBatches;
    private readonly Channel<bool> _cacheSaveRequests = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
    private readonly ConcurrentDictionary<string, PendingItem> _pending = new(StringComparer.Ordinal);
    private readonly RejectedTranslationRequests _rejectedRequests = new();
    private readonly ConcurrentDictionary<long, ActiveBatchAttempt> _activeBatches = new();
    private int _projectPretranslationEnabled;
    internal bool HasForegroundTranslationWork => HasForegroundWork();
    internal long CurrentFocusGeneration => Volatile.Read(ref _focusGeneration);
    internal void ClearPlaybackHistory(bool retainCurrent = false) => _gameContexts.ClearPlaybackHistory(retainCurrent);
    internal void ResetLanguageContext() => _gameContexts.ResetLanguage();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _backgroundRefinementSlots = new(
        MaximumBackgroundRefinementBatches, MaximumBackgroundRefinementBatches);
    private readonly ConcurrentDictionary<long, Task> _batchLifetimes = new();
    private readonly CancellationTokenSource _providerCircuitCancellation = new();
    private readonly CancellationTokenSource _pipelineCancellation;
    private readonly Task[] _producers;
    private readonly Task[] _workers;
    private readonly Task _cacheSaver;
    private readonly object _requestScheduleGate = new();
    private readonly object _focusScheduleGate = new();
    private readonly TimeSpan _minimumRequestInterval;
    private readonly TimeSpan _defaultRateLimitDelay;
    private readonly TimeSpan _transientRetryBaseDelay;
    private readonly TimeSpan _statusHeartbeatInterval;
    // Optional deterministic race probe used by the in-assembly test suite.
    // Production construction leaves it null.
    private readonly Action<string>? _initialCacheMissObserved;
    private DateTimeOffset _nextRequestAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextParallelismReductionAt = DateTimeOffset.MinValue;
    private int _accepting = 1;
    private int _providerCircuitOpen;
    private int _effectiveParallelism;
    private long _cacheHits;
    private long _translated;
    private long _queuedCount;
    private long _batchSequence;
    private long _activityAttemptSequence;
    private readonly TranslationServiceActivityTracker _serviceActivity = new();
    private long _focusGeneration;
    private long _backgroundHoldUntilUtcTicks;
    private int _coldBackgroundSuspended;
    private readonly GameTranslationContextStore _gameContexts = new();
    private string _nativeSourceLanguageHint = "";
    private string? _nativeContextLanguage;
    internal string NativeSourceLanguageHint => Volatile.Read(ref _nativeSourceLanguageHint);
    internal void SetNativeSourceLanguageHint(string hint, string? nativeLanguage = null)
    {
        Volatile.Write(ref _nativeSourceLanguageHint, hint);
        Volatile.Write(ref _nativeContextLanguage, nativeLanguage);
    }
    internal string NativeIdentityContext(string kind, string context = "")
    {
        if (AdapterCatalog is { } adapter && string.IsNullOrEmpty(context) && kind is "ui" or "dialogue")
            return adapter.Context;
        var language = Volatile.Read(ref _nativeContextLanguage);
        return TranslationCache.IdentityContext(kind, language is null || RenPyNativeLanguageContext.TryRead(context, out _, out _)
            ? context : RenPyNativeLanguageContext.Scope(language, context));
    }

    internal void ObserveGameContext(BridgeRuntimeTextObservation observation) => _gameContexts.Observe(observation);
    internal void ObserveGameContext(BridgeRoutePrediction prediction) => _gameContexts.Observe(prediction);
    internal void ObserveGameScreen(BridgeRuntimeScreenObservation screen) => _gameContexts.ObserveScreen(screen);

    public TranslationCoordinator(
        TranslationCache cache,
        ITranslationProvider provider,
        AppSettings settings,
        TimeSpan? minimumRequestInterval = null,
        TimeSpan? defaultRateLimitDelay = null,
        TimeSpan? transientRetryBaseDelay = null,
        TimeSpan? statusHeartbeatInterval = null,
        Action<string>? initialCacheMissObserved = null,
        TranslationTimeline? timeline = null)
    {
        _cache = cache;
        _cache.InstallSharedUi(settings.SourceLanguage, settings.TargetLanguage);
        _provider = provider;
        ConfiguredResultQuality = RequiredResultQuality;
        _progress = new TranslationProgressTracker(cache, settings.SourceLanguage, settings.TargetLanguage,
            requiredQuality: ConfiguredResultQuality);
        _settings = settings;
        _timeline = timeline;
        _minimumRequestInterval = minimumRequestInterval ?? provider.MinimumRequestInterval(settings);
        _defaultRateLimitDelay = defaultRateLimitDelay ?? DefaultRateLimitDelay;
        _transientRetryBaseDelay = transientRetryBaseDelay ?? DefaultTransientRetryBaseDelay;
        _statusHeartbeatInterval = statusHeartbeatInterval is { } requestedHeartbeat
                                   && requestedHeartbeat > TimeSpan.Zero
            ? requestedHeartbeat
            : DefaultStatusHeartbeatInterval;
        _initialCacheMissObserved = initialCacheMissObserved;
        var parallelism = LocalTranslationScheduling.IsLocal(settings) ? 1 : Math.Clamp(
            settings.WorkerParallelism,
            1,
            MaximumParallelism);
        _effectiveParallelism = parallelism;
        _pipelineCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _shutdown.Token,
            _providerCircuitCancellation.Token);
        _liveQueue = CreateRequestQueue(LiveQueueCapacity);
        _lookaheadQueue = CreateRequestQueue(LookaheadQueueCapacity);
        _backgroundQueue = CreateRequestQueue(BackgroundQueueCapacity);
        _liveBatches = CreateBatchQueue(Math.Max(parallelism * 2, 2));
        _lookaheadBatches = CreateBatchQueue(Math.Max(parallelism * 2, 2));
        _backgroundBatches = CreateBatchQueue(Math.Max(parallelism * 2, 2));
        _producers =
        [
            Task.Run(() => ProduceBatchesAsync(RequestPriority.Live)),
            Task.Run(() => ProduceBatchesAsync(RequestPriority.Lookahead)),
            Task.Run(() => ProduceBatchesAsync(RequestPriority.Background)),
        ];
        _cacheSaver = Task.Run(PersistCacheLoopAsync);
        _workers = Enumerable.Range(1, parallelism)
            .Select(laneNumber => Task.Run(() => ConsumeBatchesAsync(laneNumber)))
            .ToArray();
    }

    private static Channel<QueuedItem> CreateRequestQueue(int capacity) =>
        Channel.CreateBounded<QueuedItem>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

    private static Channel<TranslationBatch> CreateBatchQueue(int capacity) =>
        Channel.CreateBounded<TranslationBatch>(new BoundedChannelOptions(capacity)
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

    public event Action<string>? StatusChanged;

    public long CacheHits => Interlocked.Read(ref _cacheHits);
    public long Translated => Interlocked.Read(ref _translated);
    internal TranslationProgressSnapshot ProgressSnapshot => _progress.Snapshot with
    {
        RefinementAvailable = false,
    };
    internal void ObserveProgress(string kind, string context, string text) => _progress.Observe(kind, context, text);
    internal void MarkProgressCatalogInitialized() => _progress.MarkCatalogInitialized();
    internal int EffectiveParallelism => Volatile.Read(ref _effectiveParallelism);
    internal TranslationResultQuality RequiredResultQuality =>
        _provider is ITranslationProviderResultQuality qualityProvider
            ? qualityProvider.DefaultResultQuality
            : TranslationResultQuality.CodexFinal;
    // Completion reporting remembers the requested quality even if a disabled
    // refinement branch temporarily lowers the scheduler's usable quality.
    internal TranslationResultQuality ConfiguredResultQuality { get; }
    internal TranslationResultQuality RequiredDisplayQuality =>
        _provider is IStagedTranslationProvider staged
            ? staged.DisplayResultQuality
            : RequiredResultQuality;
    internal bool IsProviderCircuitOpen => Volatile.Read(ref _providerCircuitOpen) != 0;

    internal TranslationWorkActivitySnapshot ActivitySnapshot
    {
        get
        {
            var providers = _serviceActivity.Snapshot();
            return new TranslationWorkActivitySnapshot(_pending.Count, QueuedCount,
                providers.Sum(static provider => provider.ActiveRequests),
                providers.Sum(static provider => provider.WaitingRequests),
                IsProviderCircuitOpen, providers)
            {
                ProviderHealth = (_provider as ITranslationProviderHealth)?.ProviderHealth ?? [],
            };
        }
    }

    public Task<string?> RequestAsync(
        string kind,
        string sourceText,
        string context = "",
        string speakerKey = "",
        string speakerDisplay = "",
        string nodeId = "",
        string branchPath = "",
        RequestPriority priority = RequestPriority.Background,
        long focusGeneration = 0) => RequestWithState(
            kind,
            sourceText,
            context,
            speakerKey,
            speakerDisplay,
            nodeId,
            branchPath,
            priority,
            focusGeneration).Completion;

    internal RequestHandle RequestWithState(string kind, string sourceText, string context = "",
        string speakerKey = "", string speakerDisplay = "", string nodeId = "", string branchPath = "",
        RequestPriority priority = RequestPriority.Background, long focusGeneration = 0,
        GameTranslationContext? catalogContext = null, CancellationToken admissionCancellationToken = default)
    {
        var handle = RequestWithStateCore(kind, sourceText, context, speakerKey, speakerDisplay, nodeId,
            branchPath, priority, focusGeneration, catalogContext, admissionCancellationToken);
        if (priority == RequestPriority.Live && handle.Disposition is not (RequestDisposition.Stopped or RequestDisposition.Rejected))
        {
            if (handle.Disposition != RequestDisposition.CacheHit)
                PrioritizeVisible(kind, sourceText, branchPath, nodeId);
            PreemptProjectBackground();
        }
        return handle;
    }

    private void PreemptProjectBackground()
    {
        ActiveBatchAttempt[] attempts;
        lock (_focusScheduleGate)
        {
            if (Volatile.Read(ref _projectPretranslationEnabled) == 0 || !HasForegroundWork()) return;
            // A current key may be the last item in this background batch.
            // Cancel the whole attempt and retain its exact SingleFlight owners.
            attempts = _activeBatches.Values.Where(static a => a.Priority == RequestPriority.Background).ToArray();
        }
        foreach (var attempt in attempts) attempt.InvalidateFocus(discardResults: true);
    }

    internal void SetProjectPretranslationEnabled(bool enabled)
    {
        ActiveBatchAttempt[] obsolete = [];
        lock (_focusScheduleGate)
        {
            Volatile.Write(ref _projectPretranslationEnabled, enabled ? 1 : 0);
            Volatile.Write(ref _coldBackgroundSuspended, enabled ? 0 : 1);
            if (!enabled)
            {
                foreach (var pair in _pending.ToArray())
                {
                    pair.Value.RemoveBackgroundInterest();
                    if (pair.Value.Priority == RequestPriority.Background) Complete(pair.Key, pair.Value, null);
                }
                obsolete = _activeBatches.Values.Where(static a => a.Priority == RequestPriority.Background).ToArray();
            }
        }
        foreach (var attempt in obsolete) attempt.InvalidateFocus(discardResults: true);
    }

    internal void ResetProjectBackground()
    {
        ActiveBatchAttempt[] obsolete;
        lock (_focusScheduleGate)
        {
            foreach (var pair in _pending.ToArray())
            {
                pair.Value.RemoveBackgroundInterest();
                if (pair.Value.Priority == RequestPriority.Background) Complete(pair.Key, pair.Value, null);
            }
            obsolete = _activeBatches.Values.Where(static a => a.Priority == RequestPriority.Background).ToArray();
        }
        foreach (var attempt in obsolete) attempt.InvalidateFocus(discardResults: true);
    }

    private RequestHandle RequestWithStateCore(
        string kind,
        string sourceText,
        string context = "",
        string speakerKey = "",
        string speakerDisplay = "",
        string nodeId = "",
        string branchPath = "",
        RequestPriority priority = RequestPriority.Background,
        long focusGeneration = 0,
        GameTranslationContext? catalogContext = null,
        CancellationToken admissionCancellationToken = default)
    {
        var requestedAtUtc = DateTimeOffset.UtcNow;
        if (Volatile.Read(ref _accepting) == 0 || _shutdown.IsCancellationRequested || admissionCancellationToken.IsCancellationRequested)
        {
            return new RequestHandle(
                Task.FromResult<string?>(null),
                RequestDisposition.Stopped,
                RequestedAtUtc: requestedAtUtc);
        }

        sourceText = TextIdentity.Canonicalize(sourceText ?? string.Empty);
        if (NativeTextPolicy.IsAlreadyChinese(sourceText, _settings.TargetLanguage, _settings.SourceLanguage, NativeSourceLanguageHint))
        {
            _timeline?.Record("native_text_bypass", new TranslationTimelineFields(
                Text: sourceText, Kind: kind, Context: context, Priority: priority.ToString(),
                FocusGeneration: focusGeneration, Outcome: "already_chinese",
                Detail: $"source_language={_settings.SourceLanguage};target_language={_settings.TargetLanguage};reason=existing_chinese_script"));
            return new RequestHandle(Task.FromResult<string?>(sourceText), RequestDisposition.CacheHit,
                RequestedAtUtc: requestedAtUtc);
        }
        context = NativeIdentityContext(kind, context);
        speakerKey = (speakerKey ?? string.Empty).Trim();
        speakerDisplay = TextIdentity.Canonicalize(speakerDisplay ?? string.Empty);
        nodeId = (nodeId ?? string.Empty).Trim();
        branchPath = (branchPath ?? string.Empty).Trim();
        if (sourceText.Length == 0 || DiagnosticTextPolicy.IsDiagnosticText(sourceText))
        {
            return new RequestHandle(
                Task.FromResult<string?>(null),
                RequestDisposition.Stopped,
                RequestedAtUtc: requestedAtUtc);
        }

        _progress.Observe(kind, context, sourceText);
        var key = TranslationCache.Key(
            _settings.SourceLanguage,
            _settings.TargetLanguage,
            kind,
            context,
            sourceText);
        var textId = TextIdFromKey(key);
        var traceId = Guid.NewGuid().ToString("N");
        _timeline?.Record(
            "request_received",
            new TranslationTimelineFields(
                TraceId: traceId,
                TextId: textId,
                Text: sourceText,
                Kind: kind,
                Context: context,
                Source: branchPath,
                Node: nodeId,
                Priority: priority.ToString(),
                FocusGeneration: focusGeneration));

        CachedTranslation? existingTranslation = null;
        if (TryReuseSpeakerState(kind,context,sourceText,admissionCancellationToken,out var cached)
            || TryReuseUiName(kind,context,sourceText,admissionCancellationToken,out cached)
            || _cache.TryGetEntry(
                _settings.SourceLanguage,
                _settings.TargetLanguage,
                kind,
                context,
                sourceText,
                out cached)
            || TryAdapterDraft(kind, context, sourceText, out cached)
            || TryReuseRuntimeUi(kind, context, sourceText, admissionCancellationToken, out cached))
        {
            Interlocked.Increment(ref _cacheHits);
            if (cached.Quality >= RequiredResultQuality)
            {
                ReportCounts("缓存命中");
                _timeline?.Record(
                    "cache_hit",
                    new TranslationTimelineFields(
                        TraceId: traceId,
                        TextId: textId,
                        Text: sourceText,
                        Translation: cached.Text,
                        Kind: kind,
                        Context: context,
                        Priority: priority.ToString(),
                        FocusGeneration: focusGeneration,
                        Quality: cached.Quality,
                        CacheRevision: _cache.Revision,
                        DurationMs: 0,
                        Outcome: cached.Quality == TranslationResultQuality.Curated ? "shared_ui" : "terminal"));
                return new RequestHandle(
                    Task.FromResult<string?>(cached.Text),
                    RequestDisposition.CacheHit,
                    traceId,
                    textId,
                    requestedAtUtc);
            }

            // A machine draft is immediately useful to the game, but it does
            // not satisfy a provider whose terminal quality is CodexFinal.
            // Keep the exact key in SingleFlight while returning the draft to
            // the first-screen waiter without waiting for refinement.
            existingTranslation = cached;
            ReportCounts("机翻草稿命中，已排队润色");
            _timeline?.Record(
                "cache_hit",
                new TranslationTimelineFields(
                    TraceId: traceId,
                    TextId: textId,
                    Text: sourceText,
                    Translation: cached.Text,
                    Kind: kind,
                    Context: context,
                    Priority: priority.ToString(),
                    FocusGeneration: focusGeneration,
                    Quality: cached.Quality,
                    CacheRevision: _cache.Revision,
                    DurationMs: 0,
                    Outcome: "draft_needs_refinement"));
        }

        if (_rejectedRequests.Contains(RejectedTranslationRequests.Identity(key)))
        {
            _timeline?.Record("request_rejected", new TranslationTimelineFields(
                TraceId: traceId, TextId: textId, Text: sourceText, Kind: kind, Context: context,
                Outcome: "previous_batch_rejection", Detail: "本会话已拒绝相同文本，未再次提交；重启翻译可重试。"));
            return new RequestHandle(Task.FromResult<string?>(existingTranslation?.Text),
                existingTranslation is null ? RequestDisposition.Rejected : RequestDisposition.CacheHit,
                traceId, textId, requestedAtUtc);
        }

        if (IsProviderCircuitOpen)
        {
            if (existingTranslation is { } availableDraft)
            {
                return new RequestHandle(
                    Task.FromResult<string?>(availableDraft.Text),
                    RequestDisposition.CacheHit,
                    traceId,
                    textId,
                    requestedAtUtc);
            }

            return new RequestHandle(
                Task.FromResult<string?>(null),
                RequestDisposition.Stopped,
                traceId,
                textId,
                requestedAtUtc);
        }

        _initialCacheMissObserved?.Invoke(sourceText);

        RequestHandle joinedHandle;
        lock (_focusScheduleGate)
        {
            // Catalog cancellation is published before ResetProjectBackground
            // takes this same gate. A producer already inside RequestWithState
            // must not re-create an old owner after that reset drained pending.
            if (admissionCancellationToken.IsCancellationRequested)
            {
                _timeline?.Record("request_cancelled_before_admission", new TranslationTimelineFields(
                    TraceId: traceId, TextId: textId, Text: sourceText, Kind: kind,
                    Context: context, Source: branchPath, Node: nodeId,
                    Priority: priority.ToString(), Outcome: "catalog_producer_cancelled"));
                return new RequestHandle(Task.FromResult<string?>(null), RequestDisposition.Stopped,
                    traceId, textId, requestedAtUtc);
            }
            // Dispose can start after the optimistic entry check above. Do not
            // let a late request become a new dictionary owner after shutdown
            // has already drained the then-current pending set.
            if (Volatile.Read(ref _accepting) == 0 || _shutdown.IsCancellationRequested)
            {
                return new RequestHandle(
                    Task.FromResult<string?>(null),
                    RequestDisposition.Stopped,
                    traceId,
                    textId,
                    requestedAtUtc);
            }

            if (priority != RequestPriority.Background)
            {
                var currentGeneration = Volatile.Read(ref _focusGeneration);
                focusGeneration = focusGeneration > 0
                    ? focusGeneration
                    : currentGeneration;
                if (focusGeneration < currentGeneration)
                {
                    return new RequestHandle(
                        Task.FromResult<string?>(null),
                        RequestDisposition.Stopped,
                        traceId,
                        textId,
                        requestedAtUtc);
                }
            }
            else
            {
                if (IsColdBackgroundSuspended)
                    return new RequestHandle(Task.FromResult<string?>(existingTranslation?.Text),
                        existingTranslation is null ? RequestDisposition.Stopped : RequestDisposition.CacheHit,
                        traceId, textId, requestedAtUtc);
                focusGeneration = 0;
            }

            var candidate = new PendingItem(
                kind,
                sourceText,
                context,
                speakerKey,
                speakerDisplay,
                nodeId,
                branchPath,
                traceId,
                textId,
                requestedAtUtc,
                priority,
                focusGeneration,
                existingTranslation,
                new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously));
            candidate.CatalogContext = catalogContext;
            var pending = _pending.GetOrAdd(key, candidate);

            if (ReferenceEquals(pending, candidate))
            {
                // Close the cache-miss -> prior generation completes -> new
                // GetOrAdd window. A streamed result may have reached the cache
                // immediately before this generation became the dictionary owner.
                if (_cache.TryGetEntry(
                        _settings.SourceLanguage,
                        _settings.TargetLanguage,
                        kind,
                        context,
                        sourceText,
                        out cached))
                {
                    Interlocked.Increment(ref _cacheHits);
                    if (cached.Quality >= RequiredResultQuality)
                    {
                        Complete(key, candidate, cached.Text);
                        ReportCounts("缓存二次命中");
                        return new RequestHandle(
                            candidate.Completion.Task,
                            RequestDisposition.CacheHit,
                            traceId,
                            textId,
                            requestedAtUtc);
                    }

                    candidate.SeedExistingTranslation(cached);
                }

                EnsureEnqueued(Snapshot(key, candidate));
                _timeline?.Record(
                    "queue_enqueued",
                    TimelineFields(
                        candidate,
                        priority: candidate.Priority,
                        outcome: existingTranslation.HasValue || candidate.ExistingQuality.HasValue
                            ? "refinement"
                            : "new"));

                return new RequestHandle(
                    candidate.Completion.Task,
                    existingTranslation.HasValue || candidate.ExistingQuality.HasValue
                        ? RequestDisposition.CacheHit
                        : RequestDisposition.Queued,
                    traceId,
                    textId,
                    requestedAtUtc);
            }

            if (catalogContext is not null) pending.CatalogContext ??= catalogContext;
            if (pending.AddInterest(priority, focusGeneration))
            {
                // Channels cannot remove an older copy. The immutable schedule
                // version on each queued copy makes it harmless while this new
                // copy moves to the correct foreground lane.
                EnsureEnqueued(Snapshot(key, pending));
            }

            joinedHandle = new RequestHandle(
                pending.Completion.Task,
                RequestDisposition.JoinedPending,
                traceId,
                pending.TextId,
                requestedAtUtc);
            _timeline?.Record(
                "queue_joined",
                TimelineFields(
                    pending,
                    priority: priority,
                    traceId: traceId,
                    relatedTraceId: pending.TraceId,
                    outcome: "singleflight",
                    detail: "joinedAtUtc=" + requestedAtUtc.ToString("O")));
        }
        return joinedHandle;
    }

    internal bool PromotePriority(
        string kind,
        string sourceText,
        string context = "")
    {
        sourceText = TextIdentity.Canonicalize(sourceText ?? string.Empty);
        context = TranslationCache.IdentityContext(kind, context);
        if (sourceText.Length == 0)
        {
            return false;
        }

        var key = TranslationCache.Key(
            _settings.SourceLanguage,
            _settings.TargetLanguage,
            kind,
            context,
            sourceText);
        string branch, node;
        lock (_focusScheduleGate)
        {
            if (!_pending.TryGetValue(key, out var pending))
            {
                return false;
            }

            if (pending.AddInterest(
                    RequestPriority.Live,
                    Volatile.Read(ref _focusGeneration)))
            {
                EnsureEnqueued(Snapshot(key, pending));
            }
            branch = pending.BranchPath;
            node = pending.NodeId;
        }
        PrioritizeVisible(kind, sourceText, branch, node);
        PreemptProjectBackground();
        return true;
    }

    internal void AdvanceFocusGeneration(long newGeneration, IEnumerable<string>? retainedTextIds = null,
        bool preserveRetainedPriority = false, bool discardObsoleteResults = false,
        bool invalidateBackground = false, CancellationTokenSource? cancelAdmission = null,
        Action? publishFocusContext = null)
    {
        if (newGeneration < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newGeneration));
        }

        SignalPlaybackActivity();

        ActiveBatchAttempt[] obsoleteAttempts;
        var invalidated = 0;
        var preservedBackground = 0;
        var retained = retainedTextIds?.ToHashSet(StringComparer.Ordinal);
        lock (_focusScheduleGate)
        {
            var currentGeneration = Volatile.Read(ref _focusGeneration);
            if (invalidateBackground) newGeneration = Math.Max(newGeneration, currentGeneration + 1);
            if (newGeneration <= currentGeneration)
            {
                return;
            }

            Volatile.Write(ref _focusGeneration, newGeneration);
            // Runtime native-language metadata and obsolete-attempt marks share
            // this publication gate, so no old result can slip between them.
            publishFocusContext?.Invoke();
            foreach (var pair in _pending.ToArray())
            {
                var item = pair.Value;
                if (retained?.Contains(item.TextId) == true)
                {
                    var priority = preserveRetainedPriority ? RequestPriority.Lookahead : RequestPriority.Live;
                    if (item.AddInterest(priority, newGeneration)) EnsureEnqueued(Snapshot(pair.Key, item));
                    continue;
                }
                if (!invalidateBackground && item.Priority == RequestPriority.Background
                    || item.FocusGeneration >= newGeneration)
                {
                    continue;
                }

                if (!invalidateBackground && !IsColdBackgroundSuspended && item.DemoteToBackground())
                {
                    preservedBackground++;
                    _timeline?.Record(
                        "queue_cancelled",
                        TimelineFields(
                            item,
                            priority: RequestPriority.Background,
                            outcome: "demoted_to_background",
                            detail: "reanchorGeneration=" + newGeneration));
                    EnsureEnqueued(Snapshot(pair.Key, item));
                }
                else
                {
                    invalidated++;
                    _timeline?.Record(
                        "queue_cancelled",
                        TimelineFields(
                            item,
                            outcome: "obsolete_focus_generation",
                            detail: "reanchorGeneration=" + newGeneration));
                    Complete(pair.Key, item, null);
                }
            }

            // Preserve exact current-screen overlap instead of cancelling a
            // request that is already translating the newly confirmed screen.
            foreach (var attempt in _activeBatches.Values.Where(attempt =>
                         retained is not null && attempt.Items.Any(item => retained.Contains(item.TextId))))
                attempt.RetainFocus(newGeneration);
            obsoleteAttempts = _activeBatches.Values
                .Where(attempt => attempt.Priority == RequestPriority.Background
                    ? (invalidateBackground || IsColdBackgroundSuspended) && !(retained is not null && attempt.Items.Any(item => retained.Contains(item.TextId)))
                    : attempt.FocusGeneration < newGeneration)
                .Distinct()
                .ToArray();
            // Publication uses this same gate. Mark every obsolete attempt
            // before releasing it; cancellation callbacks run outside the
            // gate and may block before the next attempt is cancelled.
            if (discardObsoleteResults)
                foreach (var attempt in obsoleteAttempts) attempt.MarkFocusInvalidated(discardResults: true);
            if (cancelAdmission is not null)
            {
                // CancelAsync publishes the producer's cancellation flag here,
                // but runs external callbacks outside this publication gate.
                // No callback can delay invalidating another old provider.
                try { _ = ObserveAdmissionCancellationAsync(cancelAdmission.CancelAsync()); }
                catch (ObjectDisposedException) { }
            }
        }

        foreach (var attempt in obsoleteAttempts)
        {
            attempt.InvalidateFocus(discardResults: discardObsoleteResults, asynchronousCancellation: invalidateBackground);
        }

        _timeline?.Record(
            "focus_reanchor",
            new TranslationTimelineFields(
                FocusGeneration: newGeneration,
                Outcome: "old_foreground_invalidated",
                Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["invalidatedItems"] = invalidated,
                    ["preservedBackgroundItems"] = preservedBackground,
                    ["cancelledBatches"] = obsoleteAttempts.Length,
                }));

        if (invalidated > 0 || preservedBackground > 0 || obsoleteAttempts.Length > 0)
        {
            StatusChanged?.Invoke(
                $"画面聚焦代次已切换到 {newGeneration}。\n" +
                $"状态：已废弃旧前台 {invalidated} 条，保留后台兴趣 {preservedBackground} 条，取消在途旧批 {obsoleteAttempts.Length} 个。");
        }
    }

    private static async Task ObserveAdmissionCancellationAsync(Task cancellation)
    {
        try { await cancellation.ConfigureAwait(false); }
        catch (AggregateException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Extends a short background-admission lease whenever the game reports
    /// playback movement. During a seek this is refreshed by every progress
    /// update, so helper lanes cannot consume a cold batch in the debounce gap
    /// between invalidating the old horizon and publishing the final anchor.
    /// </summary>
    internal void SignalPlaybackActivity(TimeSpan? holdDuration = null)
    {
        var duration = holdDuration ?? DefaultPlaybackActivityHold;
        if (duration <= TimeSpan.Zero)
        {
            return;
        }

        var holdUntil = DateTime.UtcNow.Add(duration).Ticks;
        lock (_focusScheduleGate)
        {
            var current = Volatile.Read(ref _backgroundHoldUntilUtcTicks);
            if (current < holdUntil)
            {
                Volatile.Write(ref _backgroundHoldUntilUtcTicks, holdUntil);
            }
        }
    }

    internal bool IsColdBackgroundSuspended => Volatile.Read(ref _coldBackgroundSuspended) != 0;

    /// <summary>
    /// A runtime with a playback source uses its bounded anchor horizon, not the
    /// unrelated catalog order. Use the existing admission/cancellation gates so
    /// detached draft/refinement lifetimes are reclaimed together with their batch.
    /// This is session-scoped; standalone catalog translation retains its old policy.
    /// </summary>
    internal void SuspendColdBackground()
    {
        ActiveBatchAttempt[] obsolete;
        lock (_focusScheduleGate)
        {
            if (Volatile.Read(ref _projectPretranslationEnabled) != 0) return;
            if (Interlocked.Exchange(ref _coldBackgroundSuspended, 1) != 0) return;
            // This session will not resume the unrelated catalog queue. Retire
            // dormant owners instead of leaving their waiters/counts hanging;
            // a later visible/lookahead lookup can create the exact key again.
            foreach (var pair in _pending.ToArray())
                if (pair.Value.Priority == RequestPriority.Background) Complete(pair.Key, pair.Value, null);
            obsolete = _activeBatches.Values.Where(attempt => attempt.Priority == RequestPriority.Background
                && !attempt.HasLiveInterest).ToArray();
        }
        foreach (var attempt in obsolete) attempt.InvalidateFocus();
    }

    internal string TextId(string kind, string text, string context = "")
    {
        text = TextIdentity.Canonicalize(text ?? string.Empty);
        context = NativeIdentityContext(kind, context);
        var key = TranslationCache.Key(
            _settings.SourceLanguage,
            _settings.TargetLanguage,
            kind,
            context,
            text);
        return TextIdFromKey(key);
    }

    private static string TextIdFromKey(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))
            .ToLowerInvariant()[..24];

    private static TranslationTimelineFields TimelineFields(
        PendingItem item,
        RequestPriority? priority = null,
        long? focusGeneration = null,
        long? batchNumber = null,
        int? lane = null,
        long? durationMs = null,
        long? queueWaitMs = null,
        string? provider = null,
        TranslationResultQuality? quality = null,
        long? cacheRevision = null,
        string? translation = null,
        string? outcome = null,
        string? detail = null,
        IReadOnlyDictionary<string, long>? counts = null,
        string? traceId = null,
        string? relatedTraceId = null) => new(
        TraceId: traceId ?? item.TraceId,
        RelatedTraceId: relatedTraceId,
        TextId: item.TextId,
        Text: item.SourceText,
        Translation: translation,
        Kind: item.Kind,
        Context: item.Context,
        Source: item.BranchPath,
        Node: item.NodeId,
        Priority: (priority ?? item.Priority).ToString(),
        FocusGeneration: focusGeneration ?? item.FocusGeneration,
        BatchNumber: batchNumber,
        Lane: lane,
        Provider: provider,
        Quality: quality,
        CacheRevision: cacheRevision,
        DurationMs: durationMs,
        QueueWaitMs: queueWaitMs,
        Outcome: outcome,
        Detail: detail,
        Counts: counts);

    private static QueuedItem Snapshot(string key, PendingItem item) => new(
        key,
        item,
        item.Priority,
        item.FocusGeneration,
        item.ScheduleVersion);

    private ChannelWriter<QueuedItem> RequestWriter(RequestPriority priority) => priority switch
    {
        RequestPriority.Live => _liveQueue.Writer,
        RequestPriority.Lookahead => _lookaheadQueue.Writer,
        _ => _backgroundQueue.Writer,
    };

    private bool TryEnqueue(QueuedItem queued)
    {
        var writer = RequestWriter(queued.Priority);
        Interlocked.Increment(ref _queuedCount);
        if (writer.TryWrite(queued))
        {
            return true;
        }

        Interlocked.Decrement(ref _queuedCount);
        return false;
    }

    private void EnsureEnqueued(QueuedItem queued)
    {
        if (TryEnqueue(queued))
        {
            return;
        }

        _ = EnqueueAfterBackpressureAsync(queued);
    }

    private async Task EnqueueAfterBackpressureAsync(QueuedItem queued)
    {
        try
        {
            if (!await EnqueueAsync(queued, _pipelineCancellation.Token))
            {
                Complete(queued.Key, queued.Item, null);
            }
        }
        catch (Exception exception) when (exception is ChannelClosedException
                                          or OperationCanceledException
                                          or ObjectDisposedException)
        {
            Complete(queued.Key, queued.Item, null);
        }
    }

    private async ValueTask<bool> EnqueueAsync(
        QueuedItem queued,
        CancellationToken cancellationToken)
    {
        var writer = RequestWriter(queued.Priority);
        Interlocked.Increment(ref _queuedCount);
        try
        {
            await writer.WriteAsync(queued, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is ChannelClosedException
                                          or OperationCanceledException)
        {
            Interlocked.Decrement(ref _queuedCount);
            return false;
        }
    }

    private void ScheduleCacheSave() => _cacheSaveRequests.Writer.TryWrite(true);

    private async Task PersistCacheLoopAsync()
    {
        var reader = _cacheSaveRequests.Reader;
        while (await reader.WaitToReadAsync())
        {
            while (reader.TryRead(out _))
            {
            }

            await Task.Delay(LocalTranslationScheduling.IsLocal(_settings)
                ? LocalTranslationScheduling.CacheSaveDelay : CacheSaveDebounce);
            while (reader.TryRead(out _))
            {
            }

            await FlushCacheAsync("增量缓存写盘失败");
        }
    }

    private async Task FlushCacheAsync(string failurePrefix)
    {
        var startedAt = DateTimeOffset.UtcNow;
        try
        {
            var save = await _cache.SavePendingWithResultAsync(CancellationToken.None);
            _timeline?.Record(
                "cache_flush",
                new TranslationTimelineFields(
                    CacheRevision: save.Revision,
                    DurationMs: ElapsedMilliseconds(startedAt, DateTimeOffset.UtcNow),
                    Outcome: save.Saved ? "saved" : "no_changes",
                    Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                    {
                        ["entries"] = save.EntryCount,
                    }));
        }
        catch (Exception exception)
        {
            _timeline?.Record(
                "cache_flush",
                new TranslationTimelineFields(
                    CacheRevision: _cache.Revision,
                    DurationMs: ElapsedMilliseconds(startedAt, DateTimeOffset.UtcNow),
                    Outcome: "failed",
                    Detail: ShortError(exception.Message),
                    Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                    {
                        ["entries"] = _cache.Count,
                    }));
            StatusChanged?.Invoke(
                failurePrefix + "。\n" +
                "状态：已接受的译文仍在内存中，将在下一次保存或停止时重试。\n" +
                "错误：" + exception.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cache.TranslationPublished-=OnSpeakerPublished;
        Interlocked.Exchange(ref _accepting, 0);
        _liveQueue.Writer.TryComplete();
        _lookaheadQueue.Writer.TryComplete();
        _backgroundQueue.Writer.TryComplete();
        _shutdown.Cancel();
        try
        {
            await Task.WhenAll(_workers.Concat(_producers).Append(DrainChapterRoute()));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            // Fast workers can retire while their bounded refinement batches
            // still own callbacks and cache writes. Drain those before closing
            // the saver or disposing any provider/cancellation source.
            try
            {
                await Task.WhenAll(_batchLifetimes.Values.ToArray());
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                StatusChanged?.Invoke("停止时后台批次已回收：" + ShortError(exception.Message));
            }
            foreach (var pair in _pending)
            {
                Complete(pair.Key, pair.Value, null);
            }

            try
            {
                _cacheSaveRequests.Writer.TryComplete();
                await _cacheSaver;
                await FlushCacheAsync("停止翻译时缓存写盘失败");
                if (_provider is IAsyncDisposable asyncDisposableProvider)
                {
                    await asyncDisposableProvider.DisposeAsync();
                }
            }
            finally
            {
                _progress.Dispose();
                _pipelineCancellation.Dispose();
                _providerCircuitCancellation.Dispose();
                _shutdown.Dispose();
                _backgroundRefinementSlots.Dispose();
            }
        }
    }

    private async Task ProduceBatchesAsync(RequestPriority priority)
    {
        var reader = priority switch
        {
            RequestPriority.Live => _liveQueue.Reader,
            RequestPriority.Lookahead => _lookaheadQueue.Reader,
            _ => _backgroundQueue.Reader,
        };
        var writer = priority switch
        {
            RequestPriority.Live => _liveBatches.Writer,
            RequestPriority.Lookahead => _lookaheadBatches.Writer,
            _ => _backgroundBatches.Writer,
        };
        var maximumItems = MaximumBatchSize;
        var maximumUtf8Bytes = long.MaxValue;
        if (_provider is ITranslationProviderCapacity capacity)
        {
            if (capacity.MaximumBatchItems > 0)
            {
                maximumItems = Math.Min(MaximumBatchSize, capacity.MaximumBatchItems);
            }

            if (capacity.MaximumBatchUtf8Bytes > 0)
            {
                maximumUtf8Bytes = capacity.MaximumBatchUtf8Bytes;
            }
        }

        QueuedItem? deferredItem = null;
        try
        {
            while (true)
            {
                QueuedItem? firstItem;
                var shouldCollect = deferredItem is null;
                if (deferredItem is not null)
                {
                    firstItem = deferredItem;
                    deferredItem = null;
                }
                else
                {
                    if (!await reader.WaitToReadAsync(_pipelineCancellation.Token))
                    {
                        break;
                    }

                    if (!reader.TryRead(out firstItem))
                    {
                        continue;
                    }

                    Interlocked.Decrement(ref _queuedCount);
                }

                if (firstItem is null || !IsCurrent(firstItem))
                {
                    continue;
                }

                if (firstItem.Priority != priority)
                {
                    if (!await EnqueueAsync(
                            Snapshot(firstItem.Key, firstItem.Item),
                            _pipelineCancellation.Token))
                    {
                        Complete(firstItem.Key, firstItem.Item, null);
                    }
                    continue;
                }

                var groupLimit = Math.Min(maximumItems, LocalTranslationScheduling.IsLocal(_settings)
                    ? (_submitChapter is null ? 4 : LocalTranslationScheduling.BatchSize(_settings, priority)) : priority switch
                {
                    RequestPriority.Live => MaximumLiveBatchSize,
                    RequestPriority.Lookahead => MaximumLookaheadBatchSize,
                    _ => MaximumBackgroundBatchSize,
                });

                var items = new List<QueuedItem>(groupLimit) { firstItem };
                var estimatedUtf8Bytes = BatchEnvelopeUtf8Bytes + EstimatePendingItemUtf8Bytes(firstItem);
                // Wait briefly only when this is the tail of the currently
                // visible queue. A populated queue already has enough work to
                // fill a micro-batch, so delaying every full slice would add
                // avoidable seconds to a large catalog backlog.
                if (shouldCollect && (_submitChapter is not null
                    ? priority != RequestPriority.Background || !reader.TryPeek(out _)
                    : !reader.TryPeek(out _) && !LocalTranslationScheduling.IsLocal(_settings)))
                {
                    await Task.Delay(
                        priority == RequestPriority.Background && _submitChapter is null ? BatchDelay : LiveBatchDelay,
                        _pipelineCancellation.Token);
                }

                while (items.Count < groupLimit && reader.TryRead(out var queued))
                {
                    Interlocked.Decrement(ref _queuedCount);
                    if (!IsCurrent(queued))
                    {
                        continue;
                    }

                    if (queued.Priority != priority)
                    {
                        if (!await EnqueueAsync(
                                Snapshot(queued.Key, queued.Item),
                                _pipelineCancellation.Token))
                        {
                            Complete(queued.Key, queued.Item, null);
                        }
                        continue;
                    }

                    // Existing deferred admission preserves FIFO and focus
                    // priority while keeping independent game roles separate.
                    if (queued.FocusGeneration != firstItem.FocusGeneration
                        || queued.Item.Kind != firstItem.Item.Kind
                        || ProviderKind(queued.Item) != ProviderKind(firstItem.Item))
                    {
                        deferredItem = queued;
                        break;
                    }

                    var itemBytes = EstimatePendingItemUtf8Bytes(queued);
                    if (maximumUtf8Bytes < long.MaxValue
                        && estimatedUtf8Bytes + itemBytes > maximumUtf8Bytes)
                    {
                        deferredItem = queued;
                        break;
                    }

                    items.Add(queued);
                    estimatedUtf8Bytes += itemBytes;
                }

                var batchNumber = Interlocked.Increment(ref _batchSequence);
                var formedAtUtc = DateTimeOffset.UtcNow;
                _timeline?.Record(
                    "batch_formed",
                    new TranslationTimelineFields(
                        Priority: priority.ToString(),
                        FocusGeneration: firstItem.FocusGeneration,
                        BatchNumber: batchNumber,
                        Provider: _provider.DisplayName,
                        Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                        {
                            ["items"] = items.Count,
                            ["estimatedUtf8Bytes"] = estimatedUtf8Bytes,
                            ["pending"] = _pending.Count,
                            ["queued"] = QueuedCount,
                        }));
                foreach (var item in items)
                {
                    _timeline?.Record(
                        "queue_dequeued",
                        TimelineFields(
                            item.Item,
                            priority: priority,
                            focusGeneration: item.FocusGeneration,
                            batchNumber: batchNumber,
                            queueWaitMs: ElapsedMilliseconds(item.Item.RequestedAtUtc, formedAtUtc),
                            provider: _provider.DisplayName,
                            outcome: "batched"));
                }
                await writer.WriteAsync(
                    new TranslationBatch(
                        batchNumber,
                        priority,
                        firstItem.FocusGeneration,
                        items),
                    _pipelineCancellation.Token);
            }
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private async Task ConsumeBatchesAsync(int laneNumber)
    {
        var cancellationToken = _pipelineCancellation.Token;
        while (true)
        {
            await WaitForActiveLaneAsync(laneNumber, cancellationToken);
            var batch = await ReadNextBatchAsync(laneNumber, cancellationToken);
            if (batch is null)
            {
                break;
            }

            if (laneNumber > EffectiveParallelism)
            {
                await RequeueBatchAsync(batch, cancellationToken);
                continue;
            }

            var firstStageCompleted = _provider is IStagedTranslationProvider
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                : null;
            var lifetime = TranslateBatchAsync(
                batch.Items,
                batch.Priority,
                batch.FocusGeneration,
                batch.Number,
                laneNumber,
                cancellationToken,
                firstStageCompleted);
            _batchLifetimes[batch.Number] = lifetime;
            _ = ObserveBatchLifetimeAsync(batch.Number, lifetime);
            if (firstStageCompleted is not null)
            {
                await Task.WhenAny(lifetime, firstStageCompleted.Task);
            }
            else
            {
                await lifetime;
            }
        }
    }

    private async Task ObserveBatchLifetimeAsync(long batchNumber, Task lifetime)
    {
        try
        {
            await lifetime;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            StatusChanged?.Invoke("后台批次已结束：" + ShortError(exception.Message));
        }
        finally
        {
            _batchLifetimes.TryRemove(batchNumber, out _);
        }
    }

    private async Task<TranslationBatch?> ReadNextBatchAsync(
        int laneNumber,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var singleLane = EffectiveParallelism <= 1;
            // Lane one remains permanently reserved for the playback head.
            // Extra lanes help drain the same live/lookahead horizon before
            // they are allowed to spend capacity on cold catalog work.
            const bool foregroundLane = true;
            var backgroundLane = singleLane || laneNumber > 1;

            if (foregroundLane && _liveBatches.Reader.TryRead(out var live))
            {
                return live;
            }

            if (foregroundLane && HasUnclaimedWork(RequestPriority.Live))
            {
                await Task.Delay(PriorityQueuePollDelay, cancellationToken);
                continue;
            }

            if (foregroundLane && _lookaheadBatches.Reader.TryRead(out var lookahead))
            {
                return lookahead;
            }

            if (HasUnclaimedWork(RequestPriority.Lookahead))
            {
                await Task.Delay(PriorityQueuePollDelay, cancellationToken);
                continue;
            }

            TranslationBatch? background = null;
            bool foregroundActive;
            bool backgroundHeld;
            lock (_focusScheduleGate)
            {
                // Linearize foreground admission and background dequeue. A
                // foreground request that already owns this gate always wins;
                // one admitted immediately afterwards observes that this
                // background batch had already started while the horizon was
                // empty.
                foregroundActive = HasForegroundWork();
                backgroundHeld = IsBackgroundAdmissionHeld();
                if (!foregroundActive && !backgroundHeld && backgroundLane)
                {
                    _backgroundBatches.Reader.TryRead(out background);
                }
            }

            // A foreground batch that is already claimed still represents an
            // under-filled playback buffer. Keep newly-free helper lanes idle
            // until it completes instead of letting them drift into distant
            // catalog work. When a playback source is established, the same
            // admission gate remains closed and old cold lifetimes are cancelled.
            if (foregroundActive || backgroundHeld)
            {
                await Task.Delay(PriorityQueuePollDelay, cancellationToken);
                continue;
            }

            if (background is not null)
            {
                return background;
            }

            var foregroundCompleted = !foregroundLane
                                      || (_liveBatches.Reader.Completion.IsCompleted
                                          && _lookaheadBatches.Reader.Completion.IsCompleted);
            var backgroundCompleted = !backgroundLane
                                      || _backgroundBatches.Reader.Completion.IsCompleted;
            if (foregroundCompleted && backgroundCompleted)
            {
                return null;
            }

            // A short bounded poll avoids leaving abandoned WaitToReadAsync
            // registrations behind when another queue wins Task.WhenAny. It
            // also re-checks 429 lane reduction quickly without busy-spinning.
            await Task.Delay(PriorityQueuePollDelay, cancellationToken);
        }
    }

    private bool HasUnclaimedWork(RequestPriority priority) => _pending.Values.Any(
        item => item.Priority == priority && !item.IsClaimed);

    private bool HasForegroundWork() => _pending.Values.Any(
        item => item.Priority is RequestPriority.Live or RequestPriority.Lookahead
                && (_provider is not IStagedTranslationProvider || !item.Completion.Task.IsCompleted));

    private bool IsBackgroundAdmissionHeld() =>
        IsColdBackgroundSuspended || DateTime.UtcNow.Ticks < Volatile.Read(ref _backgroundHoldUntilUtcTicks);

    private async Task WaitForActiveLaneAsync(
        int laneNumber,
        CancellationToken cancellationToken)
    {
        if (laneNumber <= EffectiveParallelism)
        {
            return;
        }

        // Parallelism only decreases during this coordinator session. A lane
        // disabled by a rate limit therefore sleeps until shutdown instead of
        // consuming a batch that an active lane can process.
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private async Task RequeueBatchAsync(
        TranslationBatch batch,
        CancellationToken cancellationToken)
    {
        foreach (var queued in batch.Items)
        {
            queued.Item.ReleaseClaim();
            if (!IsPending(queued.Key, queued.Item))
            {
                continue;
            }

            if (!await EnqueueAsync(
                    Snapshot(queued.Key, queued.Item),
                    cancellationToken))
            {
                Complete(queued.Key, queued.Item, null);
            }
        }
    }

    private bool IsCurrent(QueuedItem queued) =>
        IsPending(queued.Key, queued.Item)
        && queued.ScheduleVersion == queued.Item.ScheduleVersion;

    private bool IsPending(string key, PendingItem item) =>
        _pending.TryGetValue(key, out var current)
        && ReferenceEquals(current, item);

    private bool CanDeliverAttempt(
        ProtectedPendingItem protectedItem,
        RequestPriority batchPriority,
        long focusGeneration,
        ActiveBatchAttempt batchAttempt)
    {
        if (!IsPending(protectedItem.Key, protectedItem.Item)
            || batchAttempt.IsRequeueRequested)
        {
            return false;
        }

        if (protectedItem.ScheduleVersion == protectedItem.Item.ScheduleVersion)
        {
            return true;
        }

        // A claimed background request remains the exact-key SingleFlight
        // owner when it is promoted, even when it belongs to a larger batch.
        // Lane one joins that exact work instead of cancelling lane two/three
        // or submitting a duplicate provider request.
        if (batchPriority == RequestPriority.Background)
        {
            return true;
        }

        // Lookahead -> Live within one focus generation is only a priority
        // change on the same dedicated foreground lane. A generation change,
        // including demote-to-background then promote again, cannot pass.
        return protectedItem.Item.FocusGeneration == batchAttempt.FocusGeneration;
    }

    private bool CompleteFailedAttemptIfCurrent(
        IReadOnlyList<ProtectedPendingItem> protectedItems,
        RequestPriority batchPriority,
        long focusGeneration,
        ActiveBatchAttempt batchAttempt)
    {
        lock (_focusScheduleGate)
        {
            var stillPending = protectedItems
                .Where(value => IsPending(value.Key, value.Item))
                .ToArray();
            if (stillPending.Any(value => !CanDeliverAttempt(
                    value,
                    batchPriority,
                    focusGeneration,
                    batchAttempt)))
            {
                return false;
            }

            foreach (var value in stillPending)
            {
                _progress.MarkUnresolved(value.Key);
                Complete(value.Key, value.Item, null);
            }

            return true;
        }
    }

    private long EstimatePendingItemUtf8Bytes(QueuedItem queued)
    {
        if (!IsCurrent(queued))
        {
            return 0;
        }

        var item = queued.Item;
        var protectedText = RenPyTextProtector.Protect(item.SourceText, _cache.UsesRpgMakerTextSyntax).Text;
        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new TranslationRequestItem(
                   "599",
                   item.Kind,
                   protectedText,
                   item.Context,
                   item.SpeakerKey,
                   item.SpeakerDisplay,
                   item.NodeId,
                   item.BranchPath)).LongLength
               + 1;
    }

    private async Task TranslateBatchAsync(
        IReadOnlyList<QueuedItem> queuedItems,
        RequestPriority batchPriority,
        long focusGeneration,
        long batchNumber,
        int laneNumber,
        CancellationToken cancellationToken,
        TaskCompletionSource? firstStageCompleted = null)
    {
        if (laneNumber > EffectiveParallelism)
        {
            await RequeueBatchAsync(
                new TranslationBatch(
                    batchNumber,
                    batchPriority,
                    focusGeneration,
                    queuedItems),
                cancellationToken);
            return;
        }

        var active = new List<QueuedItem>(queuedItems.Count);
        foreach (var queued in queuedItems)
        {
            QueuedItem? newestSchedule = null;
            var completedFromCache = false;
            lock (_focusScheduleGate)
            {
                if (!IsCurrent(queued))
                {
                    continue;
                }

                if (queued.Item.Priority != batchPriority)
                {
                    // The item changed route after this immutable batch was
                    // made. Capture the newest schedule while the route is
                    // stable, then enqueue it outside the gate.
                    newestSchedule = Snapshot(queued.Key, queued.Item);
                }
                else if (_cache.TryGetEntry(
                             _settings.SourceLanguage,
                             _settings.TargetLanguage,
                             queued.Item.Kind,
                             queued.Item.Context,
                             queued.Item.SourceText,
                             out var cached)
                         && cached.Quality >= RequiredResultQuality)
                {
                    // A cancelled provider may finish late and populate only
                    // the cache. The current schedule consumes that value here
                    // instead of sending the exact text a second time.
                    Interlocked.Increment(ref _cacheHits);
                    Complete(queued.Key, queued.Item, cached.Text);
                    completedFromCache = true;
                }
                else
                {
                    if (cached.Text is not null)
                    {
                        queued.Item.SeedExistingTranslation(cached);
                    }

                    if (queued.Item.TryClaim())
                    {
                        active.Add(queued);
                    }
                }
            }

            if (completedFromCache)
            {
                ReportCounts("重排后缓存命中");
                continue;
            }

            if (newestSchedule is not null)
            {
                if (!await EnqueueAsync(
                        newestSchedule,
                        cancellationToken))
                {
                    Complete(queued.Key, queued.Item, null);
                }
            }
        }

        if (active.Count == 0)
        {
            return;
        }

        var batchStartedAt = DateTimeOffset.Now;
        _timeline?.Record(
            "batch_started",
            new TranslationTimelineFields(
                Priority: batchPriority.ToString(),
                FocusGeneration: focusGeneration,
                BatchNumber: batchNumber,
                Lane: laneNumber,
                Provider: _provider.DisplayName,
                Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["items"] = active.Count,
                    ["pending"] = _pending.Count,
                    ["queued"] = QueuedCount,
                }));
        ReportBatchPhase(
            laneNumber,
            batchNumber,
            "已组成批次，正在保护 Ren'Py 控制符并构建请求",
            active.Count,
            batchStartedAt);

        var protectedItems = active.Select((value, index) => new ProtectedPendingItem(
            value.Key,
            value.Item,
            value.ScheduleVersion,
            index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            RenPyTextProtector.Protect(value.Item.SourceText, _cache.UsesRpgMakerTextSyntax,
                renPySyntax: _cache.UsesRenPySyntax))).ToArray();

        var ownsRefinementSlot = _provider is IStagedTranslationProvider
                                 && _backgroundRefinementSlots.Wait(0);
        var batchAttempt = new ActiveBatchAttempt(
            batchPriority,
            focusGeneration,
            active.Select(value => value.Item).ToArray(),
            cancellationToken)
        {
            EnableBackgroundRefinement = ownsRefinementSlot,
            FirstStageCompleted = ownsRefinementSlot ? firstStageCompleted : null,
        };
        if (_provider is IStagedTranslationProvider && !ownsRefinementSlot)
        {
            _timeline?.Record("refinement_deferred", new TranslationTimelineFields(
                BatchNumber: batchNumber,
                Priority: batchPriority.ToString(),
                FocusGeneration: focusGeneration,
                Outcome: "bounded_refinement_capacity",
                Detail: "Fast translation continues; MachineDraft remains eligible for later refinement."));
        }
        var ownsAllPendingItems = false;
        lock (_focusScheduleGate)
        {
            if (!_activeBatches.TryAdd(batchNumber, batchAttempt))
            {
                batchAttempt.Dispose();
                if (ownsRefinementSlot)
                {
                    _backgroundRefinementSlots.Release();
                }
                throw new InvalidOperationException("翻译批次编号重复。");
            }
            // A reset can remove the claimed owners while text protection or
            // phase reporting runs outside this gate. Register and inspect the
            // exact owner identities together, so a later reset either finds
            // this attempt or the attempt already knows it is obsolete.
            ownsAllPendingItems = protectedItems.All(value => IsPending(value.Key, value.Item));
        }
        if (!ownsAllPendingItems) batchAttempt.InvalidateFocus(discardResults: true);
        // Recheck after registration: admission may have changed between the
        // worker dequeue and this point. Cancellation is outside the schedule lock.
        var currentFocus = Volatile.Read(ref _focusGeneration);
        if (batchAttempt.FocusGeneration < currentFocus && batchAttempt.Items.Any(item =>
                item.FocusGeneration == currentFocus && item.Priority == RequestPriority.Live)) batchAttempt.RetainFocus(currentFocus);
        if (batchPriority == RequestPriority.Background
            ? IsColdBackgroundSuspended && !batchAttempt.HasLiveInterest
                || Volatile.Read(ref _projectPretranslationEnabled) != 0 && HasForegroundWork()
            : batchAttempt.FocusGeneration < Volatile.Read(ref _focusGeneration))
            batchAttempt.InvalidateFocus(discardResults: batchPriority == RequestPriority.Background
                && Volatile.Read(ref _projectPretranslationEnabled) != 0);
        var requestCancellationToken = batchAttempt.Cancellation.Token;

        try
        {
            var completed = await TranslateWithRepairAsync(
                protectedItems,
                batchPriority,
                focusGeneration,
                batchAttempt,
                laneNumber,
                batchNumber,
                batchStartedAt,
                requestCancellationToken);

            if (completed.Count > 0)
            {
                ScheduleCacheSave();
                ReportBatchPhase(
                    laneNumber,
                    batchNumber,
                    $"已验证并写入缓存 {completed.Count}/{protectedItems.Length} 条，正在核对当前调度版本",
                    protectedItems.Length,
                    batchStartedAt);
                try
                {
                    // Preserve the non-streaming durability contract: those
                    // waiters complete after one batched save. Streaming
                    // waiters were already released item-by-item and are also
                    // protected by the incremental saver and final flush.
                    await _cache.SavePendingAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    StatusChanged?.Invoke(
                        $"{BatchLabel(laneNumber, batchNumber)} 批次缓存写盘失败。\n" +
                        "状态：译文已写入内存，将由增量保存器或停止流程重试。\n" +
                        "错误：" + exception.Message);
                }
            }

            var requeueCurrentSchedule = false;
            var delivered = 0;
            lock (_focusScheduleGate)
            {
                var stillPending = protectedItems
                    .Where(value => IsPending(value.Key, value.Item))
                    .ToArray();
                requeueCurrentSchedule = stillPending.Any(value =>
                    !CanDeliverAttempt(
                        value,
                        batchPriority,
                        focusGeneration,
                        batchAttempt));

                if (!requeueCurrentSchedule)
                {
                    foreach (var value in stillPending)
                    {
                        // Streaming callbacks already completed their waiter.
                        // For non-streaming providers this preserves the former
                        // durability contract: RequestAsync completes after save.
                        _progress.MarkUnresolved(value.Key);
                        Complete(
                            value.Key,
                            value.Item,
                            completed.TryGetValue(value.Id, out var translation)
                                ? translation
                                : null);
                        delivered++;
                    }
                }
            }

            if (requeueCurrentSchedule)
            {
                StatusChanged?.Invoke(
                    $"{BatchLabel(laneNumber, batchNumber)} 已失效。\n" +
                    "状态：迟到结果仅保留到缓存，当前画面队列立即按最新版本重排。");
                await RequeueBatchAsync(
                    new TranslationBatch(
                        batchNumber,
                        batchPriority,
                        focusGeneration,
                        active),
                    cancellationToken);
                return;
            }

            StatusChanged?.Invoke(
                $"{BatchLabel(laneNumber, batchNumber)} 完成。\n" +
                $"状态：本批交付 {delivered} 条，累计验证 {completed.Count}/{protectedItems.Length} 条；发送与画面应用以桥接日志和游戏回执为准。\n" +
                $"累计：新翻译 {Translated} 条｜缓存命中 {CacheHits} 次｜缓存共 {_cache.Count} 条。\n" +
                $"耗时：{FormatDuration(DateTimeOffset.Now - batchStartedAt)}｜剩余待处理 {_pending.Count} 条（队列 {QueuedCount} 条）。");
            _timeline?.Record(
                "batch_completed",
                new TranslationTimelineFields(
                    Priority: batchPriority.ToString(),
                    FocusGeneration: focusGeneration,
                    BatchNumber: batchNumber,
                    Lane: laneNumber,
                    Provider: _provider.DisplayName,
                    DurationMs: ElapsedMilliseconds(batchStartedAt, DateTimeOffset.Now),
                    Outcome: "completed",
                    Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                    {
                        ["delivered"] = delivered,
                        ["accepted"] = completed.Count,
                        ["items"] = protectedItems.Length,
                        ["pending"] = _pending.Count,
                        ["queued"] = QueuedCount,
                    }));
        }
        catch (LaneDeactivatedException)
        {
            await RequeueBatchAsync(
                new TranslationBatch(
                    batchNumber,
                    batchPriority,
                    focusGeneration,
                    active),
                cancellationToken);
        }
        catch (OperationCanceledException)
            when (batchAttempt.IsRequeueRequested
                  && !cancellationToken.IsCancellationRequested)
        {
            await RequeueBatchAsync(
                new TranslationBatch(
                    batchNumber,
                    batchPriority,
                    focusGeneration,
                    active),
                cancellationToken);
        }
        catch (TranslationProviderException exception)
            when (IsPermanentProviderFailure(exception) && IsProviderCircuitOpen)
        {
            foreach (var value in protectedItems)
            {
                Complete(value.Key, value.Item, null);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            foreach (var value in protectedItems)
            {
                Complete(value.Key, value.Item, null);
            }
        }
        catch (Exception exception)
        {
            _timeline?.Record(
                "provider_error",
                new TranslationTimelineFields(
                    Priority: batchPriority.ToString(),
                    FocusGeneration: focusGeneration,
                    BatchNumber: batchNumber,
                    Lane: laneNumber,
                    Provider: _provider.DisplayName,
                    DurationMs: ElapsedMilliseconds(batchStartedAt, DateTimeOffset.Now),
                    Outcome: exception.GetType().Name,
                    Detail: ShortError(exception.Message),
                    Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                    {
                        ["items"] = protectedItems.Length,
                    }));
            if (!CompleteFailedAttemptIfCurrent(
                    protectedItems,
                    batchPriority,
                    focusGeneration,
                    batchAttempt))
            {
                StatusChanged?.Invoke(
                    $"{BatchLabel(laneNumber, batchNumber)} 的旧调度失败。\n" +
                    "状态：该错误不释放新版画面等待项，已立即按当前版本重排。\n" +
                    "错误：" + exception.Message);
                await RequeueBatchAsync(
                    new TranslationBatch(
                        batchNumber,
                        batchPriority,
                        focusGeneration,
                        active),
                    cancellationToken);
                return;
            }

            StatusChanged?.Invoke(
                $"{BatchLabel(laneNumber, batchNumber)} 失败。\n" +
                "状态：本批次没有继续执行，原文仍保留。\n" +
                "错误：" + exception.Message);
        }
        finally
        {
            var collection = (ICollection<KeyValuePair<long, ActiveBatchAttempt>>)_activeBatches;
            collection.Remove(new KeyValuePair<long, ActiveBatchAttempt>(batchNumber, batchAttempt));
            batchAttempt.Dispose();
            if (ownsRefinementSlot)
            {
                _backgroundRefinementSlots.Release();
            }
        }
    }

    private async Task<IReadOnlyDictionary<string, string>> TranslateUnstructuredAsync(
        IReadOnlyList<ProtectedPendingItem> protectedItems,
        RequestPriority batchPriority,
        long focusGeneration,
        ActiveBatchAttempt batchAttempt,
        int laneNumber,
        long batchNumber,
        DateTimeOffset batchStartedAt,
        CancellationToken cancellationToken)
    {
        var accepted = new ConcurrentDictionary<string, AcceptedTranslation>(StringComparer.Ordinal);
        var expected = protectedItems.ToDictionary(value => value.Id, StringComparer.Ordinal);
        var rejectedForPlaceholderDamage = 0;
        var reportedPlaceholderDamage = 0;
        var rejectedForTargetLanguage = 0;
        var reportedTargetLanguage = 0;
        var rejectedForRpgMakerText = 0;
        var reportedRpgMakerText = 0;
        var rejectedDrafts = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        Exception? lastFailure = null;
        var streamingStatusGate = new object();
        var lastStreamingStatusAt = DateTimeOffset.MinValue;

        void RejectRequest(ProtectedPendingItem value, string reason, string detail)
        {
            var identity = RejectedTranslationRequests.Identity(value.Key);
            if (_rejectedRequests.Contains(identity)) return;
            _rejectedRequests.Add(identity);
            _timeline?.Record("request_marked_rejected", TimelineFields(value.Item,
                batchNumber: batchNumber, lane: laneNumber, provider: _provider.DisplayName,
                outcome: reason, detail: detail));
        }

        void AcceptCompletedItem(TranslationProviderItem translation, bool completeImmediately)
        {
            if (!expected.TryGetValue(translation.Id, out var protectedItem))
            {
                return;
            }

            var restored = RenPyTextProtector.Restore(translation.Text, protectedItem.Protected);
            if (restored is null)
            {
                Interlocked.Increment(ref rejectedForPlaceholderDamage);
                _timeline?.Record(
                    "provider_item_result",
                    TimelineFields(
                        protectedItem.Item,
                        priority: batchPriority,
                        focusGeneration: focusGeneration,
                        batchNumber: batchNumber,
                        lane: laneNumber,
                        durationMs: ElapsedMilliseconds(batchStartedAt, DateTimeOffset.UtcNow),
                        provider: ProviderForQuality(translation.Quality),
                        quality: translation.Quality,
                        translation: translation.Text,
                        outcome: "placeholder_damage"));
                return;
            }

            if (TargetLanguageValidation.HasUnexpectedKoreanText(
                    protectedItem.Item.SourceText, restored, _settings.TargetLanguage, protectedItem.Item.Kind))
            {
                Interlocked.Increment(ref rejectedForTargetLanguage);
                _timeline?.Record("provider_item_result", TimelineFields(protectedItem.Item,
                    priority: batchPriority, focusGeneration: focusGeneration, batchNumber: batchNumber,
                    lane: laneNumber, durationMs: ElapsedMilliseconds(batchStartedAt, DateTimeOffset.UtcNow),
                    provider: ProviderForQuality(translation.Quality), quality: translation.Quality,
                    translation: restored, outcome: "target_language_mismatch"));
                return;
            }

            if (_cache.UsesRpgMakerTextSyntax
                && RpgMakerTextSyntax.HasUntranslatedVisibleText(
                    protectedItem.Item.SourceText, restored, _settings.TargetLanguage, protectedItem.Item.Kind, _settings.SourceLanguage))
            {
                Interlocked.Increment(ref rejectedForRpgMakerText);
                _timeline?.Record("provider_item_result", TimelineFields(protectedItem.Item,
                    priority: batchPriority, focusGeneration: focusGeneration, batchNumber: batchNumber,
                    lane: laneNumber, durationMs: ElapsedMilliseconds(batchStartedAt, DateTimeOffset.UtcNow),
                    provider: ProviderForQuality(translation.Quality), quality: translation.Quality,
                    translation: restored, outcome: "rpgmaker_visible_text_untranslated"));
                return;
            }

            if (translation.Quality == TranslationResultQuality.MachineDraft &&
                TranslationCache.HasDefiniteDraftError(_settings.SourceLanguage, _settings.TargetLanguage,
                    protectedItem.Item.Kind, protectedItem.Item.SourceText, restored,
                    _settings.TargetLanguage == "es" && restored.StartsWith("Soy ", StringComparison.OrdinalIgnoreCase)
                        ? ProviderGameContext(protectedItem)?.Previous : null))
            {
                rejectedDrafts.TryAdd(translation.Id, 0);
                _timeline?.Record("provider_item_result", TimelineFields(protectedItem.Item,
                    priority: batchPriority, focusGeneration: focusGeneration, batchNumber: batchNumber,
                    lane: laneNumber, provider: ProviderForQuality(translation.Quality), quality: translation.Quality,
                    translation: restored, outcome: "draft_quality_mismatch"));
                return;
            }

            var acceptedTranslation = new AcceptedTranslation(restored, translation.Quality);
            while (true)
            {
                if (accepted.TryGetValue(translation.Id, out var current))
                {
                    if (current.Quality >= acceptedTranslation.Quality)
                    {
                        _timeline?.Record(
                            "provider_item_result",
                            TimelineFields(
                                protectedItem.Item,
                                priority: batchPriority,
                                focusGeneration: focusGeneration,
                                batchNumber: batchNumber,
                                lane: laneNumber,
                                durationMs: ElapsedMilliseconds(
                                    batchStartedAt,
                                    DateTimeOffset.UtcNow),
                                provider: ProviderForQuality(translation.Quality),
                                quality: translation.Quality,
                                translation: restored,
                                outcome: "ignored_lower_or_equal_quality"));
                        return;
                    }

                    if (!accepted.TryUpdate(translation.Id, acceptedTranslation, current))
                    {
                        continue;
                    }

                    break;
                }

                if (accepted.TryAdd(translation.Id, acceptedTranslation))
                {
                    break;
                }
            }

            var deliveredToCurrentWaiter = false;
            CachePublishResult publication;
            var resultObservedAt = DateTimeOffset.UtcNow;
            lock (_focusScheduleGate)
            {
                if (batchAttempt.IsRequeueRequested && batchAttempt.DiscardCancelledResults) return;
                var canDeliver = CanDeliverAttempt(
                    protectedItem,
                    batchPriority,
                    focusGeneration,
                    batchAttempt);
                publication = _cache.Publish(
                    _settings.SourceLanguage,
                    _settings.TargetLanguage,
                    protectedItem.Item.Kind,
                    protectedItem.Item.Context,
                    protectedItem.Item.SourceText,
                    restored,
                    translation.Quality,
                    replaceEqualQuality: canDeliver);

                if (canDeliver && completeImmediately)
                {
                    if (translation.Quality >= RequiredResultQuality)
                    {
                        // A terminal-quality streamed value has no remaining
                        // upgrade work for this provider plan and can retire the
                        // exact-key owner immediately.
                        Complete(
                            protectedItem.Key,
                            protectedItem.Item,
                            publication.Translation);
                    }
                    else
                    {
                        // A machine draft completes only the first-screen
                        // waiter. The exact-key owner remains alive until the
                        // parallel Codex branch succeeds or the compound turn
                        // ends, preventing duplicate refinement submissions.
                        Deliver(protectedItem.Item, publication.Translation);
                    }
                    deliveredToCurrentWaiter = true;
                }
            }

            var resultProvider = ProviderForQuality(translation.Quality);
            _timeline?.Record(
                "provider_item_result",
                TimelineFields(
                    protectedItem.Item,
                    priority: batchPriority,
                    focusGeneration: focusGeneration,
                    batchNumber: batchNumber,
                    lane: laneNumber,
                    durationMs: ElapsedMilliseconds(batchStartedAt, resultObservedAt),
                    provider: resultProvider,
                    quality: translation.Quality,
                    translation: restored,
                    outcome: publication.CandidateAccepted ? "accepted" : "rejected"));
            _timeline?.Record(
                "cache_publish",
                TimelineFields(
                    protectedItem.Item,
                    priority: batchPriority,
                    focusGeneration: focusGeneration,
                    batchNumber: batchNumber,
                    lane: laneNumber,
                    durationMs: ElapsedMilliseconds(protectedItem.Item.RequestedAtUtc, resultObservedAt),
                    provider: resultProvider,
                    quality: publication.Quality,
                    cacheRevision: publication.Revision,
                    translation: publication.Translation,
                    outcome: publication.StateChanged
                        ? publication.TextChanged ? "text_changed" : "quality_upgraded"
                        : publication.CandidateAccepted ? "unchanged" : "rejected",
                    counts: new Dictionary<string, long>(StringComparer.Ordinal)
                    {
                        ["stateChanged"] = publication.StateChanged ? 1 : 0,
                        ["textChanged"] = publication.TextChanged ? 1 : 0,
                        ["deliveredToCurrentWaiter"] = deliveredToCurrentWaiter ? 1 : 0,
                    }));

            if (publication.StateChanged)
            {
                ScheduleCacheSave();
            }

            if (publication.TextChanged)
            {
                Interlocked.Increment(ref _translated);
            }

            if (deliveredToCurrentWaiter)
            {
                var now = DateTimeOffset.UtcNow;
                var shouldReport = false;
                lock (streamingStatusGate)
                {
                    if (accepted.Count == protectedItems.Count
                        || now - lastStreamingStatusAt >= MinimumStreamingStatusInterval)
                    {
                        lastStreamingStatusAt = now;
                        shouldReport = true;
                    }
                }

                if (shouldReport)
                {
                    StatusChanged?.Invoke(
                        $"{BatchLabel(laneNumber, batchNumber)} 流式进度。\n" +
                        $"状态：第 {accepted.Count}/{protectedItems.Count} 条译文已验证并立即交付桥接。\n" +
                        "缓存：已写入内存并进入节流持久化队列；画面应用等待游戏回执。");
                }
            }
        }

        // One normal request and at most one repair pass. Every pass is built
        // from IDs that have not already passed content/placeholder validation, so a
        // streamed success is never sent again after a later turn failure.
        var passes = _submitChapter is null ? 2 : 1;
        for (var pass = 0; pass < passes; pass++)
        {
            var remaining = protectedItems
                .Where(value => !accepted.ContainsKey(value.Id))
                .ToArray();
            if (remaining.Length == 0)
            {
                break;
            }

            try
            {
                await TranslateCapacityAwareAsync(
                    remaining,
                    accepted,
                    AcceptCompletedItem,
                    batchAttempt,
                    batchPriority,
                    focusGeneration,
                    laneNumber,
                    batchNumber,
                    pass + 1,
                    batchStartedAt,
                    cancellationToken);
                lastFailure = null;
            }
            catch (TranslationProviderException exception)
            {
                _timeline?.Record("provider_failure_classified", new TranslationTimelineFields(
                    BatchNumber: batchNumber, Lane: laneNumber, Provider: _provider.DisplayName,
                    Outcome: exception.ErrorCode, Detail: ProviderFailureDetail(exception),
                    Counts: new Dictionary<string, long> { ["remainingItems"] = remaining.Length,
                        ["maximumTransientAttempts"] = MaximumTransientAttempts }));
                if (IsPermanentProviderFailure(exception))
                {
                    TripProviderCircuit(exception, laneNumber, batchNumber);
                    throw;
                }

                lastFailure = exception;
                if (!exception.IsTransient)
                {
                    foreach (var value in remaining)
                        if (!accepted.ContainsKey(value.Id))
                            RejectRequest(value, exception.ErrorCode, ProviderFailureDetail(exception));
                }
                StatusChanged?.Invoke(
                    $"{BatchLabel(laneNumber, batchNumber)} " +
                    (exception.IsTransient ? "临时服务故障达到本轮重试上限。\n" : "请求未通过服务校验。\n") +
                    $"状态：{exception.ErrorCode}；已保留并交付桥接 {accepted.Count}/{protectedItems.Count} 条有效流式结果。\n" +
                    "错误：" + exception.Message);
                if (accepted.IsEmpty)
                {
                    throw;
                }

                break;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (LaneDeactivatedException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                lastFailure = exception;
                if (pass + 1 < passes)
                {
                    StatusChanged?.Invoke(
                        $"{BatchLabel(laneNumber, batchNumber)} 响应异常。\n" +
                        "状态：第一次解析失败，正在对同一批文本自动重试一次。\n" +
                        "错误：" + exception.Message);
                }
            }

            var currentRejected = Volatile.Read(ref rejectedForPlaceholderDamage);
            if (currentRejected > reportedPlaceholderDamage)
            {
                var newlyRejected = currentRejected - reportedPlaceholderDamage;
                reportedPlaceholderDamage = currentRejected;
                StatusChanged?.Invoke(
                    $"{BatchLabel(laneNumber, batchNumber)} 占位符校验失败。\n" +
                    $"状态：拒绝 {newlyRejected} 条损坏译文；" +
                    (pass + 1 < passes
                        ? "将与缺失项一起自动修复一次。"
                        : "修复轮次仍不合格，不写入缓存。"));
            }

            var languageRejected = Volatile.Read(ref rejectedForTargetLanguage);
            if (languageRejected > reportedTargetLanguage)
            {
                var newlyRejected = languageRejected - reportedTargetLanguage;
                reportedTargetLanguage = languageRejected;
                StatusChanged?.Invoke($"{BatchLabel(laneNumber, batchNumber)} 目标语言校验失败。\n" +
                    $"状态：拒绝 {newlyRejected} 条仍含明显韩文正文的译文；" +
                    (pass + 1 < passes ? "将与缺失项一起自动修复一次。" : "修复后仍不合格，保留原文，不写入缓存。"));
            }

            var rpgRejected = Volatile.Read(ref rejectedForRpgMakerText);
            if (rpgRejected > reportedRpgMakerText)
            {
                var newlyRejected = rpgRejected - reportedRpgMakerText;
                reportedRpgMakerText = rpgRejected;
                StatusChanged?.Invoke($"{BatchLabel(laneNumber, batchNumber)} RPG Maker 可见文字校验失败。\n" +
                    $"状态：拒绝 {newlyRejected} 条字体指令后正文或姓名框称呼仍未翻译的结果；" +
                    (pass + 1 < passes ? "将与缺失项一起自动修复一次。" : "修复后仍不合格，保留原文，不写入缓存。"));
            }

            var missing = protectedItems.Count - accepted.Count;
            if (lastFailure is null && missing > 0 && pass + 1 < passes)
            {
                StatusChanged?.Invoke(
                    $"{BatchLabel(laneNumber, batchNumber)} 结果不完整或未通过质量校验。\n" +
                    $"状态：已接受 {accepted.Count}/{protectedItems.Count} 条，正在重试其余 {missing} 条。");
            }
        }

        // A finite repair budget must also survive a later recapture of the
        // same line. Transient transport failures remain retryable; exhausted
        // malformed/partial responses are session-only exact-key rejections.
        if (lastFailure is null || !IsTransientFailure(lastFailure, cancellationToken))
        {
            foreach (var value in protectedItems)
                if (!accepted.ContainsKey(value.Id))
                {
                    RejectRequest(value,
                        lastFailure is TranslationProviderException failure ? failure.ErrorCode : "response_validation_exhausted",
                        lastFailure is TranslationProviderException rejected ? ProviderFailureDetail(rejected)
                            : $"placeholder_damage={rejectedForPlaceholderDamage};target_language_damage={rejectedForTargetLanguage};rpgmaker_text_damage={rejectedForRpgMakerText};draft_quality={rejectedDrafts.Count};repair_pass_limit=2");
                }
        }

        if (accepted.IsEmpty && lastFailure is not null)
        {
            throw lastFailure;
        }

        if (accepted.Count < protectedItems.Count)
        {
            StatusChanged?.Invoke(
                $"{BatchLabel(laneNumber, batchNumber)} 修复请求结束。\n" +
                $"状态：成功 {accepted.Count}/{protectedItems.Count} 条，仍缺少 {protectedItems.Count - accepted.Count} 条；保留原文。" +
                (lastFailure is not null && IsTransientFailure(lastFailure, cancellationToken)
                    ? "临时服务错误可在后续重新捕获时重试。"
                    : "本会话不再自动提交这些失败文本；重新启动翻译可重试。"));
        }

        return accepted.ToDictionary(
            static pair => pair.Key,
            static pair => pair.Value.Text,
            StringComparer.Ordinal);
    }

    private async Task TranslateCapacityAwareAsync(
        IReadOnlyList<ProtectedPendingItem> protectedItems,
        ConcurrentDictionary<string, AcceptedTranslation> accepted,
        Action<TranslationProviderItem, bool> itemCompleted,
        ActiveBatchAttempt batchAttempt,
        RequestPriority batchPriority,
        long focusGeneration,
        int laneNumber,
        long batchNumber,
        int passNumber,
        DateTimeOffset batchStartedAt,
        CancellationToken cancellationToken)
    {
        var remaining = protectedItems
            .Where(value => !accepted.ContainsKey(value.Id))
            .ToArray();
        if (remaining.Length == 0)
        {
            return;
        }

        try
        {
            await TranslateUntilAvailableAsync(
                remaining,
                accepted,
                itemCompleted,
                batchAttempt,
                batchPriority,
                focusGeneration,
                laneNumber,
                batchNumber,
                passNumber,
                batchStartedAt,
                cancellationToken);
        }
        catch (TranslationProviderException exception) when (_submitChapter is null && exception.IsCapacityError)
        {
            remaining = remaining
                .Where(value => !accepted.ContainsKey(value.Id))
                .ToArray();
            if (remaining.Length <= 1)
            {
                throw;
            }

            var midpoint = remaining.Length / 2;
            StatusChanged?.Invoke(
                $"{BatchLabel(laneNumber, batchNumber)} 超出单次容量。\n" +
                $"状态：将缺失的 {remaining.Length} 条递归拆分为 {midpoint} + {remaining.Length - midpoint} 条。");
            await TranslateCapacityAwareAsync(
                remaining[..midpoint],
                accepted,
                itemCompleted,
                batchAttempt,
                batchPriority,
                focusGeneration,
                laneNumber,
                batchNumber,
                passNumber,
                batchStartedAt,
                cancellationToken);
            await TranslateCapacityAwareAsync(
                remaining[midpoint..],
                accepted,
                itemCompleted,
                batchAttempt,
                batchPriority,
                focusGeneration,
                laneNumber,
                batchNumber,
                passNumber,
                batchStartedAt,
                cancellationToken);
        }
    }

    private async Task TranslateUntilAvailableAsync(
        IReadOnlyList<ProtectedPendingItem> protectedItems,
        ConcurrentDictionary<string, AcceptedTranslation> accepted,
        Action<TranslationProviderItem, bool> itemCompleted,
        ActiveBatchAttempt batchAttempt,
        RequestPriority batchPriority,
        long focusGeneration,
        int laneNumber,
        long batchNumber,
        int passNumber,
        DateTimeOffset batchStartedAt,
        CancellationToken cancellationToken)
    {
        var consecutiveFailures = 0;
        for (var attemptNumber = 1; attemptNumber <= MaximumTransientAttempts; attemptNumber++)
        {
            var items = protectedItems
                .Where(value => !accepted.ContainsKey(value.Id))
                .Select(value => ToProviderItem(value) with
                {
                    WholeSentence = _provider is OfflineTranslationProvider && value.Protected.Tokens.Count > 0 &&
                        !NativeTextPolicy.IsAlreadyChinese(value.Item.SourceText, _settings.TargetLanguage,
                            _settings.SourceLanguage, NativeSourceLanguageHint)
                        ? OfflineVariableSentence.Create(value.Item.Kind, value.Protected) : null,
                    RetryWithoutReference = passNumber > 1 && value.Item.Kind is ("dialogue" or "menu")
                })
                .ToArray();
            if (items.Length == 0)
            {
                return;
            }
            if (_settings.PrimaryTranslationEngine == "offline" && AppSettings.IsHyModel(_settings.OfflineTranslationModel))
            {
                var terms = GameNameTerminology.Resolve(_cache, _settings, items);
                var hint = new StringBuilder();
                foreach (var term in terms)
                {
                    var pair = GameTranslationContext.Visible(term.Source, 80) + " = "
                        + GameTranslationContext.Visible(term.Target, 80) + "; ";
                    if (hint.Length + pair.Length <= GameTranslationContext.TermCharacters) hint.Append(pair);
                }
                items = items.Select(item => item with { GameContext = item.Kind == "name"
                    ? new GameTranslationContext(Kind: "name")
                    : item.GameContext! with { Terms = hint.ToString().TrimEnd() } }).ToArray();
                _timeline?.Record("game_context_prepared", new TranslationTimelineFields(
                    Outcome: "game-context-v2", Counts: new Dictionary<string, long>
                    {
                        ["withHistory"] = items.Count(item => item.GameContext!.Previous.Length > 0),
                        ["historyCharacters"] = items.Sum(item => (long)item.GameContext!.Previous.Length),
                        ["withRelated"] = items.Count(item => item.GameContext!.Related.Length > 0),
                        ["withFollowing"] = items.Count(item => item.GameContext!.Following.Length > 0),
                        ["withTerms"] = items.Count(item => item.GameContext!.Terms.Length > 0),
                    }));
            }
            else items = WithConfirmedNameContext(items);
            var activeIds = items
                .Select(static item => item.Id)
                .ToHashSet(StringComparer.Ordinal);

            try
            {
                await WaitForRequestSlotAsync(
                    laneNumber,
                    batchNumber,
                    passNumber,
                    attemptNumber,
                    items.Length,
                    batchStartedAt,
                    cancellationToken);
                var attemptStartedAt = DateTimeOffset.Now;
                foreach (var protectedItem in protectedItems.Where(value =>
                             activeIds.Contains(value.Id)))
                {
                    _timeline?.Record(
                        "provider_request_start",
                        TimelineFields(
                            protectedItem.Item,
                            priority: batchPriority,
                            focusGeneration: focusGeneration,
                            batchNumber: batchNumber,
                            lane: laneNumber,
                            queueWaitMs: passNumber == 1 && attemptNumber == 1
                                ? ElapsedMilliseconds(
                                    protectedItem.Item.RequestedAtUtc,
                                    attemptStartedAt)
                                : null,
                            provider: _provider.DisplayName,
                            outcome: "started",
                            detail: $"pass={passNumber};attempt={attemptNumber}"));
                }
                var latestProgress = new TranslationRequestProgress(
                    TranslationRequestStage.PreparingRequest,
                    "开始构建翻译请求",
                    DateTimeOffset.Now,
                    items.Length);
                var progressGate = new object();
                var activityAttempt = Interlocked.Increment(ref _activityAttemptSequence);
                var reportsByProvider = new Dictionary<string,
                    (TranslationRequestStage Stage, int Items, DateTimeOffset At)>(StringComparer.Ordinal);

                void ProgressChanged(TranslationRequestProgress progress)
                {
                    var shouldReport = false;
                    var progressProvider = ProviderFromProgress(progress);
                    lock (progressGate)
                    {
                        latestProgress = progress;
                        _serviceActivity.Update(activityAttempt, progressProvider, progress);
                        var now = DateTimeOffset.UtcNow;
                        if (!reportsByProvider.TryGetValue(progressProvider, out var previous)
                            || progress.Stage != previous.Stage
                            || progress.ParsedItems != previous.Items
                            || now - previous.At >= MinimumStreamingStatusInterval)
                        {
                            reportsByProvider[progressProvider] = (progress.Stage, progress.ParsedItems, now);
                            shouldReport = true;
                        }
                    }

                    if (shouldReport)
                    {
                        _timeline?.Record(
                            "provider_progress",
                            new TranslationTimelineFields(
                                Priority: batchPriority.ToString(),
                                FocusGeneration: focusGeneration,
                                BatchNumber: batchNumber,
                                Lane: laneNumber,
                                Provider: progressProvider,
                                DurationMs: ElapsedMilliseconds(
                                    attemptStartedAt,
                                    progress.Timestamp),
                                Outcome: progress.Stage.ToString(),
                                Detail: progress.Description,
                                Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                                {
                                    ["expectedItems"] = progress.ExpectedItems,
                                    ["parsedItems"] = progress.ParsedItems,
                                    ["requestBytes"] = progress.RequestBytes,
                                    ["responseBytes"] = progress.ResponseBytes,
                                    ["httpStatusCode"] = progress.HttpStatusCode ?? 0,
                                    ["inputTokens"] = progress.InputTokens,
                                    ["outputTokens"] = progress.OutputTokens,
                                    ["pass"] = passNumber,
                                    ["attempt"] = attemptNumber,
                                }));
                        ReportBatchProgress(
                            laneNumber,
                            batchNumber,
                            passNumber,
                            attemptNumber,
                            items.Length,
                            batchStartedAt,
                            attemptStartedAt,
                            progress);
                    }
                }

                using var heartbeatCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);
                var heartbeat = ReportProgressHeartbeatAsync(
                    laneNumber,
                    batchNumber,
                    passNumber,
                    attemptNumber,
                    items.Length,
                    batchStartedAt,
                    attemptStartedAt,
                    () =>
                    {
                        lock (progressGate)
                        {
                            return latestProgress;
                        }
                    },
                    heartbeatCancellation.Token);
                IReadOnlyDictionary<string, string> response;
                // Compound providers report the independent branch lifecycles.
                // Other providers (including existing fakes) are wrapped here.
                var reportsOwnBranches = false;
                void ReportLifecycle(TranslationRequestStage stage, string description, int parsedItems = 0)
                {
                    if (!reportsOwnBranches)
                    {
                        ProgressChanged(new TranslationRequestProgress(stage, description,
                            DateTimeOffset.UtcNow, items.Length, ParsedItems: parsedItems,
                            Provider: TranslationProviderIdentity.For(_provider)));
                    }
                }
                try
                {
                    ReportLifecycle(TranslationRequestStage.BranchStarted, "开始本地服务分支处理");
                    response = _provider is IStagedTranslationProvider stagedProvider
                        ? await stagedProvider.TranslateStagedAsync(
                            items,
                            _settings,
                            ProgressChanged,
                            item => itemCompleted(item, true),
                            batchAttempt.EnableBackgroundRefinement,
                            () => batchAttempt.FirstStageCompleted?.TrySetResult(),
                            cancellationToken)
                        : _provider is IStreamingTranslationProvider streamingProvider
                        ? await streamingProvider.TranslateStreamingAsync(
                            items,
                            _settings,
                            ProgressChanged,
                            item => itemCompleted(item, true),
                            cancellationToken)
                        : await _provider.TranslateAsync(
                            items,
                            _settings,
                            ProgressChanged,
                            cancellationToken);
                    ReportLifecycle(TranslationRequestStage.BranchCompleted, "本批服务分支已返回", response.Count);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    ReportLifecycle(TranslationRequestStage.BranchCancelled, "服务分支已取消");
                    throw;
                }
                catch
                {
                    ReportLifecycle(TranslationRequestStage.BranchFailed, "本批服务分支失败");
                    throw;
                }
                finally
                {
                    _serviceActivity.FinishAttempt(activityAttempt);
                    heartbeatCancellation.Cancel();
                    try
                    {
                        await heartbeat;
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                foreach (var translation in response)
                {
                    itemCompleted(
                        new TranslationProviderItem(
                            translation.Key,
                            translation.Value,
                            RequiredResultQuality),
                        false);
                }

                if (consecutiveFailures > 0)
                {
                    StatusChanged?.Invoke(
                        $"{BatchLabel(laneNumber, batchNumber)} 服务已恢复。\n" +
                        $"状态：第 {attemptNumber} 次尝试成功，继续处理保留的 {items.Length} 条文本。");
                }

                foreach (var protectedItem in protectedItems.Where(value =>
                             activeIds.Contains(value.Id)))
                {
                    _timeline?.Record(
                        "provider_request_complete",
                        TimelineFields(
                            protectedItem.Item,
                            priority: batchPriority,
                            focusGeneration: focusGeneration,
                            batchNumber: batchNumber,
                            lane: laneNumber,
                            durationMs: ElapsedMilliseconds(attemptStartedAt, DateTimeOffset.Now),
                            provider: _provider.DisplayName,
                            outcome: "response_complete",
                            detail: $"pass={passNumber};attempt={attemptNumber}"));
                }

                return;
            }
            catch (TranslationProviderException exception) when (exception.IsCapacityError)
            {
                throw;
            }
            catch (Exception exception) when (IsTransientFailure(exception, cancellationToken))
            {
                consecutiveFailures++;
                var failure = AsTranslationProviderException(exception);
                foreach (var protectedItem in protectedItems)
                {
                    _timeline?.Record(
                        "provider_error",
                        TimelineFields(
                            protectedItem.Item,
                            priority: batchPriority,
                            focusGeneration: focusGeneration,
                            batchNumber: batchNumber,
                            lane: laneNumber,
                            provider: _provider.DisplayName,
                            outcome: failure.ErrorCode,
                            detail: ProviderFailureDetail(failure),
                            counts: new Dictionary<string, long> { ["attempt"] = attemptNumber,
                                ["maximumAttempts"] = MaximumTransientAttempts }));
                }
                if (attemptNumber >= MaximumTransientAttempts)
                {
                    StatusChanged?.Invoke(
                        $"{BatchLabel(laneNumber, batchNumber)} 暂时故障未恢复。\n" +
                        $"状态：已达到最多 {MaximumTransientAttempts} 次自动尝试；停止本次缺失项，避免无限循环。\n" +
                        $"错误：{TransientFailureReason(exception)}");
                    throw failure;
                }

                var rateLimited = string.Equals(
                    failure.ErrorCode,
                    "HTTP 429",
                    StringComparison.OrdinalIgnoreCase);
                var fallbackDelay = rateLimited
                    ? NormalizeDelay(_defaultRateLimitDelay)
                    : TransientRetryDelay(consecutiveFailures);
                var delay = failure.RetryAfter.HasValue
                    ? NormalizeDelay(TimeSpan.FromMilliseconds(Math.Max(
                        fallbackDelay.TotalMilliseconds,
                        failure.RetryAfter.Value.TotalMilliseconds)))
                    : fallbackDelay;
                DeferNextRequest(delay);
                if (rateLimited)
                {
                    ReduceEffectiveParallelismAfterRateLimit(
                        delay,
                        laneNumber,
                        batchNumber);
                }

                ReportTransientRetry(
                    laneNumber,
                    batchNumber,
                    passNumber,
                    attemptNumber,
                    TransientFailureReason(exception),
                    items.Length,
                    consecutiveFailures,
                    delay);
                if (laneNumber > EffectiveParallelism)
                {
                    throw new LaneDeactivatedException();
                }
            }
        }
    }

    private TranslationRequestItem[] WithConfirmedNameContext(TranslationRequestItem[] items)
    {
        var terms = GameNameTerminology.Resolve(_cache, _settings, items);
        if (terms.Count == 0) return items;
        const int maximumHintCharacters = 384;
        var hint = new System.Text.StringBuilder("Confirmed game name spellings (source = target): ");
        foreach (var term in terms)
        {
            var pair = term.Source + " = " + term.Target + "; ";
            if (hint.Length + pair.Length > maximumHintCharacters) continue;
            hint.Append(pair);
        }
        var prefix = hint.ToString().TrimEnd();
        // This is provider context only. PendingItem.Context, its cache key,
        // speaker and node stay unchanged. Resolve uses bounded exact lookups.
        return items.Select(item => item with { Context = prefix + "\n" + item.Context }).ToArray();
    }

    // Some database fields called "name" are actually objects or assets.
    // Preserve their cache key and change only the role sent to the provider.
    private static string ProviderKind(PendingItem item) =>
        item.Kind == "name" && item.CatalogContext?.Kind == "other" ? "other" : item.Kind;

    private TranslationRequestItem ToProviderItem(ProtectedPendingItem value) => new(
        value.Id,
        ProviderKind(value.Item),
        value.Protected.Text,
        value.Item.Context,
        value.Item.SpeakerKey,
        value.Item.SpeakerDisplay,
        value.Item.NodeId,
        value.Item.BranchPath,
        value.Item.ExistingTranslation,
        value.Item.ExistingQuality,
        value.Protected.PlaceholderPrefix,
        RejectedTranslationRequests.Identity(value.Key),
        ProviderGameContext(value), NativeSourceLanguageHint);

    private GameTranslationContext? ProviderGameContext(ProtectedPendingItem value)
    {
        if (_settings.PrimaryTranslationEngine != "offline" || !AppSettings.IsHyModel(_settings.OfflineTranslationModel)) return null;
        var context = value.Item.Priority == RequestPriority.Background && value.Item.CatalogContext is { } catalogContext
            ? catalogContext : _gameContexts.Resolve(new(value.Id, value.Item.Kind, value.Item.SourceText,
                SpeakerDisplay: value.Item.SpeakerDisplay, NodeId: value.Item.NodeId, BranchPath: value.Item.BranchPath));
        var native = Volatile.Read(ref _nativeContextLanguage);
        var safe = native is { Length: > 0 and <= 64 } && (char.IsAsciiLetter(native[0]) || native[0] == '_')
            && native.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
        return context with { NativeLanguage = _settings.SourceLanguage == "auto" && safe ? native : null };
    }

    private static bool IsTransientFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is TranslationProviderException { IsTransient: true }
        || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested
        || exception is HttpRequestException
        || exception is IOException
        || exception is TimeoutException;

    private static TranslationProviderException AsTranslationProviderException(Exception exception) =>
        exception as TranslationProviderException
        ?? new TranslationProviderException(
            "翻译服务在有限次数内未恢复。",
            isTransient: true,
            errorCode: "TRANSIENT_RETRY_EXHAUSTED",
            detail: ShortError(exception.Message),
            innerException: exception);

    private static string ProviderFailureDetail(TranslationProviderException failure) =>
        $"failure_kind={failure.FailureKind};retryable={failure.IsTransient};configuration={failure.IsConfigurationError};reason={ShortError(failure.Message)}";

    private string TransientFailureReason(Exception exception)
    {
        if (exception is TranslationProviderException providerException)
        {
            var rateLimited = string.Equals(
                providerException.ErrorCode,
                "HTTP 429",
                StringComparison.OrdinalIgnoreCase);
            var reason = rateLimited
                ? "HTTP 429（调用额度暂时受限）"
                : providerException.ErrorCode + $"（{_provider.DisplayName} 暂时不可用）";
            return string.IsNullOrWhiteSpace(providerException.Detail)
                ? reason
                : reason + "：" + ShortError(providerException.Detail);
        }

        return exception switch
        {
            OperationCanceledException => "请求超时",
            HttpRequestException => "网络暂时不可用：" + ShortError(exception.Message),
            IOException => "网络连接中断：" + ShortError(exception.Message),
            TimeoutException => "请求超时：" + ShortError(exception.Message),
            _ => ShortError(exception.Message),
        };
    }

    private TimeSpan TransientRetryDelay(int consecutiveFailures)
    {
        var exponent = Math.Min(Math.Max(consecutiveFailures - 1, 0), 3);
        var milliseconds = _transientRetryBaseDelay.TotalMilliseconds * (1 << exponent);
        return NormalizeDelay(TimeSpan.FromMilliseconds(
            Math.Min(milliseconds, MaximumTransientRetryDelay.TotalMilliseconds)));
    }

    private TimeSpan NormalizeDelay(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            delay = _transientRetryBaseDelay;
        }

        return delay < _minimumRequestInterval ? _minimumRequestInterval : delay;
    }

    private void DeferNextRequest(TimeSpan delay)
    {
        var retryAt = DateTimeOffset.UtcNow + delay;
        lock (_requestScheduleGate)
        {
            if (retryAt > _nextRequestAt)
            {
                _nextRequestAt = retryAt;
            }
        }
    }

    private void ReduceEffectiveParallelismAfterRateLimit(
        TimeSpan delay,
        int laneNumber,
        long batchNumber)
    {
        int previous;
        int reduced;
        lock (_requestScheduleGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (now < _nextParallelismReductionAt)
            {
                return;
            }

            _nextParallelismReductionAt = now + delay;
            previous = _effectiveParallelism;
            reduced = Math.Max(1, previous - 1);
            if (reduced == previous)
            {
                return;
            }

            Volatile.Write(ref _effectiveParallelism, reduced);
        }

        StatusChanged?.Invoke(
            $"{BatchLabel(laneNumber, batchNumber)} 触发共享限流保护。\n" +
            $"状态：在线并发已自动从 {previous} 路降为 {reduced} 路；所有后续提交共同等待 Retry-After。\n" +
            "恢复：本次运行不自动升档，重启翻译后恢复用户设置，避免反复触发 429。");
    }

    private static bool IsPermanentProviderFailure(TranslationProviderException exception) =>
        !exception.IsTransient && !exception.IsCapacityError && exception.IsConfigurationError;

    private void TripProviderCircuit(
        TranslationProviderException exception,
        int laneNumber,
        long batchNumber)
    {
        if (Interlocked.Exchange(ref _providerCircuitOpen, 1) != 0)
        {
            return;
        }

        _liveQueue.Writer.TryComplete();
        _lookaheadQueue.Writer.TryComplete();
        _backgroundQueue.Writer.TryComplete();
        try
        {
            _providerCircuitCancellation.Cancel();
        }
        catch (AggregateException)
        {
        }

        foreach (var pair in _pending)
        {
            Complete(pair.Key, pair.Value, null);
        }

        var detail = string.IsNullOrWhiteSpace(exception.Detail)
            ? exception.Message
            : exception.Detail;
        StatusChanged?.Invoke(
            $"{BatchLabel(laneNumber, batchNumber)} 已打开全局服务熔断器。\n" +
            $"状态：{exception.ErrorCode} 为不可自动恢复错误；已停止后续在线提交并释放全部等待文本。\n" +
            $"处理：修复账号额度、登录、模型或权限后，请重新启动翻译。错误：{ShortError(detail ?? string.Empty)}");
    }

    private void ReportTransientRetry(
        int laneNumber,
        long batchNumber,
        int passNumber,
        int attemptNumber,
        string reason,
        int itemCount,
        int consecutiveFailures,
        TimeSpan delay) => StatusChanged?.Invoke(
        $"{BatchLabel(laneNumber, batchNumber)}｜翻译轮次 {passNumber}/最多 2｜尝试 {attemptNumber}\n" +
        $"状态：{reason}；当前请求未成功。\n" +
        $"恢复：已保留当前 {itemCount} 条（同一批次），{Math.Ceiling(delay.TotalSeconds)} 秒后自动重试。\n" +
        $"判定：临时故障（连续失败 {consecutiveFailures} 次），最多自动尝试 {MaximumTransientAttempts} 次；点击停止可取消。");

    private async Task WaitForRequestSlotAsync(
        int laneNumber,
        long batchNumber,
        int passNumber,
        int attemptNumber,
        int itemCount,
        DateTimeOffset batchStartedAt,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (laneNumber > EffectiveParallelism)
            {
                throw new LaneDeactivatedException();
            }

            TimeSpan delay;
            lock (_requestScheduleGate)
            {
                var now = DateTimeOffset.UtcNow;
                delay = _nextRequestAt - now;
                if (delay <= TimeSpan.Zero)
                {
                    _nextRequestAt = now + _minimumRequestInterval;
                    return;
                }
            }

            if (delay <= TimeSpan.Zero)
            {
                return;
            }

            StatusChanged?.Invoke(
                $"{BatchLabel(laneNumber, batchNumber)}｜翻译轮次 {passNumber}/最多 2｜尝试 {attemptNumber}\n" +
                $"状态：正在等待请求间隔，约 {Math.Ceiling(delay.TotalSeconds)} 秒后提交。\n" +
                $"本次：{itemCount} 条｜本批已耗时 {FormatDuration(DateTimeOffset.Now - batchStartedAt)}。\n" +
                $"判定：未卡住，正在遵守所选模型的 RPM/重试间隔。");
            await Task.Delay(
                delay < _statusHeartbeatInterval ? delay : _statusHeartbeatInterval,
                cancellationToken);
        }
    }

    private async Task ReportProgressHeartbeatAsync(
        int laneNumber,
        long batchNumber,
        int passNumber,
        int attemptNumber,
        int itemCount,
        DateTimeOffset batchStartedAt,
        DateTimeOffset attemptStartedAt,
        Func<TranslationRequestProgress> currentProgress,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(_statusHeartbeatInterval, cancellationToken);
            ReportBatchProgress(
                laneNumber,
                batchNumber,
                passNumber,
                attemptNumber,
                itemCount,
                batchStartedAt,
                attemptStartedAt,
                currentProgress());
        }
    }

    private void ReportBatchProgress(
        int laneNumber,
        long batchNumber,
        int passNumber,
        int attemptNumber,
        int itemCount,
        DateTimeOffset batchStartedAt,
        DateTimeOffset attemptStartedAt,
        TranslationRequestProgress progress)
    {
        var now = DateTimeOffset.Now;
        var attemptElapsed = now - attemptStartedAt;
        var sinceActivity = now - progress.Timestamp;
        var transfer = BuildTransferDetail(progress);
        StatusChanged?.Invoke(
            $"{BatchLabel(laneNumber, batchNumber)}｜翻译轮次 {passNumber}/最多 2｜尝试 {attemptNumber}\n" +
            $"状态：{progress.Description}。\n" +
            $"进度：本次 {itemCount} 条{transfer}｜待处理 {_pending.Count} 条（队列 {QueuedCount} 条）。\n" +
            $"时间：本次 {FormatDuration(attemptElapsed)}｜本批 {FormatDuration(now - batchStartedAt)}｜最近活动 {FormatDuration(sinceActivity)} 前。\n" +
            $"判定：{AssessRequest(progress.Stage, attemptElapsed, sinceActivity)}");
    }

    private static string BuildTransferDetail(TranslationRequestProgress progress)
    {
        var details = new List<string>();
        if (progress.Stage is TranslationRequestStage.ReceivingResponseBody
            or TranslationRequestStage.ParsingResponse
            or TranslationRequestStage.Completed)
        {
            details.Add($"已解析 {progress.ParsedItems}/{progress.ExpectedItems} 条");
        }

        if (progress.ResponseBytes > 0 || progress.ExpectedResponseBytes.HasValue)
        {
            var expected = progress.ExpectedResponseBytes is > 0
                ? " / " + FormatBytes(progress.ExpectedResponseBytes.Value)
                : string.Empty;
            var percent = progress.ExpectedResponseBytes is > 0
                ? $"（{Math.Min(100, progress.ResponseBytes * 100d / progress.ExpectedResponseBytes.Value):F0}%）"
                : string.Empty;
            details.Add($"已接收 {FormatBytes(progress.ResponseBytes)}{expected}{percent}");
        }
        else if (progress.RequestBytes > 0)
        {
            details.Add("请求 " + FormatBytes(progress.RequestBytes));
        }

        if (progress.InputTokens > 0 || progress.OutputTokens > 0)
        {
            details.Add($"Token 输入 {progress.InputTokens:N0} / 输出 {progress.OutputTokens:N0}");
        }

        if (progress.ModelContextWindow is > 0)
        {
            var used = Math.Max(0, progress.InputTokens + progress.OutputTokens);
            var percent = used > 0
                ? $"（{Math.Min(100, used * 100d / progress.ModelContextWindow.Value):F0}%）"
                : string.Empty;
            details.Add($"上下文 {used:N0} / {progress.ModelContextWindow.Value:N0}{percent}");
        }

        return details.Count == 0 ? string.Empty : "｜" + string.Join("｜", details);
    }

    private static string AssessRequest(
        TranslationRequestStage stage,
        TimeSpan attemptElapsed,
        TimeSpan sinceActivity) => stage switch
        {
            TranslationRequestStage.PreparingRequest => "正在本机准备请求，尚未进入服务端生成。",
            TranslationRequestStage.WaitingForResponseHeaders when attemptElapsed < TimeSpan.FromSeconds(30) =>
                "请求已开始，翻译服务正在处理；正在等待首条可验证译文或响应进度。",
            TranslationRequestStage.WaitingForResponseHeaders when attemptElapsed < TimeSpan.FromMinutes(1) =>
                "等待时间偏长，但请求仍在运行；尚未收到响应头。",
            TranslationRequestStage.WaitingForResponseHeaders =>
                "长时间没有响应头，可能是服务拥堵；达到 HTTP 超时后会自动保留原批并重试。",
            TranslationRequestStage.ResponseHeadersReceived => "服务端已经接受并返回 HTTP 响应，未卡在提交阶段。",
            TranslationRequestStage.ReceivingResponseBody when sinceActivity < TimeSpan.FromSeconds(15) =>
                "正在接收返回数据。",
            TranslationRequestStage.ReceivingResponseBody =>
                "返回正文暂时没有新增字节；若连接超时会自动保留原批并重试。",
            TranslationRequestStage.ParsingResponse => "网络请求已完成，正在本机解析模型返回。",
            TranslationRequestStage.BranchDegraded =>
                "一条翻译分支暂不可用；另一分支仍在继续，不会阻断当前游戏。",
            TranslationRequestStage.Completed => "模型返回已成功解析，接下来写缓存并交付游戏桥。",
            _ => "正在处理。",
        };

    private void ReportBatchPhase(
        int laneNumber,
        long batchNumber,
        string phase,
        int itemCount,
        DateTimeOffset batchStartedAt) => StatusChanged?.Invoke(
        $"{BatchLabel(laneNumber, batchNumber)}\n" +
        $"状态：{phase}。\n" +
        $"进度：本批 {itemCount} 条｜待处理 {_pending.Count} 条（队列 {QueuedCount} 条）。\n" +
        $"耗时：{FormatDuration(DateTimeOffset.Now - batchStartedAt)}。");

    private long QueuedCount => Math.Max(0, Interlocked.Read(ref _queuedCount));

    private string BatchLabel(int laneNumber, long batchNumber) =>
        $"{_provider.DisplayName} 通道 {laneNumber}｜批次 #{batchNumber}";

    private string ProviderForQuality(TranslationResultQuality quality) =>
        TranslationProviderIdentity.For(_provider);

    private string ProviderFromProgress(TranslationRequestProgress progress) =>
        string.IsNullOrWhiteSpace(progress.Provider) ? _provider.DisplayName : progress.Provider;

    private static long ElapsedMilliseconds(DateTimeOffset startedAt, DateTimeOffset endedAt) =>
        Math.Max(0, (long)(endedAt - startedAt).TotalMilliseconds);

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes + " B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024d:F1} KB";
        }

        return $"{bytes / (1024d * 1024d):F1} MB";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return duration.TotalHours >= 1
            ? duration.ToString(@"hh\:mm\:ss")
            : duration.ToString(@"mm\:ss");
    }

    private static string ShortError(string value)
    {
        var compact = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length <= 180 ? compact : compact[..180] + "…";
    }

    private static void Deliver(PendingItem generation, string? translation) =>
        generation.Completion.TrySetResult(translation);

    private void Complete(string key, PendingItem generation, string? translation)
    {
        // Remove only the generation that produced this result. An older
        // stream/batch must never complete or remove a new waiter for the same
        // exact cache key.
        var collection = (ICollection<KeyValuePair<string, PendingItem>>)_pending;
        if (collection.Remove(new KeyValuePair<string, PendingItem>(key, generation)))
        {
            generation.Completion.TrySetResult(translation);
        }
    }

    private void ReportCounts(string prefix) => StatusChanged?.Invoke(
        $"{prefix}。新翻译 {Translated} 条，缓存命中 {CacheHits} 次，缓存共 {_cache.Count} 条。");
}
