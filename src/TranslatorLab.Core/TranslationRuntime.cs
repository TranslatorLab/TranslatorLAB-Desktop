using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using TranslatorLab.Shared;

namespace TranslatorLab.App;

internal sealed partial class TranslationRuntime : IAsyncDisposable
{
    private sealed class InlineProgress(Action<string> report,
        Action<CatalogActivitySnapshot>? catalogChanged = null, Action? advanced = null) : IProgress<string>
    {
        public void Report(string value) => report(value);
        public void ReportCatalog(CatalogActivitySnapshot value) => catalogChanged?.Invoke(value);
        public void Advance() => advanced?.Invoke();
    }

    private const int MaximumCatalogRequestsInFlight = 48;
    // Keep one complete 10-item throughput batch available while the game is
    // active. Cold pretranslation can still use 20-item batches when there is
    // no observed playback head, without letting stale catalog work dominate
    // both helper lanes during play.
    internal const int MaximumCatalogRequestsWhilePlaybackActive = 10;
    private const int MaximumRuntimeMissRequestsInFlight = 64;
    private const int MaximumDirectRuntimeProgressEntries = 4_096;
    internal const int MaximumFocusedCatalogRequestsInFlight = 11;
    internal const int ForegroundWindowUniqueTextCount = 31;
    internal const int ForegroundBufferedUniqueTextCount = 31; // current plus at most 30 ahead
    internal const int ForegroundRefillLowWatermark = ForegroundBufferedUniqueTextCount - 5;
    internal const int ForegroundLagResetThreshold = 10;
    internal const int UntrustedFastForwardScreenThreshold = 10;
    private const int MaximumInitialRuntimeProgressEntries = 11;
    private const int RuntimeProgressTailAnchorBytes = 64;
    private const int MaximumRuntimeSourceEncodedChars = 2 * 1024;
    private const int MaximumRuntimeSourceHints = 100_000;
    private const int MaximumRuntimeProgressLineBytes = 768 * 1024;
    private const int MaximumRuntimeProgressTextChars = 50_000;
    private const int MaximumRuntimeProgressContextChars = 8 * 1024;
    private const int MaximumRuntimeProgressLocationChars = 512;
    private static readonly TimeSpan RuntimeMissPollInterval = TimeSpan.FromMilliseconds(500);
    // Longer than the durable progress-file poll cadence so consecutive seek
    // samples from adjacent polls collapse into one latest-wins anchor.
    private static readonly TimeSpan FastForwardSettleDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan FastForwardBurstWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RuntimeMissRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly TranslationCoordinator _coordinator;
    private readonly BridgeServer _server;
    private readonly TranslationTimeline _timeline;
    private readonly TextWriter _debugLog;
    private readonly object _debugLogGate = new();
    private readonly object _gameProcessGate = new();
    private readonly object _disposeGate = new();
    private readonly GameInfo _game;
    private GameLibrary? _library;
    private GameInfo ProcessIdentity => _library?.Launch ?? _game;
    private readonly string _dataDirectory;
    internal string ChapterProgressDirectory => _dataDirectory;
    private readonly TranslationCache _cache;
    private readonly AppSettings _settings;
    internal bool UsesApi=>_settings.SessionAdapter!=null;
    internal bool UsesAdapter(TranslatorLab.Adapters.ITextAdapter? adapter) =>
        ReferenceEquals(_settings.SessionAdapter, adapter);
    internal bool CpuOnly => string.Equals(_settings.OfflineTranslationDevice, "cpu", StringComparison.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _runtimeMissMonitorCancellation = new();
    private readonly CancellationTokenSource _catalogPretranslationCancellation = new();
    private readonly ConcurrentQueue<RuntimeDirectProgressEntry> _directRuntimeProgress = new();
    private readonly RuntimeRpgMakerScreenInbox _rpgMakerScreens = new();
    private readonly RpgMakerStraightLineIndex _rpgMakerStraightLines;
    private readonly RuntimeProgressSignal _progressSignal = new();
    private readonly object _nativeLanguageStateGate = new();
    // Deterministic language-handoff race probe; null in production.
    internal Action? NativeProgressReadStarting { get; set; }
    private readonly RuntimeRoutePredictionInbox _routePredictions = new();
    private readonly RuntimePlaybackState _playbackState = new();
    private int _nativeLanguagePaused;
    private int _nativeLanguageTransitioning;
    private BridgeNativeLanguageState? _nativeLanguageState;
    private long _nativeLanguageChangeRevision;
    internal bool NativeLanguagePaused => Volatile.Read(ref _nativeLanguagePaused) != 0;
    private Process? _gameProcess;
    private Dlss5GameSession? _dlss5Session;
    private readonly Dlss5StartupStateStore _dlss5Startup;
    private readonly Dlss5DisplayStateStore _dlss5Display;
    private string _dlss5Status = "DLSS 5：已关闭。";
    internal string Dlss5Status => Volatile.Read(ref _dlss5Status);
    internal Dlss5StartupSnapshot Dlss5StartupSnapshot => _dlss5Startup.Snapshot;
    internal event Action<Dlss5StartupSnapshot>? Dlss5StartupChanged
    {
        add => _dlss5Startup.Changed += value;
        remove => _dlss5Startup.Changed -= value;
    }
    internal Dlss5DisplaySnapshot Dlss5DisplaySnapshot => _dlss5Display.Snapshot;
    internal bool IsDlss5DisplayPaused => Dlss5DisplaySnapshot.IsPaused;
    internal bool IsDlss5DisplayControlAvailable => Volatile.Read(ref _disposed) == 0 && !HasTerminalGameExited
        && Dlss5StartupSnapshot.State is (Dlss5StartupState.WaitingForPresentation or Dlss5StartupState.Succeeded)
        && _dlss5Session?.IsDisplayControlAvailable == true;
    internal event Action<Dlss5DisplaySnapshot>? Dlss5DisplayChanged
    {
        add => _dlss5Display.Changed += value;
        remove => _dlss5Display.Changed -= value;
    }
    private FileStream? _writerLease;
    private IReadOnlyList<CatalogEntry>? _catalogEntries;
    private CatalogSourceBatchIndex? _catalogSourceBatchIndex;
    private Task? _runtimeMissMonitorTask;
    private Task? _catalogPretranslationTask;
    private Task? _disposeTask;
    private int _bridgePort;
    private bool _bridgeProcessIdentified;
    private int _backgroundWorkStarted;
    private int _runtimePlaybackHeadObserved;
    private int _directRuntimeProgressCount;
    private int _terminalGameExited;
    private int _startupFailed;
    private int _startupCancelled;
    private int _debugLogDisposed;
    private int _disposed;
    private CatalogActivitySnapshot _catalogActivity = new();

    private TranslationRuntime(
        TranslationCoordinator coordinator,
        BridgeServer server,
        TranslationTimeline timeline,
        TextWriter debugLog,
        string debugLogPath,
        string dataDirectory,
        GameInfo game,
        TranslationCache cache,
        AppSettings settings)
    {
        _coordinator = coordinator;
        _server = server;
        _timeline = timeline;
        _debugLog = debugLog;
        _dataDirectory = dataDirectory;
        _game = game;
        _rpgMakerStraightLines = new(game.RootDirectory);
        _cache = cache;
        _settings = settings;
        _dlss5Startup = new(settings.EnableDlss5);
        _dlss5Display = new(settings.EnableDlss5);
        _dlss5Startup.Changed += snapshot =>
        {
            if (snapshot.State is Dlss5StartupState.Failed or Dlss5StartupState.Stopped) _dlss5Display.Stop();
        };
        DebugLogPath = debugLogPath;
        _coordinator.StatusChanged += ForwardStatus;
        _server.StatusChanged += ForwardStatus;
        _server.DebugMessage += ForwardDebug;
        _server.BridgeProcessIdentified += BridgeReportedProcess;
        _server.RuntimeTextObserved += BridgeRuntimeTextObserved;
        _server.RuntimeScreenObserved += BridgeRuntimeScreenObserved;
        _server.RoutePredictionObserved += BridgeRoutePredictionObserved;
        _server.PlaybackStateObserved += BridgePlaybackStateObserved;
        _server.NativeLanguageStateObserved += BridgeNativeLanguageStateObserved;
        _server.ValidateNativeLanguageTarget = IsExpectedNativeLanguageTarget;
        _server.ValidateNativeLanguageRequest = (connection, session, revision) => _game.Engine != GameEngineKind.RenPy
            || _playbackState.AcceptsConnection(connection) && AcceptsNativeLanguage(session, revision) && !NativeLanguagePaused;
        _server.ConnectionStateObserved += BridgeConnectionStateObserved;
        if (RequiresBridgeHandshake) _server.ValidateBridgeProcess = IsSelectedGameProcess;
    }

    private readonly SemaphoreSlim _liveAttachGate = new(1, 1);
    private RenPyLaunchLanguagePlan? _launchLanguagePlan;
    private CancellationTokenSource? _catalogRunCancellation;
    private int _liveAttachmentRequested;
    private int _liveAttached = 1;
    private int _offlineTranslationEnabled;
    private int _offlineScanning;
    private long _offlineScanVersion;
    private CatalogActivitySnapshot? _offlineTerminal;
    private CatalogSourceAnchor? _projectCatalogAnchor;
    private long _projectCatalogGeneration = -1;
    private long _liveDetachRevision;
    private bool _projectCatalogHoldForUnresolved;
    private bool _wholeProjectQueued;
    private string _projectUnresolvedText = "";
    private Task _dlss5DetachCleanup = Task.CompletedTask;
    private long _dlss5AttachmentRevision;
    private int _projectCatalogCompletedFrontier;
    private TaskCompletionSource? _liveDetachCompletion;

    public TranslationSessionMode SessionMode => Volatile.Read(ref _liveAttached) != 0
        ? TranslationSessionMode.LiveAttached : TranslationSessionMode.OfflineOnly;
    public bool OfflineTranslationEnabled => Volatile.Read(ref _offlineTranslationEnabled) != 0;
    public OfflineTranslationSnapshot OfflineProgressSnapshot
    {
        get
        {
            var activity = Volatile.Read(ref _catalogActivity);
            var enabled = OfflineTranslationEnabled;
            var completed = Math.Min(activity.Total, activity.Translated + activity.Cached);
            var finished = enabled && ReferenceEquals(activity, Volatile.Read(ref _offlineTerminal));
            return new(enabled, Volatile.Read(ref _offlineScanning) != 0,
                activity.Total, completed, Math.Max(0, activity.Total - completed),
                enabled && _coordinator.HasForegroundTranslationWork)
            {
                IsFinished = finished,
                HasError = finished && activity.HasError,
                FailedLines = activity.Failed,
                Failure = finished ? activity.Failure : null,
                FaultStage = finished ? activity.FaultStage : null,
                // A preceding run may still be retiring after an immediate
                // resume. Its cancellation does not pause the new owner.
                WasCancelled = activity.WasCancelled && (!enabled || Volatile.Read(ref _catalogRunCancellation) is null),
                ProgressVersion = Interlocked.Read(ref _offlineScanVersion) + _coordinator.OfflineGenerationVersion,
            };
        }
    }

    public void SetOfflineTranslationEnabled(bool enabled) => SetProjectTranslation(enabled, queued:false);
    // Both the catalog producer and coordinator read the same session settings
    // at safe admission boundaries. Never withdraw an in-flight chapter here.
    internal void SetSequentialTranslation(bool enabled) => _settings.SequentialTranslation = enabled;
    internal void SetQueuedTranslationEnabled(bool enabled, bool sharedRetry = false) =>
        SetProjectTranslation(enabled, queued:true, sharedRetry:sharedRetry);

    private void SetProjectTranslation(bool enabled, bool queued, bool sharedRetry = false)
    {
        lock (_gameProcessGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            // Adopting an already enabled, anchored live pass must also
            // release its indefinite wait for the next player position.
            bool widen = enabled && queued && !_wholeProjectQueued && _backgroundWorkStarted != 0
                && SessionMode == TranslationSessionMode.LiveAttached
                && (_projectCatalogAnchor != null || _projectCatalogHoldForUnresolved);
            _wholeProjectQueued = enabled && queued;
            if (Interlocked.Exchange(ref _offlineTranslationEnabled, enabled ? 1 : 0) == (enabled ? 1 : 0)
                && !widen) return;
            // Publish old producer cancellation before changing admission or
            // draining owners; a delayed RequestWithState checks it under the
            // coordinator's reset gate before it can join the new mode.
            if (_backgroundWorkStarted != 0) _catalogRunCancellation?.Cancel();
            _coordinator.SetProjectPretranslationEnabled(enabled);
            _coordinator.FollowChapter(enabled ? -1 : _coordinator.AnchorChapter(_projectCatalogAnchor));
            if (enabled) _coordinator.TrackProjectChapter(_coordinator.AnchorChapter(_projectCatalogAnchor));
            if (_backgroundWorkStarted != 0)
            {
                if (enabled) _coordinator.ResetProjectBackground();
                ScheduleCatalogPretranslation(sharedRetry && _wholeProjectQueued
                    ? _coordinator.NativeIdentityContext("dialogue") : null);
            }
        }
    }

    private void ScheduleCatalogPretranslation(string? sharedRetryLayer = null)
    {
        var previous = _catalogPretranslationTask ?? Task.CompletedTask;
        var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(_catalogPretranslationCancellation.Token);
        _catalogRunCancellation = runCancellation;
        var offline = OfflineTranslationEnabled;
        Volatile.Write(ref _offlineTerminal, null);
        if (offline) Volatile.Write(ref _offlineScanning, 1);
        var preferredAnchor = _projectCatalogAnchor;
        var restrictToSuffix = !_wholeProjectQueued && _coordinator.AdapterCatalog is null
            && SessionMode == TranslationSessionMode.LiveAttached
            && (preferredAnchor is not null || _projectCatalogHoldForUnresolved);
        _catalogPretranslationTask = Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                if (runCancellation.IsCancellationRequested) return;
                if (offline) await RunProjectPretranslationAsync(_catalogEntries!, preferredAnchor,
                    restrictToSuffix, runCancellation.Token, sharedRetryLayer).ConfigureAwait(false);
                else if (_coordinator.AdapterCatalog is null && (!previous.IsCompletedSuccessfully || previous == Task.CompletedTask))
                    await RunCatalogPretranslationAsync(_catalogEntries!, runCancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_gameProcessGate)
                    if (ReferenceEquals(_catalogRunCancellation, runCancellation)) _catalogRunCancellation = null;
                runCancellation.Dispose();
            }
        });
    }

    private void ReanchorProjectCatalog(CatalogSourceAnchor anchor, long generation)
    {
        lock (_gameProcessGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var chapter = _coordinator.AnchorChapter(anchor);
            if (!OfflineTranslationEnabled) _coordinator.FollowChapter(chapter);
            else _coordinator.TrackProjectChapter(chapter);
            if (OfflineTranslationEnabled && _catalogRunCancellation is { } run
                && _coordinator.TryFocusActiveChapter(chapter, run.Token))
            {
                // An attached offline scan is already translating this chapter.
                // Follow the new anchor without discarding the other in-flight work.
                _projectCatalogAnchor = anchor;
                _projectCatalogCompletedFrontier = anchor.Ordinal;
                _projectCatalogGeneration = generation;
                _projectCatalogHoldForUnresolved = false;
                _projectUnresolvedText = "";
                return;
            }
            if (chapter >= 0 && chapter == _coordinator.AnchorChapter(_projectCatalogAnchor))
            {
                _projectCatalogGeneration = generation;
                _projectCatalogAnchor = anchor;
                return;
            }
            if (IsInsideCompletedProjectBuffer(anchor))
            {
                _projectCatalogAnchor = anchor;
                _projectCatalogGeneration = generation;
                return;
            }
            if (chapter < 0 && _projectCatalogGeneration == generation && _projectCatalogAnchor is { } previous
                && string.Equals(previous.Batch.Source, anchor.Batch.Source, StringComparison.OrdinalIgnoreCase)) return;
            _projectCatalogAnchor = anchor;
            _projectCatalogCompletedFrontier = anchor.Ordinal;
            _projectCatalogGeneration = generation;
            _projectCatalogHoldForUnresolved = false;
            _projectUnresolvedText = "";
            if (!OfflineTranslationEnabled) return;
            // The live request already joins its active chapter or preempts
            // the background group. Keep the full queue's remaining work.
            if (_wholeProjectQueued) return;
            if (_backgroundWorkStarted == 0) return;
            _catalogRunCancellation?.Cancel();
            _coordinator.ResetProjectBackground();
            ScheduleCatalogPretranslation();
            _timeline.Record("offline_catalog_reanchored", new TranslationTimelineFields(
                Source: anchor.Batch.Source, Ordinal: anchor.Ordinal, FocusGeneration: generation,
                Outcome: "current_source_suffix_first"));
        }
    }

    private bool IsInsideCompletedProjectBuffer(CatalogSourceAnchor? anchor)
    {
        lock (_gameProcessGate)
        {
            if (!OfflineTranslationEnabled || anchor is null || _projectCatalogAnchor is not { } start
                || !string.Equals(start.Batch.Source, anchor.Batch.Source, StringComparison.OrdinalIgnoreCase)
                || anchor.Ordinal < start.Ordinal) return false;
            while (_projectCatalogCompletedFrontier < start.Batch.Entries.Count)
            {
                var entry = start.Batch.Entries[_projectCatalogCompletedFrontier];
                if (!NativeTextPolicy.IsAlreadyChinese(entry.Text, _settings.TargetLanguage, _settings.SourceLanguage, _coordinator.NativeSourceLanguageHint)
                    && !CacheSatisfiesProvider(_cache, _coordinator.ConfiguredResultQuality,
                        _settings.SourceLanguage, _settings.TargetLanguage, entry.Kind, _coordinator.NativeIdentityContext(entry.Kind), entry.Text)) break;
                _projectCatalogCompletedFrontier++;
            }
            return anchor.Ordinal < _projectCatalogCompletedFrontier;
        }
    }

    private void HoldProjectCatalogForUnresolved(IReadOnlyList<RuntimeResolvedProgressEntry> screen, bool forceClear = false)
    {
        var current = screen.LastOrDefault(static entry => entry.Observation.Kind == "dialogue");
        if (current is null && !forceClear) return;
        var text = current is null ? "" : TextIdentity.Canonicalize(current.Observation.Text);
        lock (_gameProcessGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _projectCatalogHoldForUnresolved && _projectUnresolvedText == text) return;
            _projectCatalogAnchor = null;
            _projectCatalogHoldForUnresolved = true;
            _coordinator.FollowChapter(-1);
            _projectUnresolvedText = text;
            if (_wholeProjectQueued || !OfflineTranslationEnabled || _backgroundWorkStarted == 0) return;
            _catalogRunCancellation?.Cancel();
            _coordinator.ResetProjectBackground();
            ScheduleCatalogPretranslation();
        }
    }

    public event Action<string>? StatusChanged;
    public event Action<string>? DebugMessage;
    public event Action<TranslationRuntime>? GameExited;

    public string DebugLogPath { get; }

    public string TimelinePath => _timeline.Path;

    public bool AttachedToExistingGame { get; private set; }

    public bool HasTerminalGameExited => Volatile.Read(ref _terminalGameExited) != 0;
    private bool RequiresBridgeHandshake => _game.Engine is GameEngineKind.RenPy or GameEngineKind.RpgMakerMv
        or GameEngineKind.RpgMakerMz or GameEngineKind.Godot or GameEngineKind.UnityIl2Cpp;
    internal bool WaitingForBridge => RequiresBridgeHandshake && !_server.HasReadyBridge;
    internal TranslationGroupsSnapshot TranslationGroups => _coordinator.TranslationGroups;
    internal TranslationProgressSnapshot ProgressSnapshot
    {
        get
        {
            var progress = _coordinator.ProgressSnapshot;
            if (SessionMode != TranslationSessionMode.OfflineOnly) return progress;
            // A project pass can also satisfy entries with native target text.
            // Such a line is never written as a fabricated cache translation.
            var catalog = Volatile.Read(ref _catalogActivity);
            if (catalog.Total == 0 && !catalog.Processed) return progress;
            return progress with
            {
                IsCatalogInitialized = true,
                TotalKnownLines = catalog.Total,
                TranslatedLines = Math.Min(catalog.Total, catalog.Translated + catalog.Cached)
            };
        }
    }
    internal TranslationCache TranslationCache => _cache;
    internal bool MatchesPair(string source, string target) => source == _settings.SourceLanguage && target == _settings.TargetLanguage;

    internal TranslationRuntimeActivitySnapshot ActivitySnapshot => new(
        _coordinator.ActivitySnapshot,
        Volatile.Read(ref _catalogActivity),
        Volatile.Read(ref _backgroundWorkStarted) != 0,
        Volatile.Read(ref _disposed) != 0,
        HasTerminalGameExited) { Progress = ProgressSnapshot };

    public static Task<TranslationRuntime> StartAsync(AppSettings settings) =>
        StartAsync(settings, progress: null, CancellationToken.None);

    public static Task<TranslationRuntime> StartAsync(
        AppSettings settings,
        IProgress<string>? progress,
        CancellationToken cancellationToken) => StartCoreAsync(settings, progress, cancellationToken, offline: false);

    public static Task<TranslationRuntime> StartOfflineAsync(AppSettings settings) =>
        StartOfflineAsync(settings, progress: null, CancellationToken.None);

    public static Task<TranslationRuntime> StartOfflineAsync(AppSettings settings, IProgress<string>? progress,
        CancellationToken cancellationToken) => StartCoreAsync(settings, progress, cancellationToken, offline: true);

    private static async Task<TranslationRuntime> StartCoreAsync(AppSettings settings, IProgress<string>? progress,
        CancellationToken cancellationToken, bool offline)
    {
        cancellationToken.ThrowIfCancellationRequested();

        progress?.Report(offline ? "正在读取项目脚本并准备离线预翻译…" : "正在识别游戏并准备文字桥；扫描完成即启动游戏，目录翻译随后在后台继续…");
        var game = GameDetector.Detect(settings.GameExecutable);
        if (!offline) GameLaunchPreflight.Validate(game);
        var bridgeOnlyEngine = game.Engine is GameEngineKind.Godot or GameEngineKind.UnityIl2Cpp;
        progress?.Report("正在检查游戏版本与本地资料库…");
        GameLibrary.CheckGame(game);
        using var indexLease = GameLibrary.LockIndex(game.ExecutablePath);
        var library = await Task.Run(() =>
        {
            var result = new GameLibrary(game, cancellationToken);
            LegacyArchive.Import(game, cancellationToken);
            return result;
        }, cancellationToken).ConfigureAwait(false);
        var dataDirectory = library.Data;
        var adapter = bridgeOnlyEngine ? StaticAdapterCatalog.For(game, settings, dataDirectory) : null;
        if (offline && bridgeOnlyEngine && adapter == null)
            throw new OfflineLiveOnlyException("当前游戏版本或源语言仅支持运行时读取文字，请使用开始游戏翻译。");
        FileStream? startupWriterLease = null;
        Process? existingGameProcess = null;
        try
        {
        var languagePlan = game.Engine == GameEngineKind.RenPy
            ? await Task.Run(() => RenPyLaunchLanguagePlan.Inspect(game.DataDirectory,
                settings.SourceLanguage, cancellationToken,settings.TargetLanguage), cancellationToken).ConfigureAwait(false)
            : null;
        if (offline && languagePlan?.RuntimeOnly == true)
            throw new OfflineLiveOnlyException("此项目的所选语言只能在游戏运行时读取，无法安全进行离线脚本预翻译。请使用开始游戏翻译。");
        var sourceLayer = languagePlan?.Layer;
        var bundledTargetHint = languagePlan?.Selection?.TargetName != null;
        if (settings.SourceLanguage=="auto" && languagePlan?.Selection is { Source:"en" or "ja" } selected)
            progress?.Report($"自动识别来源语言为{(selected.Source=="en" ? "英文" : "日文")}，使用{selected.SourceName ?? "游戏原文"}。");
        if (!bundledTargetHint) ValidateTranslationProviderPreflight(settings);
        Directory.CreateDirectory(dataDirectory);
        startupWriterLease = AcquireWriterLease(dataDirectory);
        if (languagePlan?.Notice is { } languageNotice) progress?.Report(languageNotice);
        RuntimeSession? previousSession = null;
        if (!offline) RuntimeSessionStore.TryOpenCompatibleLiveGame(dataDirectory, library.Launch.ExecutablePath,
            settings.SourceLanguage, settings.TargetLanguage, null,
            out previousSession, out existingGameProcess,
            game.Engine == GameEngineKind.Godot ? GodotGameAdapter.BridgeRevision : null,
            game.Engine == GameEngineKind.UnityIl2Cpp ? ModeLifeGameAdapter.BridgeRevision : null);
        var cache = await Task.Run(() => TranslationCache.OpenLibrary(library, settings.SourceLanguage,
            settings.TargetLanguage, cancellationToken, progress, languagePlan?.RuntimeSourceLanguage), cancellationToken).ConfigureAwait(false);
        if (game.Engine == GameEngineKind.Godot && GodotGameAdapter.HasCustomParagraph(game.ExecutablePath)) GodotGameAdapter.InstallReviewedText(cache, settings);
        if (cache.RejectedLanguageEntryCount > 0)
            progress?.Report($"已备份并移除 {cache.RejectedLanguageEntryCount} 条错误语种缓存；有效译文继续保留，缺失内容将重新翻译。");
        if (cache.RejectedRpgMakerEntryCount > 0)
            progress?.Report($"已备份并隔离 {cache.RejectedRpgMakerEntryCount} 条受旧控制码解析影响的自动译文；正常译文与人工校订保留，相关文本将重新翻译。备份：{cache.RpgMakerRepairBackupPath}");
        if (sourceLayer is not null)
            progress?.Report($"已识别游戏的 {sourceLayer.LanguageName} 语言层；未译对白将使用该语言，避免退回其他原始语言。");
        var debugLogPath = Path.Combine(dataDirectory, "capture-debug.log");
        var timeline = new TranslationTimeline(
            Path.Combine(dataDirectory, "translation-timeline.jsonl"));
        var debugLog = new RuntimeDiagnosticLog(debugLogPath);

        ITranslationProvider provider;
        try
        {
            provider = CreateTranslationProvider(settings, game, dataDirectory, progress, cache);
        }
        catch (InvalidOperationException exception) when (bundledTargetHint)
        {
            progress?.Report("检测到游戏已有目标语言；可正常启动。未译内容需要配置翻译服务：" + exception.Message);
            provider = new NativeLanguageOnlyProvider(exception.Message);
        }
        catch
        {
            debugLog.Dispose();
            timeline.Dispose();
            throw;
        }
        var coordinator = new TranslationCoordinator(
            cache,
            provider,
            settings,
            timeline: timeline) { AdapterCatalog = adapter };
        var server = new BridgeServer(
            coordinator,
            previousSession?.BridgePort ?? 0,
            timeline);
        var runtime = new TranslationRuntime(
            coordinator,
            server,
            timeline,
            debugLog,
            debugLogPath,
            dataDirectory,
            game,
            cache,
            settings);
        using var dlss5StartupCancellation = cancellationToken.Register(runtime._dlss5Startup.Stop);
        runtime._library = library;
        runtime._writerLease = startupWriterLease;
        startupWriterLease = null;
        runtime._launchLanguagePlan = languagePlan;
        runtime.ConfigureCatalogNativeLanguageScope();
        Volatile.Write(ref runtime._liveAttached, offline ? 0 : 1);
        if (offline)
        {
            runtime._dlss5Startup.Stop();
            runtime._dlss5Display.Stop();
            runtime.SetOfflineTranslationEnabled(true);
        }
        timeline.Record(
            "session_start",
            new TranslationTimelineFields(
                Source: game.ExecutablePath,
                Provider: provider.DisplayName,
                CacheRevision: cache.Revision,
                Outcome: offline ? "offline_project" : existingGameProcess is null ? "launch_new_game" : "attach_existing_game",
                Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["cacheEntries"] = cache.Count,
                }));

        var startupStage = "initialization";
        var startupStageStarted = Stopwatch.GetTimestamp();
        void BeginStartupStage(string stage)
        {
            startupStage = stage;
            startupStageStarted = Stopwatch.GetTimestamp();
            timeline.Record(
                "startup_stage",
                new TranslationTimelineFields(
                    Kind: stage,
                    Source: game.ExecutablePath,
                    Outcome: "started"));
        }

        void CompleteStartupStage(IReadOnlyDictionary<string, long>? counts = null)
        {
            timeline.Record(
                "startup_stage",
                new TranslationTimelineFields(
                    Kind: startupStage,
                    Source: game.ExecutablePath,
                    DurationMs: GetElapsedMilliseconds(startupStageStarted),
                    Outcome: "completed",
                    Counts: counts));
        }

        try
        {
            // Publish the shared interface lexicon before any bridge can render
            // a first menu; it must not depend on a provider response or scan.
            await cache.SavePendingAsync(cancellationToken).ConfigureAwait(false);
            BeginStartupStage("catalog_scan");
            var engineDiagnostics = new Dictionary<string, GameTextCatalogScanner.EngineDiagnostic>(StringComparer.Ordinal);
            var scanner = new GameTextCatalogScanner(diagnostic =>
            {
                IReadOnlyDictionary<string, long>? counts = diagnostic.SizeBytes is { } sizeBytes
                    ? new Dictionary<string, long>(StringComparer.Ordinal)
                    {
                        ["sizeBytes"] = sizeBytes,
                    }
                    : null;
                timeline.Record(
                    "catalog_scan_skipped",
                    new TranslationTimelineFields(
                        Kind: diagnostic.Kind,
                        Source: diagnostic.Source,
                        Node: diagnostic.Node,
                        Outcome: "skipped",
                        Detail: diagnostic.Reason,
                        Counts: counts));
            }, settings.SourceLanguage, sourceLayer, dataDirectory,
                RenPyNameSources.ForSession(offline && game.Engine==GameEngineKind.RenPy,
                    settings.SessionAdapter==null && provider is ResilientTranslationProvider,library.Launch.DataDirectory))
            {
                AutoLanguageResolved = true,
                OnEngineDiagnostic = report => engineDiagnostics.TryAdd(report.Text, report),
            };
            progress?.Report(offline ? "正在读取游戏目录、封包与程序集；无需启动游戏…" : "正在快速扫描游戏目录、封包与程序集；扫描完成即启动游戏，不等待全量翻译…");
            IReadOnlyList<CatalogEntry> catalogEntries = [];
            if (adapter is not null)
            {
                try
                {
                    catalogEntries = await Task.Run(() => adapter.Read(game, cancellationToken), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!offline && ex is not OperationCanceledException)
                {
                    progress?.Report("当前版本的静态文字读取失败，保留游戏内实时翻译功能。" + ex.Message);
                }
            }
            else if (!bridgeOnlyEngine && languagePlan?.RuntimeOnly != true)
                catalogEntries = await scanner.ScanAsync(game, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            CompleteStartupStage(new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["entries"] = catalogEntries.Count,
                ["skippedItems"] = scanner.SkippedItemCount,
                ["engineDiagnostics"] = engineDiagnostics.Count,
            });

            if (languagePlan?.Selection?.TargetName is { } nativeTarget && catalogEntries.Count>0)
            {
                var count = await Task.Run(()=>RenPyBundledTarget.Import(game.DataDirectory,settings.SourceLanguage,
                    settings.TargetLanguage,nativeTarget,sourceLayer,catalogEntries,cache,
                    coordinator.NativeIdentityContext("dialogue"),cancellationToken),cancellationToken).ConfigureAwait(false);
                progress?.Report($"检测到自带语言 {nativeTarget}，本次复用 {count} 条，未覆盖的内容继续翻译。");
            }
            var recalled = cache.RecallCatalog(catalogEntries, settings.SourceLanguage, settings.TargetLanguage, cancellationToken);
            // Freeze the occurrences once. Quarantine and chapter attachment must
            // agree on the same source order and the same story boundaries.
            cancellationToken.ThrowIfCancellationRequested();
            var catalog = catalogEntries.ToArray();
            StoryChapterIndex? storyIndex = null;
            if (game.Engine is GameEngineKind.RenPy or GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
            {
                storyIndex = new StoryChapterIndex(catalog, game.Engine);
                var shifted = cache.QuarantineShiftedDialogue(catalog, settings.SourceLanguage,
                    settings.TargetLanguage, coordinator.NativeIdentityContext("dialogue"), cancellationToken, game.Engine, storyIndex);
                if (shifted > 0) progress?.Report($"已隔离 {shifted} 条混入行号、重复或错位的机器对白，将按原章节重译。");
            }
            await cache.SavePendingAsync(cancellationToken).ConfigureAwait(false);
            if (cache.MemoryCount != 0) progress?.Report($"资料库中有 {cache.MemoryCount} 条候选译文，本次按原文和语境恢复 {recalled} 条。");
            BeginStartupStage("catalog_save");
            var catalogPath = Path.Combine(dataDirectory, "game-text-catalog.json");
            await scanner.SaveCatalogAsync(catalogPath, catalogEntries, cancellationToken, engineDiagnostics.Values)
                .ConfigureAwait(false);
            library.Commit();
            runtime._catalogEntries = catalog;
            runtime._catalogSourceBatchIndex = new CatalogSourceBatchIndex(catalog, cancellationToken);
            coordinator.AttachChapters(catalog, dataDirectory, game.Engine,
                catalogIndex: runtime._catalogSourceBatchIndex, catalogToken: cancellationToken, storyIndex: storyIndex);
            CompleteStartupStage(new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["entries"] = catalogEntries.Count,
            });
            progress?.Report(!offline && bridgeOnlyEngine
                ? "正在准备游戏运行副本，启动后翻译当前画面…"
                : offline
                    ? $"扫描完成：发现 {catalogEntries.Count} 条目录记录，已保存 {catalogPath}。正在准备离线预翻译…"
                    : $"扫描完成：发现 {catalogEntries.Count} 条目录记录，已保存 {catalogPath}。正在启动文字桥和游戏，剩余翻译将在后台继续…");

            if (offline)
            {
                progress?.Report($"项目已就绪：发现 {catalogEntries.Count} 条目录记录；开始离线预翻译，可随时进入游戏翻译。");
                return runtime;
            }
            await runtime.AttachLiveCoreAsync(existingGameProcess, progress, cancellationToken).ConfigureAwait(false);
            existingGameProcess = null;
            return runtime;
        }
        catch (Exception startupFailure)
        {
            var cancelled = startupFailure is OperationCanceledException;
            Volatile.Write(ref runtime._startupFailed, cancelled ? 0 : 1);
            Volatile.Write(ref runtime._startupCancelled, cancelled ? 1 : 0);
            timeline.Record(
                cancelled ? "startup_stage" : "startup_error",
                new TranslationTimelineFields(
                    Kind: startupStage,
                    Source: game.ExecutablePath,
                    DurationMs: GetElapsedMilliseconds(startupStageStarted),
                    Outcome: cancelled ? "cancelled" : "failed",
                    Detail: ClassifyStartupFailure(startupFailure)));
            if (runtime._gameProcess is null)
            {
                existingGameProcess?.Dispose();
            }

            try
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException(
                    "启动失败，且翻译运行时清理也发生错误。",
                    startupFailure,
                    cleanupFailure);
            }

            ExceptionDispatchInfo.Capture(startupFailure).Throw();
            throw;
        }
        }
        finally
        {
            startupWriterLease?.Dispose();
            existingGameProcess?.Dispose();
        }
    }

    private static long GetElapsedMilliseconds(long startedTimestamp) =>
        Math.Max(0L, (long)Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds);

    private static string ClassifyStartupFailure(Exception exception) => exception switch
    {
        OperationCanceledException => "cancelled",
        UnauthorizedAccessException => "access_denied",
        InvalidDataException when string.Equals(
            exception.Message,
            "Invalid pickle string length.",
            StringComparison.Ordinal) => "invalid_pickle_string_length",
        InvalidDataException => "invalid_catalog_data",
        SocketException => "socket_error",
        IOException => "io_error",
        System.ComponentModel.Win32Exception => "process_launch_error",
        ArgumentException => "invalid_argument",
        InvalidOperationException => "invalid_operation",
        _ => "unexpected_error",
    };

    public async Task AttachLiveGameAsync(IProgress<string>? progress = null,
        CancellationToken cancellationToken = default, bool? enableDlss5 = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _runtimeMissMonitorCancellation.Token);
        await _liveAttachGate.WaitAsync(linked.Token).ConfigureAwait(false);
        Process? existing = null;
        var attachmentStarted = false;
        try
        {
            Task? detach;
            lock (_gameProcessGate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (SessionMode == TranslationSessionMode.LiveAttached) return;
                detach = _liveDetachCompletion?.Task;
            }
            if (detach is not null) await detach.WaitAsync(linked.Token).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            GameLaunchPreflight.Validate(_game);
            RuntimeSessionStore.TryOpenCompatibleLiveGame(_dataDirectory, ProcessIdentity.ExecutablePath,
                _settings.SourceLanguage, _settings.TargetLanguage, null,
                out var session, out existing,
                _game.Engine == GameEngineKind.Godot ? GodotGameAdapter.BridgeRevision : null,
                _game.Engine == GameEngineKind.UnityIl2Cpp ? ModeLifeGameAdapter.BridgeRevision : null);
            if (session is not null)
            {
                if (_bridgePort > 0 && session.BridgePort != _bridgePort)
                    throw new InvalidOperationException("运行中的游戏使用不同的文字桥端口。请先手动重启游戏，再开始翻译。");
                if (_bridgePort == 0) _server.ConfigurePort(session.BridgePort);
            }
            attachmentStarted = true;
            await AttachLiveCoreAsync(existing, progress, linked.Token, enableDlss5).ConfigureAwait(false);
            existing = null;
        }
        catch
        {
            if (!attachmentStarted) throw;
            // Keep the same cache owner and offline producer. Only release our
            // process handle; the player owns the lifetime of any launched game.
            lock (_gameProcessGate)
            {
                if (_gameProcess is not null)
                {
                    _gameProcess.Exited -= GameProcessExited;
                    _gameProcess.Dispose();
                    _gameProcess = null;
                }
                _bridgeProcessIdentified = false;
                Volatile.Write(ref _liveAttached, 0);
                Volatile.Write(ref _liveAttachmentRequested, 0);
                Volatile.Write(ref _terminalGameExited, 0);
            }
            ResumeOfflineAfterDetach();
            throw;
        }
        finally { existing?.Dispose(); _liveAttachGate.Release(); }
    }

    private async Task AttachLiveCoreAsync(Process? existingGameProcess, IProgress<string>? progress,
        CancellationToken cancellationToken, bool? enableDlss5 = null)
    {
        await _dlss5DetachCleanup.WaitAsync(cancellationToken).ConfigureAwait(false);
        var dlssAttachmentRevision = Interlocked.Increment(ref _dlss5AttachmentRevision);
        // An offline session may predate a change to this game's launch preference.
        // Keep the original stores and their notification subscriptions for the session.
        var useDlss5 = enableDlss5 ?? _settings.EnableDlss5;
        Volatile.Write(ref _dlss5Status, useDlss5 ? "DLSS 5：正在验证渲染支持…" : "DLSS 5：已关闭。");
        _dlss5Startup.PrepareForAttach(useDlss5);
        _dlss5Display.PrepareForAttach(useDlss5);
        Volatile.Write(ref _liveAttachmentRequested, 1);
        if (OfflineTranslationEnabled)
        {
            lock (_gameProcessGate)
            {
                _projectCatalogHoldForUnresolved = true;
                _projectCatalogAnchor = null;
                // A queue owner must never see an unowned cancellation while
                // waiting for the game process or the first screen to appear.
                if (!_wholeProjectQueued)
                {
                    _catalogRunCancellation?.Cancel();
                    _coordinator.ResetProjectBackground();
                }
            }
        }
        var startupStage = "bridge_start";
        var startupStageStarted = Stopwatch.GetTimestamp();
        void BeginStartupStage(string stage)
        {
            startupStage = stage;
            startupStageStarted = Stopwatch.GetTimestamp();
            _timeline.Record("startup_stage", new TranslationTimelineFields(Kind: stage, Source: _game.ExecutablePath, Outcome: "started"));
        }
        void CompleteStartupStage() => _timeline.Record("startup_stage", new TranslationTimelineFields(
            Kind: startupStage, Source: _game.ExecutablePath,
            DurationMs: GetElapsedMilliseconds(startupStageStarted), Outcome: "completed"));
        using var cancellationRegistration = cancellationToken.Register(() => _dlss5Startup.Stop());
            BeginStartupStage("bridge_start");
            int port;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                port = _bridgePort > 0 ? _bridgePort : _server.Start();
            }
            catch (SocketException exception) when (existingGameProcess is not null)
            {
                throw new InvalidOperationException(
                    "热修重连端口仍被旧翻译器占用。请先关闭旧翻译器，但不要关闭游戏，然后重新启动新版。",
                    exception);
            }

            this._bridgePort = port;
            CompleteStartupStage();

            if (useDlss5)
            {
                void ReportDlss5(string text)
                {
                    Volatile.Write(ref this._dlss5Status, text);
                    this.ForwardStatus(text);
                    progress?.Report(text);
                }
                if (_game.Engine != GameEngineKind.RenPy)
                {
                    ReportDlss5("DLSS 5：当前游戏引擎暂不支持，继续正常翻译。");
                    this._dlss5Startup.Fail("engine_unsupported");
                }
                else if (existingGameProcess is not null)
                {
                    ReportDlss5("DLSS 5：接管已运行游戏时不改变渲染，下次从翻译器启动游戏生效。");
                    this._dlss5Startup.Fail("existing_game");
                }
                else if (GameDetector.GetRenPyRenderingCompatibility(_game) is { CanAttempt: false } engineCompatibility)
                {
                    ReportDlss5("DLSS 5：" + Dlss5FailureReason.Describe(engineCompatibility.ReasonCode)
                        + "继续使用原始画面和翻译功能。");
                    this._dlss5Startup.Fail(engineCompatibility.ReasonCode);
                }
                else
                {
                    ReportDlss5("DLSS 5：正在验证渲染支持…");
                    try
                    {
                        var capability = await Dlss5RuntimeSupport.Shared.CheckAsync(cancellationToken).ConfigureAwait(false);
                        if (capability.IsSupported)
                            this._dlss5Session = await Dlss5GameSession.StartAsync(capability,
                                ReportDlss5, cancellationToken, signal =>
                                {
                                    if (dlssAttachmentRevision == Volatile.Read(ref _dlss5AttachmentRevision)) HandleDlss5Signal(signal);
                                },
                                this._dlss5Display.Acknowledge).ConfigureAwait(false);
                        else
                        {
                            ReportDlss5(capability.Message + "继续使用原始画面和翻译功能。");
                            this._dlss5Startup.Fail(capability.ReasonCode);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        ReportDlss5("DLSS 5：渲染组件未能启动，继续使用原始画面和翻译功能。");
                        this._dlss5Startup.Fail(Dlss5FailureReason.FromException(exception));
                    }
                }
            }

            var bridgeStartupAtUtc = DateTime.UtcNow;
            Process process;
            if (existingGameProcess is not null)
            {
                BeginStartupStage("game_attach");
                process = existingGameProcess;
            }
            else
            {
                BeginStartupStage("game_launch");
                cancellationToken.ThrowIfCancellationRequested();
                var library = _library ?? throw new InvalidOperationException("尚未准备游戏资料库。");
                await Task.Run(() => GameReplica.Prepare(library, cancellationToken, progress), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                process = new GameLauncher().Launch(library.Launch, port, _settings, _cache.Path,
                    null,
                    _launchLanguagePlan?.RuntimeSourceLanguage,
                    this._dlss5Session?.LaunchConfiguration, library.Source, _launchLanguagePlan?.Selection,
                    _coordinator.AdapterCatalog is { Engine: GameEngineKind.Godot } godot
                        ? GodotLaunchText.Build(godot, _catalogEntries ?? [], _cache, _settings,
                            _coordinator.ConfiguredResultQuality, cancellationToken)
                        : null);
            }
            CompleteStartupStage();
            this.AttachedToExistingGame = existingGameProcess is not null;
            BeginStartupStage("runtime_attach");
            lock (_gameProcessGate)
            {
                Volatile.Write(ref _liveAttached, 1);
                // Change to the live admission policy once. Schedule awaits
                // the previous producer and rechecks its committed cache.
                if (_wholeProjectQueued && _backgroundWorkStarted != 0 && !OfflineProgressSnapshot.IsFinished)
                {
                    _catalogRunCancellation?.Cancel();
                    _coordinator.ResetProjectBackground();
                    ScheduleCatalogPretranslation();
                }
            }
            this.AttachGameProcess(process, existingGameProcess is not null);
            existingGameProcess = null; // The runtime now owns this process handle.
            CompleteStartupStage();
            if (this.RequiresBridgeHandshake)
            {
                BeginStartupStage("bridge_handshake");
                progress?.Report("游戏已启动，正在等待游戏文字桥连接；连接成功即开始翻译…");
                await BridgeStartupMonitor.WaitAsync(
                    () => _server.HasReadyBridge, _server.FirstReady,
                    () => this.HasTerminalGameExited,
                    Path.Combine(_dataDirectory, _game.Engine == GameEngineKind.UnityIl2Cpp
                        ? ModeLifeGameAdapter.StartupLog : "rpgmaker-bridge-startup-error.log"),
                    bridgeStartupAtUtc, TimeSpan.FromSeconds(_game.Engine == GameEngineKind.RenPy ? 90 : 30), cancellationToken,
                    _game.Engine == GameEngineKind.RenPy ? ProcessIdentity.RootDirectory : null).ConfigureAwait(false);
                CompleteStartupStage();
                progress?.Report("游戏文字桥已连接，正在准备当前画面与后续文本翻译。");
            }
    }

    public bool TryStartBackgroundWork()
    {
        lock (_gameProcessGate)
        {
            if (Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _terminalGameExited) != 0
                || _backgroundWorkStarted != 0
                || _catalogEntries is null)
            {
                return false;
            }

            // UI ownership has been established. Start the loops exactly once
            // even if the just-confirmed bridge disconnected in the meantime;
            // their admission gates wait for reconnection without losing work.
            _backgroundWorkStarted = 1;
            // Ren'Py has live capture/route telemetry. Do not occupy its provider
            // slots with the beginning of an unrelated catalog before the first
            // screen arrives. Other engines retain cold scanning until anchored.
            if (_game.Engine is GameEngineKind.Godot or GameEngineKind.UnityIl2Cpp)
            {
                if (OfflineTranslationEnabled) ScheduleCatalogPretranslation();
                return true;
            }
            if (_game.Engine == GameEngineKind.RenPy && !OfflineTranslationEnabled)
                _coordinator.SuspendColdBackground();
            var catalogEntries = _catalogEntries;
            _runtimeMissMonitorTask = Task.Run(
                () => RunRuntimeMissMonitorAsync(_runtimeMissMonitorCancellation.Token));
            ScheduleCatalogPretranslation();
            return true;
        }
    }

    internal static FileStream AcquireWriterLease(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        Directory.CreateDirectory(dataDirectory);
        var leasePath = Path.Combine(dataDirectory, "translator-writer.lock");
        try
        {
            // Readers may inspect the stable marker, but another controller
            // cannot acquire write access while this runtime owns the lease.
            return new FileStream(
                leasePath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.Read);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                "此游戏已有一个翻译器控制器正在运行。请先停止旧翻译器；无需关闭游戏，然后再重试。",
                exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new InvalidOperationException(
                $"无法获取翻译缓存单写者锁，请检查目录权限：{dataDirectory}",
                exception);
        }
    }

    private async Task RunRuntimeMissMonitorAsync(CancellationToken cancellationToken)
    {
        ForwardStatus("运行时增量补漏已启动：新出现的战斗、技能和提示文本会优先翻译并写入本地译库。");
        await MonitorRuntimeMissesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunProjectPretranslationAsync(IReadOnlyList<CatalogEntry> entries, CatalogSourceAnchor? preferredAnchor,
        bool restrictToPreferredSourceSuffix,
        CancellationToken cancellationToken, string? sharedRetryLayer)
    {
        OfflineFailureSummary? failure = null;
        var progress = new InlineProgress(ForwardStatus, value =>
        {
            Volatile.Write(ref _catalogActivity, value);
            Volatile.Write(ref _offlineScanning, 0);
            Interlocked.Increment(ref _offlineScanVersion);
        }, () => Interlocked.Increment(ref _offlineScanVersion));
        bool Finish(OfflineFaultStage? fault = null)
        {
            lock (_gameProcessGate)
            {
                // A cancelled producer may be winding down after a pause,
                // attachment or re-anchor. Never finish the replacement pass.
                if (cancellationToken.IsCancellationRequested) return false;
                var activity = Volatile.Read(ref _catalogActivity);
                var missing = Math.Max(0, activity.Total - activity.Translated - activity.Cached);
                var failed = fault.HasValue || activity.Total == 0 || missing != 0
                    || _coordinator.RequiredResultQuality < _coordinator.ConfiguredResultQuality;
                var terminal = activity with
                {
                    Processed = true, Failed = missing, HasError = failed,
                    FaultStage = fault,
                    Failure = missing > 0 && !fault.HasValue ? failure : null
                };
                terminal = ReconcileChapterRetry(terminal,cancellationToken);
                Volatile.Write(ref _offlineScanning, 0);
                Volatile.Write(ref _offlineTerminal, terminal);
                Volatile.Write(ref _catalogActivity, terminal);
                return !terminal.HasError;
            }
        }
        Volatile.Write(ref _offlineScanning, 1);
        Volatile.Write(ref _catalogActivity, new CatalogActivitySnapshot());
        bool saveStarted = false;
        try
        {
            // Only the explicit tail retry shares a previous pass's foreground coordinator.
            // This runs after the old producer drains and before the new pass admits jobs.
            if (sharedRetryLayer != null)
                await _coordinator.ResetSharedRetryCooldownsAsync(sharedRetryLayer, cancellationToken).ConfigureAwait(false);
            await PretranslateProjectAsync(entries, _coordinator, _cache, _settings, progress, cancellationToken,
                    preferredAnchor, restrictToPreferredSourceSuffix, SessionMode == TranslationSessionMode.LiveAttached,
                    reportFailure: summary => failure = summary,
                    catalogIndex: ReferenceEquals(entries, _catalogEntries) ? _catalogSourceBatchIndex : null)
                .ConfigureAwait(false);
            saveStarted = true;
            await _cache.SavePendingAsync(cancellationToken).ConfigureAwait(false);
            if (restrictToPreferredSourceSuffix)
            {
                Volatile.Write(ref _offlineScanning, 0);
                ForwardStatus(preferredAnchor is null ? "等待可识别的剧情位置。"
                    : Volatile.Read(ref _catalogActivity).Failed > 0 ? "部分章节未能完成，保留原文。"
                    : "当前位置的后续剧情已翻完，等待下一剧情锚点。");
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            var complete = Finish();
            cancellationToken.ThrowIfCancellationRequested();
            ForwardStatus(complete ? "项目离线预翻译已完成；已保存译文，可随时开始游戏翻译。"
                : "离线预翻译已结束，部分脚本不可读或译文未完成；已保存可用译文。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref _catalogActivity, Volatile.Read(ref _catalogActivity) with { WasCancelled = true });
            ForwardStatus("离线预翻译已暂停；已保存译文保留，继续时会跳过已完成内容。");
        }
        catch (Exception exception)
        {
            // A worker can exit after publishing valid siblings. Flush them
            // before reporting the failure to an owner moving to another game.
            if (!saveStarted && !cancellationToken.IsCancellationRequested)
            {
                try { await _cache.SavePendingAsync(cancellationToken).ConfigureAwait(false); }
                catch (Exception saveFailure) { ForwardDebug("离线预翻译保存失败：" + saveFailure.Message); }
            }
            Finish(saveStarted ? OfflineFaultStage.Save
                : Volatile.Read(ref _offlineScanning) != 0 ? OfflineFaultStage.Scan : OfflineFaultStage.Translate);
            ForwardDebug("离线预翻译失败：" + exception.Message);
            ForwardStatus("离线预翻译失败；已保存译文保留，可继续游戏翻译。");
        }
        finally { Volatile.Write(ref _offlineScanning, 0); }
    }

    // Static source neighbors are references, not a claim that a branch ran.
    // The same coordinator/cache keys serve offline requests and visible text.
    internal static async Task PretranslateProjectAsync(IReadOnlyList<CatalogEntry> entries,
        TranslationCoordinator coordinator, TranslationCache cache, AppSettings settings,
        IProgress<string>? progress, CancellationToken cancellationToken, CatalogSourceAnchor? preferredAnchor = null,
        bool restrictToPreferredSourceSuffix = false, bool liveSession = false,
        Action<OfflineFailureSummary>? reportFailure = null, CatalogSourceBatchIndex? catalogIndex = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var index = catalogIndex ?? new CatalogSourceBatchIndex(entries, cancellationToken);
        coordinator.IndexTranslationGroups(entries, index, cancellationToken);
        // Keep the original ordinal until cache, native coverage and suffix
        // checks finish. Cached rows never need a prompt or its neighbours.
        var ordered = new List<(CatalogEntry Entry, CatalogSourceBatch? Source, int Position)>(
            CatalogCachePlan.Current.Capacity(entries.Count, 384));
        var admission = new CatalogAdmission(cache.UsesRenPySyntax, cache.UsesRpgMakerTextSyntax,
            CatalogCachePlan.Current.Capacity(entries.Count, 512));
        var matchRole = CatalogSchedule.MatchRoles(entries, settings, cancellationToken, coordinator.ChapterNumber);
        var scan = progress as InlineProgress;
        foreach (var source in index.Sources.OrderBy(source => preferredAnchor is not null
                     && string.Equals(source.Source, preferredAnchor.Batch.Source, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                     .ThenBy(static source => source.Source, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = preferredAnchor is not null
                && string.Equals(source.Source, preferredAnchor.Batch.Source, StringComparison.OrdinalIgnoreCase)
                ? Math.Clamp(preferredAnchor.Ordinal, 0, source.Entries.Count) : 0;
            foreach (var position in Enumerable.Range(first, source.Entries.Count - first)
                         .Concat(Enumerable.Range(0, first)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                scan?.Advance();
                var entry = source.Entries[position]; // Already canonical in the index.
                if (!admission.Admit(entry, entry.Text)) continue;
                ordered.Add((matchRole(entry), source, position));
            }
        }
        // Source-less inventory/history records retain exact identity and no
        // invented neighboring story context. They cannot become the live head.
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            scan?.Advance();
            var text = TextIdentity.Canonicalize(entry.Text);
            if (!admission.Admit(entry, text)) continue;
            var candidate = matchRole(entry with { Text = text });
            ordered.Add((candidate, null, -1));
        }
        var pending = new List<(CatalogEntry Entry, GameTranslationContext Context)>();
        // Admissions are contiguous by source even when the preferred file
        // wraps. Keep at most one source's ordinal array for this pass.
        CatalogSourceBatch? lastSource = null;
        int[] dialoguePositions = [];
        var roles = new Dictionary<string, GameTranslationContext>(StringComparer.Ordinal);
        void AddPending((CatalogEntry Entry, CatalogSourceBatch? Source, int Position) item)
        {
            var (entry, source, position) = item;
            // Grouped UI constructs its final prompt from the role and
            // choice history. Chapters submit their own dialogue context.
            // Only individually scheduled rows need neighbouring lines here.
            if (coordinator.CanGroupLocalWork || coordinator.ChapterNumber(entry) >= 0)
            {
                var role = CatalogSchedule.Role(entry);
                if (!roles.TryGetValue(role, out var context))
                    roles.Add(role, context = new GameTranslationContext(Kind: role));
                pending.Add((entry, context));
                return;
            }
            if (source == null)
            {
                pending.Add((entry, new GameTranslationContext(Kind: CatalogSchedule.Role(entry),
                    Utterance: GameTranslationContext.Visible(entry.Text, GameTranslationContext.UtteranceCharacters))));
                return;
            }
            if (!ReferenceEquals(source, lastSource))
            {
                lastSource = source;
                dialoguePositions = source.Entries.Select((row, ordinal) => (row, ordinal))
                    .Where(static pair => pair.row.Kind == "dialogue").Select(static pair => pair.ordinal).ToArray();
            }
            var insertion = Array.BinarySearch(dialoguePositions, position);
            var previousEnd = insertion >= 0 ? insertion : ~insertion;
            var followingStart = insertion >= 0 ? insertion + 1 : ~insertion;
            var previous = dialoguePositions.Skip(Math.Max(0, previousEnd - 8)).Take(Math.Min(previousEnd, 8))
                .Select(ordinal => source.Entries[ordinal].Text);
            var following = dialoguePositions.Skip(followingStart).Take(2).Select(ordinal => source.Entries[ordinal].Text);
            var related = source.Entries.Skip(Math.Max(0, position - 4)).Take(9)
                .Where(static neighbor => neighbor.Kind is "menu" or "ui").Select(static neighbor => neighbor.Text);
            pending.Add((entry, new GameTranslationContext(
                Previous: GameTranslationContext.PreviousLines(previous), Kind: CatalogSchedule.Role(entry),
                Following: GameTranslationContext.RelatedLines(following),
                Related: GameTranslationContext.RelatedLines(related),
                Utterance: GameTranslationContext.Visible(entry.Text, GameTranslationContext.UtteranceCharacters))));
        }
        var startChapter = coordinator.AnchorChapter(preferredAnchor);
        var allowed = restrictToPreferredSourceSuffix
            ? preferredAnchor?.Batch.Entries.Skip(preferredAnchor.Ordinal)
                .Select(static entry => TextIdentity.Canonicalize(entry.Text)).ToHashSet(StringComparer.Ordinal)
                ?? new HashSet<string>(StringComparer.Ordinal)
            : null;
        var cached = 0;
        foreach (var item in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            scan?.Advance();
            var identityContext = coordinator.NativeIdentityContext(item.Entry.Kind);
            coordinator.ObserveProgress(item.Entry.Kind, identityContext, item.Entry.Text);
            if (NativeTextPolicy.IsAlreadyChinese(item.Entry.Text, settings.TargetLanguage, settings.SourceLanguage, coordinator.NativeSourceLanguageHint)
                || CacheSatisfiesProvider(cache, coordinator.ConfiguredResultQuality, settings.SourceLanguage,
                    settings.TargetLanguage, item.Entry.Kind, identityContext, item.Entry.Text)
                    && !coordinator.NeedsChoiceReview(item.Entry,identityContext)
                || coordinator.TryReuseRuntimeUi(item.Entry.Kind, identityContext, item.Entry.Text, cancellationToken, out _)) cached++;
            else if (allowed is null) AddPending(item);
            else
            {
                // The story follows the player's position. Names and independent
                // interface labels may live in entirely different script files.
                var chapter = coordinator.ChapterNumber(item.Entry);
                if (chapter >= 0 && startChapter >= 0 ? chapter >= startChapter
                    : allowed.Contains(item.Entry.Text) || preferredAnchor is not null
                        && settings.SequentialTranslation && chapter < 0 && item.Entry.Kind != "dialogue")
                    AddPending(item);
            }
        }
        coordinator.MarkProgressCatalogInitialized();
        var translated = 0;
        var failed = 0;
        // Per-pass only. A cancelled/retired producer cannot publish into a
        // new session. Keep the chapter's raw row count separate from the
        // unique project deficit computed by the final cache verification.
        var failures = new Dictionary<int, OfflineChapterFailure>();
        void ChapterFailed(OfflineChapterFailure issue) => failures[issue.Chapter - 1] = issue;
        ReportCatalogProgress(progress, ordered.Count, translated, cached, failed);
        void VerifyCompletedPass()
        {
            if (restrictToPreferredSourceSuffix) return;
            // The same original may occur in a later intact chapter. That
            // chapter can satisfy an earlier miss after its callback ran.
            // Conversely, receiving a result does not guarantee publication.
            int satisfied = 0;
            var unresolved = new SortedDictionary<int, OfflineChapterFailure>();
            var remainingByKind = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (entry, _, _) in ordered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scan?.Advance();
                if (NativeTextPolicy.IsAlreadyChinese(entry.Text, settings.TargetLanguage,
                    settings.SourceLanguage, coordinator.NativeSourceLanguageHint)
                    || CacheSatisfiesProvider(cache, coordinator.ConfiguredResultQuality, settings.SourceLanguage,
                        settings.TargetLanguage, entry.Kind, coordinator.NativeIdentityContext(entry.Kind), entry.Text))
                    satisfied++;
                else
                {
                    var category = OfflineFailureSummary.Category(entry.Kind);
                    remainingByKind[category] = remainingByKind.GetValueOrDefault(category) + 1;
                    coordinator.MarkUnresolvedGroupRow(entry, coordinator.NativeIdentityContext(entry.Kind));
                    if (failures.Count > 0 && failures.TryGetValue(coordinator.ChapterNumber(entry), out var issue))
                        unresolved[issue.Chapter] = issue;
                }
            }
            // Bound the queue report even if many chapters fail. Never blame
            // a chapter whose remaining keys were supplied by a later sibling.
            if (satisfied < ordered.Count)
                reportFailure?.Invoke(new(ordered.Count - satisfied, unresolved.Count, unresolved.Values.Take(3).ToArray())
                {
                    RemainingByKind = remainingByKind,
                    ServiceError = TranslatorLab.Adapters.ServiceFailureInfo.For(settings.SessionAdapter)
                });
            if (satisfied == cached + translated && failed == ordered.Count - satisfied) return;
            int previous = Math.Min(cached, satisfied);
            ReportCatalogProgress(progress, ordered.Count, satisfied - previous, previous, ordered.Count - satisfied);
        }
        // Submit chapters directly. The legacy per-screen queue is only for
        // inventory, menus and other text without a script boundary.
        var grouped = pending.ToLookup(item => coordinator.ChapterNumber(item.Entry));
        var groups = grouped.Where(g => g.Key >= 0)
            .OrderBy(g => g.Key < startChapter).ThenBy(g => g.Key).ToArray();
        if (coordinator.CanGroupLocalWork)
        {
            var byNumber = groups.ToDictionary(g => g.Key, g => g.Select(x => x.Entry).ToArray());
            var preparedChoices = new HashSet<string>(StringComparer.Ordinal);
            void Finished(int number, IReadOnlyList<CatalogEntry>? ui)
            {
                foreach (var entry in ui ?? byNumber[number])
                {
                    // A published option counts now. A rejected draft is only
                    // final after the intact chapter has also had its turn.
                    if (ui==null && entry.Kind=="menu" && preparedChoices.Contains(entry.Text)) continue;
                    bool early = ui!=null && entry.Kind=="menu" && coordinator.ChapterNumber(entry)>=0;
                    if (CacheSatisfiesProvider(cache, coordinator.ConfiguredResultQuality, settings.SourceLanguage,
                        settings.TargetLanguage, entry.Kind, coordinator.NativeIdentityContext(entry.Kind), entry.Text))
                    {
                        if (early) preparedChoices.Add(entry.Text);
                        translated++;
                    }
                    else if (!early) failed++;
                }
                ReportCatalogProgress(progress, ordered.Count, translated, cached, failed);
            }
            await coordinator.RunCatalogGroupsAsync(groups.Select(g => g.Key),
                grouped[-1], liveSession,
                Finished, cancellationToken, ChapterFailed,
                groups.SelectMany(g=>g).Where(row=>row.Entry.Kind=="menu")).ConfigureAwait(false);
            VerifyCompletedPass();
            return;
        }
        async Task RunChapters()
        {
            foreach (var group in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await coordinator.EnsureChapterAsync(group.Key, cancellationToken, chapterFailed: ChapterFailed).ConfigureAwait(false);
                foreach (var item in group)
                {
                    var entry = item.Entry;
                    if (CacheSatisfiesProvider(cache, coordinator.ConfiguredResultQuality, settings.SourceLanguage,
                        settings.TargetLanguage, entry.Kind, coordinator.NativeIdentityContext(entry.Kind), entry.Text))
                        translated++;
                    else failed++;
                }
                ReportCatalogProgress(progress, ordered.Count, translated, cached, failed);
            }
        }

        async Task RunRows(CatalogSchedule.Phase phase)
        {
            var rows=phase.Rows;
            var inFlight = new List<Task<bool>>();
            var next = 0;
            while (next < rows.Length || inFlight.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (next < rows.Length && inFlight.Count < MaximumCatalogRequestsInFlight && !phase.Yield())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = rows[next++];
                    phase.Completed(item.Entry);
                    var handle = coordinator.RequestWithState(item.Entry.Kind, item.Entry.Text,
                        nodeId: item.Entry.Node, branchPath: item.Entry.Source,
                        priority: TranslationCoordinator.RequestPriority.Background, catalogContext: item.Context,
                        admissionCancellationToken: cancellationToken);
                    inFlight.Add(WaitForProjectItemAsync(handle, item.Entry, coordinator, cache, settings, cancellationToken));
                }
                if (inFlight.Count==0) break;
                var done = await Task.WhenAny(inFlight).WaitAsync(cancellationToken).ConfigureAwait(false);
                inFlight.Remove(done);
                if (await done.ConfigureAwait(false)) translated++;
                else failed++;
                ReportCatalogProgress(progress, ordered.Count, translated, cached, failed);
            }
        }

        await CatalogSchedule.RunAsync(grouped[-1], RunRows, RunChapters, settings, cancellationToken).ConfigureAwait(false);
        VerifyCompletedPass();
    }

    private static async Task<bool> WaitForProjectItemAsync(TranslationCoordinator.RequestHandle handle,
        CatalogEntry entry, TranslationCoordinator coordinator, TranslationCache cache, AppSettings settings,
        CancellationToken cancellationToken)
    {
        await handle.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        // Refining providers may return a draft first; the terminal cache is the
        // completion criterion, and failed/rejected requests are never looped.
        return CacheSatisfiesProvider(cache, coordinator.ConfiguredResultQuality, settings.SourceLanguage,
            settings.TargetLanguage, entry.Kind, coordinator.NativeIdentityContext(entry.Kind), entry.Text)
            || NativeTextPolicy.IsAlreadyChinese(entry.Text, settings.TargetLanguage, settings.SourceLanguage, coordinator.NativeSourceLanguageHint);
    }

    private async Task RunCatalogPretranslationAsync(
        IReadOnlyList<CatalogEntry> catalogEntries,
        CancellationToken cancellationToken)
    {
        var progress = new InlineProgress(ForwardStatus,
            value => Volatile.Write(ref _catalogActivity, value));
        try
        {
            progress.Report(
                $"游戏已可游玩；{catalogEntries.Count} 条目录记录正在后台去重和翻译。已有译文立即使用，未译内容先显示原文。");
            await PretranslateCatalogAsync(
                    catalogEntries,
                    _coordinator,
                    _cache,
                    _settings,
                    progress,
                    () => CatalogRequestLimit(_game.Engine, WaitingForBridge,
                        Volatile.Read(ref _runtimePlaybackHeadObserved) != 0, _coordinator.IsColdBackgroundSuspended),
                    cancellationToken)
                .ConfigureAwait(false);
            progress.Report("后台目录预翻译已处理完成，正在安全保存最后一批新增译文…");
            await _cache.SavePendingAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _catalogActivity, Volatile.Read(ref _catalogActivity) with
            {
                Processed = true,
                HasError = _coordinator.RequiredResultQuality < _coordinator.ConfiguredResultQuality,
            });
            progress.Report("后台目录扫描与预翻译已完成；游戏会继续使用累计译文，运行时新缺口仍会增量补齐。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref _catalogActivity, Volatile.Read(ref _catalogActivity) with { WasCancelled = true });
            ForwardStatus("后台目录预翻译已停止；游戏不会被强制关闭，已保存译文仍可继续使用。");
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _catalogActivity, Volatile.Read(ref _catalogActivity) with { HasError = true });
            ForwardDebug("后台目录预翻译失败；游戏与运行时补漏继续工作：" + exception.Message);
            ForwardStatus("后台目录预翻译失败；游戏仍可继续，已缓存译文和运行时增量补漏不受影响。");
        }
    }

    private static async Task PretranslateCatalogAsync(
        IReadOnlyList<CatalogEntry> catalogEntries,
        TranslationCoordinator coordinator,
        TranslationCache cache,
        AppSettings settings,
        IProgress<string>? progress,
        Func<int> maximumInFlightProvider,
        CancellationToken cancellationToken)
    {
        var uniqueEntries = new List<CatalogEntry>(catalogEntries.Count);
        var admission = new CatalogAdmission(cache.UsesRenPySyntax, cache.UsesRpgMakerTextSyntax);
        var matchRole = CatalogSchedule.MatchRoles(catalogEntries, settings, cancellationToken,
            coordinator.ChapterNumber, standaloneOnly:true);
        // Resolve untyped fallback literals after real runtime evidence.
        // Independent UI, menu, character and dialogue keys must each be
        // satisfied: the bridge does not reuse a name or dialogue as UI.
        foreach (var entry in catalogEntries.OrderByDescending(
                     static item => IsRuntimeMissCatalogEntry(item))
                 .ThenBy(static item => CatalogKindPriority(item.Kind)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = TextIdentity.Canonicalize(entry.Text);
            if (text.Length == 0)
            {
                continue;
            }

            // Live story translation starts at the player's resolved chapter.
            // Cold startup must not launch the first chapter before a save loads.
            if (coordinator.ChapterNumber(entry) >= 0) continue;
            if (IsRuntimeMissCatalogEntry(entry))
            {
                text = RuntimeTextSource.Normalize(entry.Kind, text);
            }

            var kind = string.IsNullOrWhiteSpace(entry.Kind) ? "dialogue" : entry.Kind.Trim();
            var candidate = entry with { Kind = kind, Text = text };
            if (admission.Admit(candidate, text)) uniqueEntries.Add(matchRole(candidate));
        }

        var total = uniqueEntries.Count;
        var cached = 0;
        var translated = 0;
        var failed = 0;
        var pending = new List<CatalogEntry>(total);
        // Visible requests still use the live queue. This is only the cold
        // inventory producer, including historical misses from previous runs.
        static int Stage(CatalogEntry entry) => CatalogSchedule.OrderedRank(
            CatalogChoice.IsChoice(entry) ? "choice" : CatalogSchedule.Role(entry));
        bool sequential = settings.SequentialTranslation;
        IEnumerable<CatalogEntry> Prioritize(IEnumerable<CatalogEntry> rows) => rows
            .OrderBy(entry => sequential ? Stage(entry) : 0)
            .ThenByDescending(IsRuntimeMissCatalogEntry)
            .ThenBy(entry => CatalogSchedule.Rank(CatalogSchedule.Role(entry)));
        foreach (var entry in Prioritize(uniqueEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var context = coordinator.NativeIdentityContext(entry.Kind);
            coordinator.ObserveProgress(entry.Kind, context, entry.Text);
            if (CacheSatisfiesProvider(
                    cache,
                    coordinator.RequiredResultQuality,
                    settings.SourceLanguage,
                    settings.TargetLanguage,
                    entry.Kind,
                    context,
                    entry.Text))
            {
                cached++;
            }
            else
            {
                pending.Add(entry);
            }
        }

        coordinator.MarkProgressCatalogInitialized();
        ReportCatalogProgress(progress, total, translated, cached, failed);
        if (pending.Count == 0)
        {
            return;
        }

        var reportInterval = Math.Clamp(total / 100, 1, 50);
        var maximumInFlight = Math.Min(MaximumCatalogRequestsInFlight, pending.Count);
        progress?.Report(maximumInFlightProvider() == 0
            ? "目录库存已建立；当前画面及其后续缓冲优先，远处目录暂停提交。"
            : $"目录预翻译开始：最多 {maximumInFlight} 条请求同时在途，当前翻译通道负责组批并发处理。");

        var inFlight = new List<Task<bool>>(maximumInFlight);
        var next = 0;
        var currentStage = -1;
        while (next < pending.Count || inFlight.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (inFlight.Count == 0)
            {
                var requested = settings.SequentialTranslation;
                if (requested != sequential)
                {
                    sequential = requested;
                    var tail = Prioritize(pending.Skip(next)).ToArray();
                    pending.RemoveRange(next, pending.Count - next);
                    pending.AddRange(tail);
                }
                currentStage = Stage(pending[next]);
            }
            var currentMaximumInFlight = Math.Clamp(
                maximumInFlightProvider(),
                0,
                maximumInFlight);
            while (next < pending.Count && inFlight.Count < currentMaximumInFlight
                && sequential == settings.SequentialTranslation
                && (!sequential || Stage(pending[next]) == currentStage))
            {
                cancellationToken.ThrowIfCancellationRequested();
                inFlight.Add(RequestCatalogTranslationAsync(coordinator, cache, settings, pending[next++], cancellationToken));
            }

            if (inFlight.Count == 0)
            {
                await Task.Delay(RuntimeMissPollInterval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var completedTask = await Task.WhenAny(inFlight)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            inFlight.Remove(completedTask);
            if (await completedTask.ConfigureAwait(false))
            {
                translated++;
            }
            else if (!coordinator.IsColdBackgroundSuspended)
            {
                failed++;
            }

            var completed = translated + cached + failed;
            if (completed == total || completed % reportInterval == 0)
            {
                ReportCatalogProgress(progress, total, translated, cached, failed);
            }
        }
    }

    private static async Task<bool> RequestCatalogTranslationAsync(
        TranslationCoordinator coordinator,
        TranslationCache cache,
        AppSettings settings,
        CatalogEntry entry,
        CancellationToken cancellationToken)
    {
        try
        {
            var translation = await coordinator.RequestWithState(
                entry.Kind,
                entry.Text,
                string.Empty,
                nodeId: entry.Node,
                branchPath: entry.Source,
                priority: TranslationCoordinator.RequestPriority.Background,
                catalogContext: entry.Kind == "name" ? new(Kind: CatalogSchedule.Role(entry)) : null,
                admissionCancellationToken: cancellationToken).Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            // A degraded compound result may contain only a usable draft. That
            // is useful in-game, but does not mean terminal catalog work finished.
            return translation is not null && CacheSatisfiesProvider(cache,
                coordinator.ConfiguredResultQuality, settings.SourceLanguage, settings.TargetLanguage,
                entry.Kind, coordinator.NativeIdentityContext(entry.Kind), entry.Text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    private static bool IsRuntimeMissCatalogEntry(CatalogEntry entry) =>
        string.Equals(
            entry.Source.Replace('\\', '/'),
            "LiveTranslatorData/runtime-misses.tsv",
            StringComparison.OrdinalIgnoreCase);

    private static int CatalogKindPriority(string? kind) =>
        kind?.Trim().ToLowerInvariant() switch
        {
            "dialogue" => 0,
            "menu" => 1,
            "description" => 2,
            "quest" => 3,
            "attribute" => 4,
            "notification" => 5,
            "name" => 6,
            "ui" => 7,
            "text" => 8,
            "script" => 9,
            "unity-serialized" => 10,
            _ => 11,
        };

    private static void ReportCatalogProgress(
        IProgress<string>? progress,
        int total,
        int translated,
        int cached,
        int failed)
    {
        if (progress is InlineProgress inline)
        {
            inline.ReportCatalog(new CatalogActivitySnapshot(total, translated, cached, failed));
        }
        var remaining = Math.Max(0, total - translated - cached);
        progress?.Report(
            $"目录预翻译：发现 {total}，已翻译 {translated}，缓存 {cached}，失败 {failed}，剩余 {remaining}。");
    }

    internal static ITranslationProvider CreateTranslationProvider(
        AppSettings settings, GameInfo game, string dataDirectory,
        IProgress<string>? progress = null, TranslationCache? cache = null)
    {
        if(settings.SessionAdapter is {} adapter)
        {
            progress?.Report("API · "+settings.SourceLanguage+" → "+settings.TargetLanguage);
            return new ApiTranslationProvider(adapter);
        }
        settings.UseHyTranslation();
        OfflineTranslationProvider.ValidateSettings(settings);
        progress?.Report("已选择本地 HY-MT3。首次使用时加载模型，后续围绕当前剧情持续翻译。");
        return new ResilientTranslationProvider(new OfflineTranslationProvider());
    }

    internal static void ValidateTranslationProviderPreflight(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if(settings.SessionAdapter!=null)return;
        settings.UseHyTranslation();
        OfflineTranslationProvider.ValidateSettings(settings);
    }

    internal static bool CacheSatisfiesProvider(
        TranslationCache cache,
        TranslationResultQuality requiredQuality,
        string sourceLanguage,
        string targetLanguage,
        string kind,
        string context,
        string text) =>
        cache.TryGetEntry(
            sourceLanguage,
            targetLanguage,
            kind,
            context,
            text,
            out var cached)
        && cached.Quality >= requiredQuality;

    

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        ChapterProgress.Clear(_dataDirectory);
        Interlocked.Exchange(ref _disposed, 1);
        _dlss5Startup.Stop();
        var failures = new List<Exception>();

        Process? gameProcess;
        lock (_gameProcessGate)
        {
            gameProcess = _gameProcess;
            _gameProcess = null;
            if (gameProcess is not null)
            {
                gameProcess.Exited -= GameProcessExited;
            }
        }

        // Releasing our Process handle must never close or terminate the game.
        if (gameProcess is not null)
        {
            CaptureFailure(gameProcess.Dispose, failures);
        }

        if (_dlss5Session is not null)
        {
            await CaptureFailureAsync(DisposeComponentAsync(_dlss5Session), failures).ConfigureAwait(false);
            _dlss5Session = null;
        }

        _server.BridgeProcessIdentified -= BridgeReportedProcess;
        _server.RuntimeTextObserved -= BridgeRuntimeTextObserved;
        _server.RuntimeScreenObserved -= BridgeRuntimeScreenObserved;
        _server.RoutePredictionObserved -= BridgeRoutePredictionObserved;
        _server.PlaybackStateObserved -= BridgePlaybackStateObserved;
        _server.NativeLanguageStateObserved -= BridgeNativeLanguageStateObserved;
        _server.ConnectionStateObserved -= BridgeConnectionStateObserved;
        CaptureFailure(_runtimeMissMonitorCancellation.Cancel, failures);
        CaptureFailure(_catalogPretranslationCancellation.Cancel, failures);
        await CaptureFailureAsync(DrainFailedChapterRetryAsync(), failures).ConfigureAwait(false);
        await CaptureFailureAsync(_dlss5DetachCleanup, failures).ConfigureAwait(false);

        await CaptureFailureAsync(
                _runtimeMissMonitorTask ?? Task.CompletedTask,
                failures,
                ignoreCancellation: _runtimeMissMonitorCancellation.IsCancellationRequested)
            .ConfigureAwait(false);
        await CaptureFailureAsync(
                _catalogPretranslationTask ?? Task.CompletedTask,
                failures,
                ignoreCancellation: _catalogPretranslationCancellation.IsCancellationRequested)
            .ConfigureAwait(false);

        // Start both cleanups before awaiting either one. Coordinator disposal
        // performs the final pending-cache flush; neither cleanup may be skipped
        // merely because a background task or the other component faulted.
        var coordinatorCleanup = DisposeComponentAsync(_coordinator);
        var serverCleanup = DisposeComponentAsync(_server);
        await CaptureFailureAsync(coordinatorCleanup, failures).ConfigureAwait(false);
        await CaptureFailureAsync(serverCleanup, failures).ConfigureAwait(false);

        _coordinator.StatusChanged -= ForwardStatus;
        _server.StatusChanged -= ForwardStatus;
        _server.DebugMessage -= ForwardDebug;

        CaptureFailure(_runtimeMissMonitorCancellation.Dispose, failures);
        CaptureFailure(_catalogPretranslationCancellation.Dispose, failures);
        CaptureFailure(() =>
        {
            lock (_debugLogGate)
            {
                _debugLogDisposed = 1;
            }
        }, failures);
        await CaptureFailureAsync(DisposeComponentAsync(_debugLog), failures).ConfigureAwait(false);

        _timeline.Record(
            "session_end",
            new TranslationTimelineFields(
                Source: _game.ExecutablePath,
                CacheRevision: _cache.Revision,
                Outcome: Volatile.Read(ref _startupCancelled) != 0
                    ? "startup_cancelled"
                    : Volatile.Read(ref _startupFailed) != 0
                        ? "startup_failed"
                        : failures.Count == 0 ? "clean" : "cleanup_failures",
                Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                {
                    ["cacheEntries"] = _cache.Count,
                    ["cleanupFailures"] = failures.Count,
                }));
        _timeline.Dispose();

        if (_writerLease is not null)
        {
            CaptureFailure(_writerLease.Dispose, failures);
            _writerLease = null;
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        if (failures.Count > 1)
        {
            throw new AggregateException("翻译运行时清理发生多个错误。", failures);
        }
    }

    private static async Task DisposeComponentAsync(IAsyncDisposable component)
    {
        await component.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task CaptureFailureAsync(
        Task task,
        ICollection<Exception> failures,
        bool ignoreCancellation = false)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ignoreCancellation)
        {
        }
        catch (Exception exception)
        {
            AddFailure(exception, failures);
        }
    }

    private static void CaptureFailure(Action? action, ICollection<Exception> failures)
    {
        if (action is null)
        {
            return;
        }

        try
        {
            action();
        }
        catch (Exception exception)
        {
            AddFailure(exception, failures);
        }
    }

    private static void AddFailure(Exception exception, ICollection<Exception> failures)
    {
        if (exception is AggregateException aggregateException)
        {
            foreach (var innerException in aggregateException.Flatten().InnerExceptions)
            {
                failures.Add(innerException);
            }
            return;
        }

        failures.Add(exception);
    }

    private async Task MonitorRuntimeMissesAsync(CancellationToken cancellationToken)
    {
        var candidates = new Dictionary<string, RuntimeMissCandidate>(StringComparer.Ordinal);
        var completed = new HashSet<string>(StringComparer.Ordinal);
        var completedCatalogTexts = new HashSet<string>(StringComparer.Ordinal);
        var inFlight = new KeyedInFlightRequests<RuntimeMissCandidate>();
        var missPath = Path.Combine(_dataDirectory, "runtime-misses.tsv");
        var progressPath = Path.Combine(_dataDirectory, "runtime-progress.tsv");
        RuntimeTelemetryFileStamp lastMissStamp = default;
        var hasMissStamp = false;
        var progressTail = new RuntimeProgressTailState();
        var nativeProgress = new RuntimeNativeLanguageProgressInbox();
        var hasObservedRuntimeProgress = false;
        var missSnapshotInitialized = !File.Exists(missPath);
        var seenRuntimeMisses = new HashSet<string>(StringComparer.Ordinal);
        RuntimeForegroundPlan? foregroundPlan = null;
        var local = LocalTranslationScheduling.IsLocal(_settings);
        var textHorizon = LocalTranslationScheduling.TextHorizon(_settings);
        var pollDelay = local ? LocalTranslationScheduling.PollInterval : RuntimeMissPollInterval;
        var settleDelay = local ? LocalTranslationScheduling.SettleDelay : FastForwardSettleDelay;
        var focusSettler = new RuntimeFocusSettler(settleDelay);
        var progressBurstDetector = new RuntimeProgressBurstDetector(
            FastForwardBurstWindow,
            ForegroundLagResetThreshold);
        var untrustedProgressBurstDetector = new RuntimeUntrustedProgressBurstDetector(
            FastForwardBurstWindow,
            UntrustedFastForwardScreenThreshold);
        RuntimeFocusCursor? settledFocus = null;
        long focusGeneration = _coordinator.CurrentFocusGeneration;
        var observedDetachRevision = Volatile.Read(ref _liveDetachRevision);
        var observedLanguageRevision = Volatile.Read(ref _nativeLanguageChangeRevision);
        long candidateSequence = 0;
        IReadOnlyList<RuntimeResolvedProgressEntry> settledScreen = [];
        BridgeRuntimeTextObservation? activeRouteAnchor = null;
        long appliedRouteRevision = -1;
        long activeRouteGeneration = -1;
        BridgeRoutePrediction? appliedPrediction = null;
        var routeWindow = new RuntimeRouteBufferWindow(textHorizon, local ? 1 : RuntimeRouteBufferWindow.RefillAdvance);
        var bufferGate = new RuntimePlaybackBufferGate(settleDelay);
        RuntimeFocusUpdate? latestFocusUpdate = null;
        long handledSkipStart = 0;
        DateTimeOffset? handledChoice = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var detachRevision = Volatile.Read(ref _liveDetachRevision);
                var languageRevision = Volatile.Read(ref _nativeLanguageChangeRevision);
                if (observedDetachRevision != detachRevision || observedLanguageRevision != languageRevision)
                {
                    observedDetachRevision = detachRevision;
                    observedLanguageRevision = languageRevision;
                    candidates.Clear();
                    completed.Clear();
                    completedCatalogTexts.Clear();
                    inFlight = new KeyedInFlightRequests<RuntimeMissCandidate>();
                    foregroundPlan = null;
                    settledScreen = [];
                    settledFocus = null;
                    latestFocusUpdate = null;
                    focusSettler = new RuntimeFocusSettler(settleDelay);
                    activeRouteAnchor = null;
                    appliedPrediction = null;
                    appliedRouteRevision = -1;
                    routeWindow.Reset();
                    focusGeneration = _coordinator.CurrentFocusGeneration;
                    progressBurstDetector.Clear();
                    untrustedProgressBurstDetector.Clear();
                    if (_game.Engine == GameEngineKind.RenPy)
                    {
                        // Historical miss/progress inventory is never a new
                        // current screen after an in-game language change.
                        missSnapshotInitialized = false;
                        hasMissStamp = false;
                        seenRuntimeMisses.Clear();
                    }
                }
                if (SessionMode == TranslationSessionMode.OfflineOnly || WaitingForBridge || NativeLanguagePaused
                    || Volatile.Read(ref _nativeLanguageTransitioning) != 0)
                {
                    await Task.Delay(pollDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                _progressSignal.BeginDrain();
                var playback = _playbackState.Snapshot;
                bufferGate.ObserveState(playback);
                if (playback.StartedRevision > handledSkipStart)
                {
                    handledSkipStart = playback.StartedRevision;
                    _routePredictions.CancelContinuation();
                    _coordinator.SuspendColdBackground();
                    _coordinator.AdvanceFocusGeneration(++focusGeneration);
                    RemoveObsoleteRuntimeCandidates(candidates, focusGeneration);
                    foregroundPlan = null;
                    activeRouteAnchor = null;
                    appliedPrediction = null;
                    appliedRouteRevision = -1;
                    routeWindow.Reset();
                    if (latestFocusUpdate is not null)
                        focusSettler.Replace(latestFocusUpdate, playback.ChangedAt);
                }
                // The choice signal can arrive one poll before its captions.
                // Do not promote the previously held line in that gap.
                if (playback.Choice && handledChoice != playback.ChangedAt)
                {
                    handledChoice = playback.ChangedAt;
                    if (latestFocusUpdate?.CurrentScreen.Any(x => x.Observation.Kind == "menu" || IsChoicePrompt(x.Observation)) != true)
                    {
                        latestFocusUpdate = null;
                        focusSettler.DiscardPending();
                    }
                    foreach (var obsolete in candidates.Values.Where(x => !x.InFlight
                        && x.Priority == RuntimeMissWorkPriority.Immediate && x.Kind == "dialogue"
                        && !IsChoicePromptLocation(x.Node)).ToArray())
                        candidates.Remove(obsolete.Key);
                }
                focusSettler.Hold(playback.HoldLive, playback.ChangedAt);
                NativeProgressReadStarting?.Invoke();
                var fileProgress = ReadRuntimeProgressUpdates(
                    progressPath,
                    progressTail,
                    cancellationToken);
                if (_game.Engine == GameEngineKind.RenPy)
                {
                    var nativeState = Volatile.Read(ref _nativeLanguageState);
                    foreach (var pending in fileProgress.Where(entry => entry.LanguageRevision > 0
                        && !AcceptsNativeProgress(entry)))
                        _timeline.Record("native_progress_deferred", new TranslationTimelineFields(Text: pending.Text,
                            Detail: pending.LanguageSessionId, Counts: new Dictionary<string, long> { ["languageRevision"] = pending.LanguageRevision }));
                    fileProgress = nativeProgress.Drain(fileProgress, nativeState, DateTimeOffset.UtcNow);
                }
                foreach (var observation in fileProgress)
                {
                    _timeline.Record(
                        "progress_observed",
                        new TranslationTimelineFields(
                            TextId: _coordinator.TextId(
                                observation.Kind,
                                observation.Text,
                                observation.Context),
                            Text: observation.Text,
                            Kind: observation.Kind,
                            Context: observation.Context,
                            Location: observation.Location,
                            Priority: TranslationCoordinator.RequestPriority.Live.ToString(),
                            Outcome: "runtime_progress_file"));
                }
                var directProgress = new List<RuntimeProgressEntry>();
                DrainDirectRuntimeProgress(directProgress);
                if (_game.Engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
                {
                    var page = _rpgMakerScreens.TakeLatest(fileProgress);
                    // A page is a complete snapshot, whereas legacy HUD/UI
                    // captures are deltas. The last confirmed page remains
                    // visible until a newer page, explicit clear or disconnect;
                    // a HUD-only poll must not replace its playback anchor.
                    if (page is null && (fileProgress.Count > 0 || directProgress.Count > 0))
                        page = _rpgMakerScreens.CurrentPage;
                    // Screen rows have already been collected into one payload;
                    // never merge parts of durable and socket pages by text.
                    fileProgress = fileProgress.Where(value => value.ScreenId.Length == 0
                        && (!_rpgMakerScreens.HasSession || value.Kind is not ("dialogue" or "menu"))).ToArray();
                    directProgress.RemoveAll(value => _rpgMakerScreens.HasSession
                        && value.Kind is ("dialogue" or "menu"));
                    if (page is not null)
                    {
                        _coordinator.ObserveGameScreen(EnrichRpgMakerScreenContext(page));
                        fileProgress = fileProgress.Concat(ScreenProgress(page)).ToArray();
                    }
                }
                else fileProgress = fileProgress.Where(value => value.ScreenId.Length == 0).ToArray();
                var authoritativeProgress = DistinctRuntimeProgress(fileProgress);
                var directFallbackProgress = SelectDirectRuntimeFallbacks(
                    authoritativeProgress,
                    directProgress);
                var progress = authoritativeProgress
                    .Concat(directFallbackProgress)
                    .ToArray();
                if (NativeMonitorLanguageChanged(observedLanguageRevision))
                {
                    RequeueCurrentNativeProgress(progress);
                    continue;
                }
                if (progress.Any(value => value.Kind == "screen" && value.ScreenId.Length > 0))
                {
                    // An explicit empty page is a clear, not a delayed seek.
                    // Cancel old work immediately and discard the old settler.
                    _coordinator.AdvanceFocusGeneration(++focusGeneration, discardObsoleteResults: true);
                    RemoveObsoleteRuntimeCandidates(candidates, focusGeneration);
                    foregroundPlan = null;
                    settledScreen = [];
                    settledFocus = null;
                    latestFocusUpdate = null;
                    focusSettler = new RuntimeFocusSettler(settleDelay);
                    routeWindow.Reset();
                    progressBurstDetector.Clear();
                    untrustedProgressBurstDetector.Clear();
                    HoldProjectCatalogForUnresolved([], forceClear: true);
                    progress = progress.Where(value => value.Kind != "screen").ToArray();
                    _timeline.Record("screen_cleared", new TranslationTimelineFields(FocusGeneration: focusGeneration));
                }
                RuntimeFocusUpdate? focusUpdateToApply = null;
                var resetBurstAfterApply = false;
                if (progress.Length > 0)
                {
                    var progressObservedAt = DateTimeOffset.UtcNow;
                    _coordinator.SignalPlaybackActivity();
                    Volatile.Write(ref _runtimePlaybackHeadObserved, 1);
                    hasObservedRuntimeProgress = true;
                    var resolvedProgress = progress
                        .Select((observation, sequence) =>
                        {
                            CatalogSourceAnchor? anchor = null;
                            if (observation.Kind != "script" && _catalogSourceBatchIndex is not null
                                && CanUseNativeLanguageCatalog()
                                && _catalogSourceBatchIndex.TryResolveAnchor(
                                    observation.Kind,
                                    observation.Text,
                                    observation.Location,
                                    out var resolvedAnchor)
                                && CanUseAnchorForLookahead(
                                    _game.Engine,
                                    resolvedAnchor))
                            {
                                anchor = resolvedAnchor;
                            }

                            return new RuntimeResolvedProgressEntry(
                                observation,
                                anchor,
                                sequence);
                        })
                        .ToArray();
                    if (resolvedProgress.Any(value => value.Anchor is not null)) _coordinator.SuspendColdBackground();
                    var authoritativeResolved = resolvedProgress
                        .Take(authoritativeProgress.Count)
                        .ToArray();
                    var directFallbackResolved = resolvedProgress
                        .Skip(authoritativeProgress.Count)
                        .ToArray();
                    foreach (var resolved in resolvedProgress)
                    {
                        _timeline.Record(
                            "progress_resolved",
                            new TranslationTimelineFields(
                                TextId: _coordinator.TextId(
                                    resolved.Observation.Kind,
                                    resolved.Observation.Text,
                                    resolved.Observation.Context),
                                Text: resolved.Observation.Text,
                                Kind: resolved.Observation.Kind,
                                Context: resolved.Observation.Context,
                                Source: resolved.Anchor?.Batch.Source,
                                Location: resolved.Observation.Location,
                                Ordinal: resolved.Anchor?.Ordinal,
                                FocusGeneration: focusGeneration,
                                Priority: TranslationCoordinator.RequestPriority.Live.ToString(),
                                Outcome: resolved.Anchor is null
                                    ? "unresolved"
                                    : "trusted_anchor"));
                    }
                    // Durable file progress remains authoritative for the
                    // predictive catalog anchor. A socket-only capture (for
                    // example after a progress-file write failure) still joins
                    // the current-screen Immediate set and can anchor only when
                    // this poll has no durable rows at all.
                    var anchorProgress = authoritativeResolved.Length > 0
                        ? authoritativeResolved
                        : directFallbackResolved;
                    var planAnchor = SelectForegroundAnchor(
                        anchorProgress,
                        foregroundPlan?.Batch.Source,
                        foregroundPlan?.Completed ?? true);
                    var focusUpdate = new RuntimeFocusUpdate(
                        planAnchor,
                        MergeCurrentScreenProgress(
                            authoritativeResolved,
                            directFallbackResolved));
                    latestFocusUpdate = focusUpdate;
                    var translationFrontierOrdinal = planAnchor is null
                        ? null
                        : FindOldestOutstandingOrdinal(
                            candidates.Values,
                            focusGeneration,
                            planAnchor.Batch.Source);
                    var awaitingFocusCaptureDrain = false;
                    var observedRoute = _game.Engine == GameEngineKind.RenPy
                        ? _routePredictions.Match(focusUpdate.CurrentScreen.Select(value => value.Observation),
                            progressObservedAt, out awaitingFocusCaptureDrain) : null;
                    var followsPrediction = observedRoute is not null
                        && activeRouteGeneration == focusGeneration
                        && (observedRoute.Anchor == activeRouteAnchor
                            || IsPredictedRouteContinuation(appliedPrediction, observedRoute.Anchor));
                    var followsCompletedProjectBuffer = (IsInsideCompletedProjectBuffer(planAnchor)
                        || IsInsideCompletedForegroundBuffer(foregroundPlan, planAnchor))
                        && CurrentRpgMakerPageIsFinal(focusUpdate.CurrentScreen);
                    var newRpgMakerPage = focusUpdate.CurrentScreen.FirstOrDefault(value => value.Observation.ScreenId.Length > 0)?.Observation.ScreenId;
                    var oldRpgMakerPage = settledScreen.FirstOrDefault(value => value.Observation.ScreenId.Length > 0)?.Observation.ScreenId;
                    var changedRpgMakerPage = newRpgMakerPage is not null && oldRpgMakerPage is not null
                        && newRpgMakerPage != oldRpgMakerPage;
                    var sameRpgMakerPage = newRpgMakerPage is not null && newRpgMakerPage == oldRpgMakerPage;
                    var pageTextIds = newRpgMakerPage is null ? null : focusUpdate.CurrentScreen.Select(value =>
                        _coordinator.TextId(value.Observation.Kind, value.Observation.Text, value.Observation.Context)).ToHashSet(StringComparer.Ordinal);
                    var adoptingLegacyRpgMakerPage = newRpgMakerPage is not null && oldRpgMakerPage is null
                        && candidates.Values.Any(candidate => candidate.Generation == focusGeneration
                            && candidate.Priority == RuntimeMissWorkPriority.Immediate
                            && candidate.Kind is ("dialogue" or "menu")
                            && !pageTextIds!.Contains(_coordinator.TextId(candidate.Kind, candidate.SourceText, candidate.Context)));
                    var inferredSkipStart = !sameRpgMakerPage && !awaitingFocusCaptureDrain && !followsCompletedProjectBuffer
                        && bufferGate.ObserveFocus(focusUpdate, progressObservedAt, followsPrediction);
                    if (awaitingFocusCaptureDrain || focusSettler.HasPending || playback.HoldLive)
                    {
                        // The inbox may already hold the next capture while this
                        // drained screen is still being classified. Retain it
                        // until that progress arrives; do not infer a seek/skip.
                        // A seek may span several 500 ms polls. Keep replacing
                        // the pending snapshot and do not submit intermediate
                        // playback heads. Only the most recent anchor survives.
                        focusSettler.Replace(focusUpdate, progressObservedAt);
                    }
                    else if (adoptingLegacyRpgMakerPage || !followsCompletedProjectBuffer && (changedRpgMakerPage || inferredSkipStart || RequiresNewFocusGeneration(
                                 settledFocus,
                                 planAnchor,
                                 translationFrontierOrdinal,
                                 followsPrediction)
                             || progressBurstDetector.Observe(
                                  settledFocus,
                                  planAnchor,
                                  progressObservedAt)
                             || !sameRpgMakerPage && untrustedProgressBurstDetector.Observe(
                                 settledFocus,
                                 focusUpdate.CurrentScreen,
                                 progressObservedAt)))
                    {
                        RuntimeMissCandidate[] preservedLegacyUi = adoptingLegacyRpgMakerPage
                            ? candidates.Values.Where(candidate => candidate.Generation == focusGeneration
                                && candidate.Priority == RuntimeMissWorkPriority.Immediate
                                && candidate.Kind is not ("dialogue" or "menu")).ToArray() : [];
                        if (adoptingLegacyRpgMakerPage)
                        {
                            // Retain only the existing safe window in this exact
                            // source/scope, not arbitrary future catalog rows.
                            var end = planAnchor is null ? 0 : Math.Min(
                                CatalogSourceBatchIndex.GetPredictionScopeEnd(planAnchor.Batch, planAnchor.Ordinal),
                                planAnchor.Ordinal + ForegroundBufferedUniqueTextCount);
                            foreach (var candidate in candidates.Values.Where(candidate => candidate.Generation == focusGeneration
                                && candidate.Priority == RuntimeMissWorkPriority.Focused && planAnchor is not null
                                && candidate.Source.Equals(planAnchor.Batch.Source, StringComparison.OrdinalIgnoreCase)
                                && candidate.Ordinal >= planAnchor.Ordinal && candidate.Ordinal < end).Concat(preservedLegacyUi))
                                pageTextIds!.Add(_coordinator.TextId(candidate.Kind, candidate.SourceText, candidate.Context));
                        }
                        focusGeneration++;
                        _coordinator.ClearPlaybackHistory(retainCurrent: true);
                        _coordinator.AdvanceFocusGeneration(focusGeneration, pageTextIds,
                            preserveRetainedPriority: adoptingLegacyRpgMakerPage,
                            discardObsoleteResults: newRpgMakerPage is not null);
                        RemoveObsoleteRuntimeCandidates(candidates, focusGeneration);
                        foreach (var ui in preservedLegacyUi)
                        {
                            _coordinator.PromotePriority(ui.Kind, ui.SourceText, ui.Context);
                            var key = RuntimeCandidateKey(focusGeneration, ui.DedupKey);
                            var retained = new RuntimeMissCandidate(key, ui.DedupKey, ui.Kind, ui.SourceText, ui.Context,
                                ui.Source, ui.Node, ui.NextAttemptAt, ui.Priority, focusGeneration, ui.Ordinal, ui.Sequence)
                            { SpeakerKey = ui.SpeakerKey, SpeakerDisplay = ui.SpeakerDisplay };
                            foreach (var alias in ui.CompletionDedupKeys) retained.AddCompletionDedupKey(alias);
                            candidates[key] = retained;
                        }
                        foregroundPlan = null;
                        routeWindow.Reset();
                        if (newRpgMakerPage is not null && !bufferGate.BlocksLive(progressObservedAt)) focusUpdateToApply = focusUpdate;
                        else focusSettler.Replace(focusUpdate, progressObservedAt);
                        progressBurstDetector.Clear();
                        untrustedProgressBurstDetector.Clear();
                        _timeline.Record(
                            "focus_reanchor_detected",
                            new TranslationTimelineFields(
                                Source: planAnchor?.Batch.Source,
                                Ordinal: planAnchor?.Ordinal,
                                FocusGeneration: focusGeneration,
                                Priority: TranslationCoordinator.RequestPriority.Live.ToString(),
                                Outcome: "seek_or_lag_threshold",
                                Detail: "settleDelayMs=" +
                                        (long)settleDelay.TotalMilliseconds));
                        ForwardStatus(
                            $"检测到快进、回退或剧情来源切换；前台第 {focusGeneration} 代已停止旧队列，正在等待播放头稳定并采用最后锚点。");
                    }
                    else
                    {
                        focusUpdateToApply = focusUpdate;
                    }
                }

                // A repeated current-screen heartbeat is still progress. It
                // must not prevent the already-established quiet/hard deadline
                // from releasing the final latest-wins snapshot.
                _routePredictions.Match((latestFocusUpdate?.CurrentScreen ?? settledScreen)
                    .Select(value => value.Observation), DateTimeOffset.UtcNow, out var awaitingSettledCaptureDrain);
                if (awaitingSettledCaptureDrain && focusUpdateToApply is not null)
                {
                    focusSettler.Replace(focusUpdateToApply, DateTimeOffset.UtcNow);
                    focusUpdateToApply = null;
                }
                if (!awaitingSettledCaptureDrain && focusUpdateToApply is null
                    && focusSettler.TryTakeSettled(
                        DateTimeOffset.UtcNow,
                        out var settledUpdate))
                {
                    focusUpdateToApply = settledUpdate;
                    resetBurstAfterApply = true;
                }

                if (focusUpdateToApply?.CurrentScreen.FirstOrDefault(value => value.Observation.ScreenId.Length > 0) is { } pageHead
                    && !_rpgMakerScreens.IsLatest(pageHead.Observation.ScreenId, pageHead.Observation.ScreenRevision))
                    focusUpdateToApply = null;

                if (focusUpdateToApply is not null)
                {
                    settledScreen = focusUpdateToApply.CurrentScreen;
                    if (focusGeneration == 0)
                    {
                        focusGeneration = 1;
                        _coordinator.AdvanceFocusGeneration(focusGeneration, focusUpdateToApply.CurrentScreen.Select(value =>
                            _coordinator.TextId(value.Observation.Kind, value.Observation.Text, value.Observation.Context)));
                        resetBurstAfterApply = true;
                    }

                    var appliedAnchor = focusUpdateToApply.Anchor;
                    if (appliedAnchor is null) HoldProjectCatalogForUnresolved(focusUpdateToApply.CurrentScreen);
                    if (appliedAnchor is not null)
                    {
                        ReanchorProjectCatalog(appliedAnchor, focusGeneration);
                        if (foregroundPlan is null
                            || foregroundPlan.Generation != focusGeneration
                            || !string.Equals(
                                foregroundPlan.Batch.Source,
                                appliedAnchor.Batch.Source,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            foregroundPlan = new RuntimeForegroundPlan(
                                appliedAnchor.Batch,
                                focusGeneration,
                                appliedAnchor.Ordinal);
                            _timeline.Record(
                                "focus_anchor",
                                new TranslationTimelineFields(
                                    Source: appliedAnchor.Batch.Source,
                                    Ordinal: appliedAnchor.Ordinal,
                                    FocusGeneration: focusGeneration,
                                    Priority: TranslationCoordinator.RequestPriority.Live.ToString(),
                                    Outcome: "trusted",
                                    Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                                    {
                                        ["bufferTarget"] = ForegroundBufferedUniqueTextCount,
                                        ["refillLowWatermark"] = ForegroundRefillLowWatermark,
                                    }));
                            ForwardStatus(
                                $"播放头已定位到 {appliedAnchor.Batch.Source} 第 {appliedAnchor.Ordinal + 1} 条；" +
                                $"前台第 {focusGeneration} 代开始填充当前及后续滑动缓冲。");
                        }
                        settledFocus = new RuntimeFocusCursor(
                            appliedAnchor.Batch.Source,
                            appliedAnchor.Ordinal,
                            IsReachable: true);
                        foregroundPlan.AdvancePlaybackHead(appliedAnchor.Ordinal);
                        RemovePassedUnsubmittedFocusedCandidates(
                            candidates,
                            focusGeneration,
                            appliedAnchor.Ordinal);
                    }
                    else
                    {
                        foregroundPlan = null;
                        settledFocus = new RuntimeFocusCursor(
                            Source: null,
                            Ordinal: -1,
                            IsReachable: false);
                        _timeline.Record(
                            "focus_anchor",
                            new TranslationTimelineFields(
                                FocusGeneration: focusGeneration,
                                Priority: TranslationCoordinator.RequestPriority.Live.ToString(),
                                Outcome: "untrusted_current_only"));
                        ForwardStatus(
                            $"当前画面暂时无法定位到安全目录序号；前台第 {focusGeneration} 代只处理最后确认的实时可见文字。");
                    }

                    if (resetBurstAfterApply)
                    {
                        progressBurstDetector.Reset(
                            settledFocus,
                            DateTimeOffset.UtcNow);
                        untrustedProgressBurstDetector.Reset(
                            settledFocus,
                            focusUpdateToApply.CurrentScreen,
                            DateTimeOffset.UtcNow);
                    }

                    foreach (var resolved in bufferGate.BlocksLive(DateTimeOffset.UtcNow)
                                 ? [] : focusUpdateToApply.CurrentScreen.Where(x => !playback.Choice || IsChoiceContent(x.Observation)))
                    {
                        AddOrPromoteCurrentCandidate(
                            resolved.Observation,
                            resolved.Anchor?.Batch.Source ?? "LiveTranslatorData/runtime-progress.tsv",
                            resolved.Anchor?.Ordinal ?? -1,
                            focusGeneration,
                            candidates,
                            completed,
                            completedCatalogTexts,
                            ref candidateSequence);
                    }

                    if (!_rpgMakerScreens.HasPending && foregroundPlan is not null && bufferGate.CanPrefetch(DateTimeOffset.UtcNow))
                    {
                        var focusRoute = _routePredictions.Match(settledScreen.Select(value => value.Observation),
                            DateTimeOffset.UtcNow, out var awaitingCaptureDrain);
                        if (focusRoute is null && !awaitingCaptureDrain)
                            TopUpForegroundPlan(
                                foregroundPlan,
                                candidates,
                                completed,
                                completedCatalogTexts,
                                ref candidateSequence);
                    }
                }

                // A stopped player's current sentence is Live immediately; only its future window
                // waits for the 500 ms quiet period. Fast-forward's intermediate frames stay observations.
                if (focusSettler.HasPending && latestFocusUpdate is not null && !bufferGate.BlocksLive(DateTimeOffset.UtcNow))
                    foreach (var resolved in latestFocusUpdate.CurrentScreen.Where(value => !playback.Choice || IsChoiceContent(value.Observation)).Where(value => value.Observation.ScreenId.Length == 0
                        || _rpgMakerScreens.IsLatest(value.Observation.ScreenId, value.Observation.ScreenRevision)))
                        AddOrPromoteCurrentCandidate(resolved.Observation,
                            resolved.Anchor?.Batch.Source ?? "current-screen", resolved.Anchor?.Ordinal ?? -1,
                            focusGeneration, candidates, completed, completedCatalogTexts, ref candidateSequence);

                if (TryGetRuntimeFileStamp(missPath, out var currentMissStamp)
                    && (!hasMissStamp || !currentMissStamp.Equals(lastMissStamp)))
                {
                    if (focusGeneration == 0)
                    {
                        focusGeneration = 1;
                        _coordinator.AdvanceFocusGeneration(focusGeneration);
                    }

                    var entries = GameTextCatalogScanner.ReadRuntimeMisses(
                        _game.RootDirectory,
                        cancellationToken, _dataDirectory, _game.Engine);
                    // During a seek, consume miss telemetry only as history.
                    // The settled runtime-progress snapshot below is the sole
                    // source of immediate work, so skipped intermediate frames
                    // cannot leak back in through runtime-misses.tsv.
                    // Ren'Py's append-only miss file is historical inventory,
                    // including late flushes of skipped screens. Current progress
                    // and direct capture already provide the authoritative screen.
                    var baselineOnly = RuntimeMissesAreHistoryOnly(_game.Engine, focusSettler.HasPending,
                        firstSnapshot: !missSnapshotInitialized, hasObservedRuntimeProgress);
                    var added = 0;
                    foreach (var entry in entries)
                    {
                        var visibleText = TextIdentity.Canonicalize(entry.Text);
                        if (visibleText.Length == 0)
                        {
                            continue;
                        }

                        var kind = string.IsNullOrWhiteSpace(entry.Kind)
                            ? "ui"
                            : entry.Kind.Trim().ToLowerInvariant();
                        var sourceText = RuntimeTextSource.Normalize(kind, visibleText);
                        var missIdentity = string.Join(
                            '\u001e',
                            kind,
                            sourceText,
                            entry.Context,
                            entry.Source,
                            entry.Node);
                        // A v2 page (including an empty clear) is the complete
                        // current dialogue/menu authority. Miss rows are an
                        // append-only inventory and can arrive after that page.
                        var screenHistoryOnly = _rpgMakerScreens.HasSession
                            && _game.Engine is (GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
                            && kind is ("dialogue" or "menu");
                        if (!seenRuntimeMisses.Add(missIdentity) || baselineOnly || screenHistoryOnly)
                        {
                            continue;
                        }

                        var dedupKey = RuntimeDedupKey(kind, string.Empty, sourceText);
                        var key = RuntimeCandidateKey(focusGeneration, dedupKey);
                        if (completed.Contains(dedupKey)
                            || completedCatalogTexts.Contains(RuntimeTextKey(kind, sourceText)))
                        {
                            continue;
                        }

                        if (candidates.TryGetValue(key, out var existing))
                        {
                            existing.PromoteToImmediate();
                            if (existing.InFlight)
                            {
                                _coordinator.PromotePriority(
                                    existing.Kind,
                                    existing.SourceText,
                                    existing.Context);
                            }
                            continue;
                        }

                        var compatible = FindContextCompatibleCandidate(
                            candidates.Values,
                            focusGeneration,
                            kind,
                            sourceText,
                            string.Empty);
                        if (compatible is not null)
                        {
                            compatible.AddCompletionDedupKey(dedupKey);
                            compatible.PromoteToImmediate();
                            if (compatible.InFlight)
                            {
                                _coordinator.PromotePriority(
                                    compatible.Kind,
                                    compatible.SourceText,
                                    compatible.Context);
                            }
                            continue;
                        }

                        _coordinator.ObserveProgress(kind, string.Empty, sourceText);
                        var candidate = new RuntimeMissCandidate(
                            key,
                            dedupKey,
                            kind,
                            sourceText,
                            context: string.Empty,
                            entry.Source,
                            entry.Node,
                            DateTimeOffset.MinValue,
                            RuntimeMissWorkPriority.Immediate,
                            focusGeneration,
                            ordinal: -1,
                            candidateSequence++);
                        candidates[key] = candidate;
                        _timeline.Record(
                            "live_buffered",
                            RuntimeCandidateTimelineFields(
                                candidate,
                                outcome: "runtime_miss_file"));
                        added++;
                    }

                    missSnapshotInitialized = true;
                    if (added > 0)
                    {
                        ForwardStatus($"运行时补漏：发现 {added} 条新文本，已作为当前画面兼容队列处理。");
                    }

                    lastMissStamp = currentMissStamp;
                    hasMissStamp = true;
                }

                var now = DateTimeOffset.UtcNow;
                if (!focusSettler.HasPending && bufferGate.CanPrefetch(now) && _game.Engine == GameEngineKind.RenPy)
                {
                    var route = _routePredictions.Match(settledScreen.Select(value => value.Observation), now,
                        out var awaitingCaptureDrain);
                    if (!awaitingCaptureDrain && (route is not null || activeRouteAnchor is not null)
                        && (route?.Anchor != activeRouteAnchor || activeRouteGeneration != focusGeneration))
                    {
                        // Normal advancement (including a static cross-file jump)
                        // keeps overlapping fast/slow work. Only an unexpected
                        // route cancels the old generation; a catalog seek may
                        // already have done so above.
                        var predictionTimedOutOnCurrentScreen = route is null && activeRouteAnchor is not null
                            && settledScreen.Any(value => value.Observation.Kind == activeRouteAnchor.Kind
                                && value.Observation.Text == TextIdentity.Canonicalize(activeRouteAnchor.Text)
                                && value.Observation.Context == TextIdentity.Canonicalize(activeRouteAnchor.Context)
                                && value.Observation.Location == TextIdentity.Canonicalize(activeRouteAnchor.Location));
                        var unexpectedRoute = activeRouteAnchor is not null && activeRouteGeneration == focusGeneration
                            && !predictionTimedOutOnCurrentScreen
                            && (route is null || !routeWindow.Contains(route.Anchor));
                        if (unexpectedRoute)
                        {
                            focusGeneration++;
                            _coordinator.AdvanceFocusGeneration(focusGeneration, settledScreen.Select(value =>
                                _coordinator.TextId(value.Observation.Kind, value.Observation.Text, value.Observation.Context)));
                            RemoveObsoleteRuntimeCandidates(candidates, focusGeneration);
                        }
                        // While the fresh prediction is pending, submit only the
                        // visible screen. Previously submitted work may finish.
                        if (unexpectedRoute || route is null || activeRouteGeneration != focusGeneration)
                        {
                            foreach (var key in candidates.Where(pair =>
                                         pair.Value.Priority == RuntimeMissWorkPriority.Focused
                                         && !pair.Value.InFlight).Select(pair => pair.Key).ToArray())
                                candidates.Remove(key);
                            routeWindow.Reset();
                            appliedPrediction = null;
                        }
                        activeRouteAnchor = route?.Anchor;
                        activeRouteGeneration = focusGeneration;
                        appliedRouteRevision = -1;
                        if (route is null && settledFocus is { IsReachable: true })
                        {
                            var anchor = settledScreen.Select(value => value.Anchor)
                                .FirstOrDefault(value => value is not null);
                            foregroundPlan = anchor is null ? null
                                : new RuntimeForegroundPlan(anchor.Batch, focusGeneration, anchor.Ordinal);
                        }
                        foreach (var visible in settledScreen)
                            AddOrPromoteCurrentCandidate(visible.Observation,
                                visible.Anchor?.Batch.Source ?? "current-route", visible.Anchor?.Ordinal ?? -1,
                                focusGeneration, candidates, completed, completedCatalogTexts, ref candidateSequence);
                    }
                    if (route is not null)
                    {
                        foregroundPlan = null;
                        if (route.Prediction is { } prediction && route.Revision != appliedRouteRevision)
                        {
                            var continuation = prediction.Page > 0 && appliedPrediction?.Anchor == prediction.Anchor;
                            var refill = continuation || routeWindow.NeedsRefill(route.Anchor);
                            if (refill)
                            {
                                if (!continuation && appliedPrediction is not null)
                                {
                                    // A new route horizon may exclude alternatives from the old
                                    // branch union. Retain exact overlap and revoke everything outside
                                    // the new horizon through the existing scheduler generation.
                                    var retained = settledScreen.Select(value => _coordinator.TextId(
                                            value.Observation.Kind, value.Observation.Text, value.Observation.Context))
                                        .Concat(prediction.Entries.Take(textHorizon).Select(entry =>
                                        {
                                            var text = TextIdentity.Canonicalize(entry.Text);
                                            text = RuntimeTextSource.Normalize(entry.Kind, text);
                                            return _coordinator.TextId(entry.Kind, text,
                                                TranslationCache.IdentityContext(entry.Kind, TextIdentity.Canonicalize(entry.Context ?? "")));
                                        })).ToArray();
                                    _coordinator.AdvanceFocusGeneration(++focusGeneration, retained,
                                        preserveRetainedPriority: local);
                                    RemoveObsoleteRuntimeCandidates(candidates, focusGeneration);
                                    activeRouteGeneration = focusGeneration;
                                    foreach (var visible in settledScreen)
                                        AddOrPromoteCurrentCandidate(visible.Observation,
                                            visible.Anchor?.Batch.Source ?? "current-route", visible.Anchor?.Ordinal ?? -1,
                                            focusGeneration, candidates, completed, completedCatalogTexts, ref candidateSequence);
                                }
                                AddRoutePredictionCandidates(prediction, focusGeneration, candidates,
                                    completed, ref candidateSequence);
                                if (!continuation)
                                {
                                    routeWindow.Accept(prediction);
                                    appliedPrediction = prediction with { Entries = prediction.Entries.Take(textHorizon).ToArray() };
                                }
                            }
                            appliedRouteRevision = route.Revision;
                            _timeline.Record("route_prediction_applied", new TranslationTimelineFields(
                                BridgeMessageId: route.Anchor.MessageId,
                                FocusGeneration: focusGeneration, Outcome: refill ? prediction.Reason : "retained_window",
                                Counts: new Dictionary<string, long>
                                {
                                    ["entries"] = refill ? Math.Min(textHorizon, prediction.Entries.Count) : 0,
                                    ["candidates"] = refill ? prediction.Entries.Take(textHorizon).Count(entry => entry.Confidence == "candidate") : 0,
                                    ["textHorizon"] = textHorizon,
                                }));
                        }
                    }
                }
                // Project the same accepted playback horizon into media work.
                // The renderer does not own another directory-driven queue.
                if (_dlss5Session is { } dlss5)
                {
                    var mediaRoute = _routePredictions.Match(settledScreen.Select(value => value.Observation), now);
                    var mediaPaused = focusSettler.HasPending || !bufferGate.CanPrefetch(now)
                        || mediaRoute?.Prediction is null || activeRouteGeneration != focusGeneration;
                    dlss5.UpdateBufferPlan(focusGeneration, mediaRoute?.Anchor, mediaPaused,
                        !mediaPaused && mediaRoute?.Prediction is { } mediaPrediction
                            ? routeWindow.MediaAt(mediaPrediction) : []);
                }
                var displayReady = CompleteSatisfiedRuntimeCandidates(
                    candidates,
                    completed,
                    completedCatalogTexts);
                if (displayReady > 0)
                {
                    ForwardStatus(
                        $"运行时补漏：{displayReady} 条译文已可显示，当前画面无需等待这些条目。");
                }

                // Completion releases the next bounded source page while the
                // player stays on this sentence. Admission remains in this same
                // focus generation; skips, reconnects and branches revoke it.
                if (local && !NativeLanguagePaused && !focusSettler.HasPending && bufferGate.CanPrefetch(now))
                {
                    var snapshot = _routePredictions.Match(settledScreen.Select(value => value.Observation), now);
                    if (snapshot?.Prediction is { Cursor.Length: > 0 } page
                        && snapshot.Revision == appliedRouteRevision && activeRouteGeneration == focusGeneration
                        && page.Entries.All(RouteEntryIsReady)
                        && _routePredictions.TryContinue(page, now, out var continuationRequest))
                    {
                        var sent = await _server.ContinueRouteAsync(continuationRequest, cancellationToken).ConfigureAwait(false);
                        _timeline.Record("route_continuation_requested", new TranslationTimelineFields(
                            BridgeMessageId: page.Anchor.MessageId, FocusGeneration: focusGeneration,
                            Outcome: sent ? "sent" : "connection_or_anchor_changed",
                            Counts: new Dictionary<string, long> { ["page"] = continuationRequest.Page,
                                ["completedEntries"] = page.Entries.Count }));
                    }
                }
                var focusedInFlight = inFlight.Entries.Count(request =>
                    request.State.Generation == focusGeneration
                    && request.State.Priority == RuntimeMissWorkPriority.Focused);
                if (NativeMonitorLanguageChanged(observedLanguageRevision))
                {
                    RequeueCurrentNativeProgress(progress);
                    continue;
                }
                var activeInFlight = inFlight.Entries.Count(request =>
                    request.State.Generation == focusGeneration);
                _routePredictions.Match(settledScreen.Select(value => value.Observation), now,
                    out var awaitingAdmissionCaptureDrain);
                IReadOnlyList<RuntimeMissCandidate> due = bufferGate.BlocksLive(now) || _rpgMakerScreens.HasPending
                    ? []
                    : SelectDueRuntimeMissCandidates(
                        candidates.Values,
                        now,
                        activeInFlight,
                        focusedInFlight,
                        focusGeneration, local ? LocalTranslationScheduling.FocusedCapacity : MaximumFocusedCatalogRequestsInFlight)
                        .Where(candidate => candidate.Priority == RuntimeMissWorkPriority.Immediate
                            || !awaitingAdmissionCaptureDrain && !focusSettler.HasPending && bufferGate.CanPrefetch(now)).ToArray();
                foreach (var candidate in due)
                {
                    candidate.InFlight = true;
                    var request = RequestRuntimeMissAsync(candidate, cancellationToken);
                    inFlight.Add(candidate.Key, candidate, request);
                }

                var settled = inFlight.Completed.ToArray();
                var translated = 0;
                foreach (var request in settled)
                {
                    inFlight.Remove(request.Key, out _);
                    var candidate = request.State;
                    candidate.InFlight = false;
                    var succeeded = false;
                    try
                    {
                        succeeded = await request.Task.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        ForwardDebug(
                            "运行时补漏单条请求失败，将独立重试："
                            + exception.Message);
                    }

                    if (candidate.Generation != focusGeneration)
                    {
                        // AdvanceFocusGeneration completes obsolete work with
                        // null. It must never be retried by the new plan.
                        candidates.Remove(candidate.Key);
                    }
                    else if (succeeded && CacheSatisfiesProvider(
                                 _cache,
                                 _coordinator.RequiredDisplayQuality,
                                 _settings.SourceLanguage,
                                 _settings.TargetLanguage,
                                 candidate.Kind,
                                 candidate.Context,
                                 candidate.SourceText))
                    {
                        CompleteRuntimeCandidate(
                            candidate,
                            candidates,
                            completed,
                            completedCatalogTexts);
                        translated++;
                    }
                    else
                    {
                        candidate.NextAttemptAt = DateTimeOffset.UtcNow + RuntimeMissRetryDelay;
                    }
                }

                if (translated > 0)
                {
                    ForwardStatus(
                        $"运行时补漏：新增 {translated} 条译文已写入缓存；仍有 {inFlight.Count} 条在途，游戏桥会逐条回填仍在显示的控件。");
                }

                _routePredictions.Match(settledScreen.Select(value => value.Observation), DateTimeOffset.UtcNow,
                    out var awaitingRefillCaptureDrain);
                if (foregroundPlan is not null) ReleaseCompletedForegroundCapacity(foregroundPlan);
                if (!_rpgMakerScreens.HasPending && !awaitingRefillCaptureDrain && foregroundPlan is not null
                    && !focusSettler.HasPending && bufferGate.CanPrefetch(DateTimeOffset.UtcNow)
                    && foregroundPlan.Generation == focusGeneration
                    && ShouldTopUpForegroundPlan(
                        foregroundPlan.BufferedTextCount,
                        foregroundPlan.Completed))
                {
                    var added = TopUpForegroundPlan(
                        foregroundPlan,
                        candidates,
                        completed,
                        completedCatalogTexts,
                        ref candidateSequence);
                    if (added > 0)
                    {
                        ForwardStatus(
                            $"前台第 {focusGeneration} 代滑动缓冲低于水位；" +
                            $"已沿当前来源滚动补充 {added} 条后续文本。");
                    }
                }

                // Completed slots were harvested after admission. Refill immediately;
                // otherwise each local slice can leave a 500 ms scheduling bubble.
                if (NativeMonitorLanguageChanged(observedLanguageRevision))
                {
                    RequeueCurrentNativeProgress(progress);
                    continue;
                }
                if (local && settled.Length > 0) continue;
                var pollInterval = focusSettler.HasPending
                    ? Min(
                        pollDelay,
                        focusSettler.TimeUntilSettled(DateTimeOffset.UtcNow))
                    : pollDelay;
                pollInterval = Min(pollInterval, bufferGate.TimeUntilPrefetch(DateTimeOffset.UtcNow));
                var poll = Task.Delay(pollInterval, cancellationToken);
                await Task.WhenAny(inFlight.DistinctTasks.Append(poll).Append(_progressSignal.WaitTask))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                ForwardDebug(
                    "运行时增量补漏本轮失败，将继续监视："
                    + exception.Message);
                try
                {
                    await Task.Delay(RuntimeMissRetryDelay, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        try
        {
            await Task.WhenAll(inFlight.DistinctTasks).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException
                                          or TranslationProviderException)
        {
        }
    }

    internal int CompleteSatisfiedRuntimeCandidates(
        IDictionary<string, RuntimeMissCandidate> candidates,
        ISet<string> completed,
        ISet<string> completedCatalogTexts)
    {
        var satisfied = candidates.Values
            .Where(candidate => !candidate.InFlight
                                && CacheSatisfiesProvider(
                                    _cache,
                                    _coordinator.RequiredDisplayQuality,
                                    _settings.SourceLanguage,
                                    _settings.TargetLanguage,
                                    candidate.Kind,
                                    candidate.Context,
                                    candidate.SourceText))
            .ToArray();
        foreach (var candidate in satisfied)
        {
            CompleteRuntimeCandidate(
                candidate,
                candidates,
                completed,
                completedCatalogTexts);
        }

        return satisfied.Length;
    }

    private bool RouteEntryIsReady(RoutePredictionEntry entry)
    {
        var text = TextIdentity.Canonicalize(entry.Text);
        text = RuntimeTextSource.Normalize(entry.Kind, text);
        return text.Length == 0 || NativeTextPolicy.IsAlreadyChinese(text, _settings.TargetLanguage, _settings.SourceLanguage, _coordinator.NativeSourceLanguageHint)
            || CacheSatisfiesProvider(_cache, _coordinator.RequiredDisplayQuality,
                _settings.SourceLanguage, _settings.TargetLanguage, entry.Kind,
                TranslationCache.IdentityContext(entry.Kind, TextIdentity.Canonicalize(entry.Context ?? "")), text);
    }

    private static void CompleteRuntimeCandidate(
        RuntimeMissCandidate candidate,
        IDictionary<string, RuntimeMissCandidate> candidates,
        ISet<string> completed,
        ISet<string> completedCatalogTexts)
    {
        candidates.Remove(candidate.Key);
        completed.Add(candidate.DedupKey);
        completedCatalogTexts.Add(RuntimeTextKey(candidate.Kind, candidate.SourceText));
        foreach (var alias in candidate.CompletionDedupKeys)
        {
            completed.Add(alias);
        }
    }

    internal int TopUpForegroundPlan(
        RuntimeForegroundPlan plan,
        IDictionary<string, RuntimeMissCandidate> candidates,
        ISet<string> completed,
        ISet<string> completedCatalogTexts,
        ref long candidateSequence)
    {
        if (_game.Engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
        {
            if (!plan.HasReadControlBoundary)
                plan.ApplyControlBoundary(_rpgMakerStraightLines.TryGetEnd(plan.Batch, plan.StartOrdinal, out var end)
                    ? end : plan.StartOrdinal);
            ReleaseCompletedForegroundCapacity(plan);
        }
        // The RPG text frontier counts unfinished work. Final cached text frees
        // capacity for the next straight-line slice without advancing the player.
        // Other engines retain their existing route and playback horizons.
        var focusedWork = plan.BufferedTextCount;
        if (!ShouldTopUpForegroundPlan(focusedWork, plan.Completed))
        {
            return 0;
        }

        var totalAdded = 0;
        while (!plan.Completed && focusedWork < ForegroundBufferedUniqueTextCount)
        {
            var requested = Math.Min(
                ForegroundWindowUniqueTextCount,
                ForegroundBufferedUniqueTextCount - focusedWork);
            var added = AddNextForegroundWindow(
                plan,
                candidates,
                completed,
                completedCatalogTexts,
                ref candidateSequence,
                requested);
            if (added == 0)
            {
                break;
            }

            totalAdded += added;
            focusedWork += added;
        }

        return totalAdded;
    }

    private bool ForegroundEntryIsFinal(CatalogEntry entry) =>
        NativeTextPolicy.IsAlreadyChinese(entry.Text, _settings.TargetLanguage, _settings.SourceLanguage, _coordinator.NativeSourceLanguageHint)
        || CacheSatisfiesProvider(_cache, _coordinator.ConfiguredResultQuality, _settings.SourceLanguage,
            _settings.TargetLanguage, entry.Kind, _coordinator.NativeIdentityContext(entry.Kind), entry.Text);

    private void ReleaseCompletedForegroundCapacity(RuntimeForegroundPlan plan)
    {
        if (_game.Engine is not (GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)) return;
        plan.ReleaseBufferedPositions(ordinal => ForegroundEntryIsFinal(plan.Batch.PositionedEntries[ordinal].Entry));
    }

    private bool IsInsideCompletedForegroundBuffer(RuntimeForegroundPlan? plan, CatalogSourceAnchor? anchor)
    {
        if (_game.Engine is not (GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
            || plan is null || anchor is null || !plan.HasReadControlBoundary
            || !plan.Batch.Source.Equals(anchor.Batch.Source, StringComparison.OrdinalIgnoreCase)
            || anchor.Ordinal < plan.StartOrdinal || anchor.Ordinal >= plan.NextWindowOrdinal
            || anchor.Ordinal >= plan.EndOrdinalExclusive) return false;
        // A single cached sentence beyond a gap is not a completed buffer.
        for (var ordinal = plan.StartOrdinal; ordinal <= anchor.Ordinal; ordinal++)
            if (!ForegroundEntryIsFinal(plan.Batch.PositionedEntries[ordinal].Entry)) return false;
        return true;
    }

    private bool CurrentRpgMakerPageIsFinal(IReadOnlyList<RuntimeResolvedProgressEntry> screen)
    {
        if (_game.Engine is not (GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)) return true;
        foreach (var resolved in screen.Where(value => value.Observation.ScreenId.Length > 0
                     && value.Observation.Kind is "dialogue" or "menu"))
        {
            var row = resolved.Observation;
            var text = RuntimeTextSource.Normalize(row.Kind, TextIdentity.Canonicalize(row.Text));
            var context = TranslationCache.IdentityContext(row.Kind, TextIdentity.Canonicalize(row.Context));
            if (NativeTextPolicy.IsAlreadyChinese(text, _settings.TargetLanguage, _settings.SourceLanguage, _coordinator.NativeSourceLanguageHint)
                || CacheSatisfiesProvider(_cache, _coordinator.ConfiguredResultQuality, _settings.SourceLanguage,
                    _settings.TargetLanguage, row.Kind, context, text)
                || context != ContextWithoutScene(context) && CacheSatisfiesProvider(_cache, _coordinator.ConfiguredResultQuality,
                    _settings.SourceLanguage, _settings.TargetLanguage, row.Kind, ContextWithoutScene(context), text)) continue;
            // A static line at this command may be cached while its resolved
            // variables or full-page body are new. The actual page still wins.
            return false;
        }
        return true;
    }

    private int AddNextForegroundWindow(
        RuntimeForegroundPlan plan,
        IDictionary<string, RuntimeMissCandidate> candidates,
        ISet<string> completed,
        ISet<string> completedCatalogTexts,
        ref long candidateSequence,
        int maximumUniqueTexts)
    {
        if (_catalogSourceBatchIndex is null || plan.Completed)
        {
            return 0;
        }

        var window = _catalogSourceBatchIndex.CreateUniqueWindow(
            plan.Batch,
            plan.NextWindowOrdinal,
            maximumUniqueTexts,
            plan.EndOrdinalExclusive);
        if (window.Entries.Count == 0)
        {
            plan.Completed = true;
            return 0;
        }

        plan.CurrentWindowStartOrdinal = window.StartOrdinal;
        plan.NextWindowOrdinal = window.EndOrdinalExclusive;
        plan.HasScheduledWindow = true;
        foreach (var positioned in window.Entries)
        {
            // Cached and already-owned items are playable horizon positions too.
            // Do not skip a cached window and accidentally scan a whole source.
            plan.TrackBufferedPosition(positioned.Ordinal);
            var entry = positioned.Entry;
            var text = TextIdentity.Canonicalize(entry.Text);
            var kind = string.IsNullOrWhiteSpace(entry.Kind)
                ? "dialogue"
                : entry.Kind.Trim().ToLowerInvariant();
            var identityContext = _coordinator.NativeIdentityContext(kind);
            var dedupKey = RuntimeDedupKey(kind, identityContext, text);
            var textKey = RuntimeTextKey(kind, text);
            if (text.Length == 0
                || completed.Contains(dedupKey)
                || completedCatalogTexts.Contains(textKey))
            {
                continue;
            }

            var key = RuntimeCandidateKey(plan.Generation, dedupKey);
            if (candidates.ContainsKey(key)
                || FindContextCompatibleCandidate(
                    candidates.Values,
                    plan.Generation,
                    kind,
                    text,
                    identityContext) is not null)
            {
                continue;
            }

            if (CacheSatisfiesProvider(
                    _cache,
                    _coordinator.RequiredDisplayQuality,
                    _settings.SourceLanguage,
                    _settings.TargetLanguage,
                    kind,
                    identityContext,
                    text))
            {
                RequestCachedRefinement(
                    kind, text, identityContext, entry.Source, entry.Node,
                    TranslationCoordinator.RequestPriority.Lookahead, plan.Generation);
                completed.Add(dedupKey);
                completedCatalogTexts.Add(textKey);
                continue;
            }

            _coordinator.ObserveProgress(kind, identityContext, text);
            var candidate = new RuntimeMissCandidate(
                key,
                dedupKey,
                kind,
                text,
                context: identityContext,
                entry.Source,
                entry.Node,
                DateTimeOffset.MinValue,
                RuntimeMissWorkPriority.Focused,
                plan.Generation,
                positioned.Ordinal,
                candidateSequence++);
            candidates[key] = candidate;
            _timeline.Record(
                "lookahead_buffered",
                RuntimeCandidateTimelineFields(candidate, outcome: "catalog_window"));
        }

        plan.Completed = plan.NextWindowOrdinal >= plan.EndOrdinalExclusive;
        return window.Entries.Count;
    }

    internal void AddOrPromoteCurrentCandidate(
        RuntimeProgressEntry observation,
        string source,
        int ordinal,
        long generation,
        IDictionary<string, RuntimeMissCandidate> candidates,
        ISet<string> completed,
        ISet<string> completedCatalogTexts,
        ref long candidateSequence)
    {
        var kind = string.IsNullOrWhiteSpace(observation.Kind)
            ? "ui"
            : observation.Kind.Trim().ToLowerInvariant();
        var sourceText = RuntimeTextSource.Normalize(kind, observation.Text);
        var context = TranslationCache.IdentityContext(kind, observation.Context);
        var dedupKey = RuntimeDedupKey(kind, context, sourceText);
        var textKey = RuntimeTextKey(kind, sourceText);
        if (completed.Contains(dedupKey))
        {
            // A playable draft was previously counted as complete by lookahead.
            // Its still-pending refinement now belongs to the visible screen,
            // and must be promoted through the existing exact-key SingleFlight.
            var owner = context;
            if (_coordinator.RequiredDisplayQuality < _coordinator.RequiredResultQuality)
                TryFindPlayableContext(kind, sourceText, context, out owner);
            RequestCachedRefinement(kind, sourceText, owner, source, observation.Location,
                TranslationCoordinator.RequestPriority.Live, generation);
            return;
        }

        var key = RuntimeCandidateKey(generation, dedupKey);
        if (candidates.TryGetValue(key, out var existing))
        {
            existing.PromoteToImmediate();
            if (existing.InFlight)
            {
                _coordinator.PromotePriority(
                    existing.Kind,
                    existing.SourceText,
                    existing.Context);
            }
            return;
        }

        var compatible = FindContextCompatibleCandidate(
            candidates.Values,
            generation,
            kind,
            sourceText,
            context);
        if (compatible is not null)
        {
            if (!compatible.InFlight
                && ContextWithoutScene(compatible.Context) == compatible.Context
                && ContextWithoutScene(context) != context)
            {
                // Prefer the live contextual prompt when the context-free
                // lookahead has not reached the provider yet.
                candidates.Remove(compatible.Key);
            }
            else
            {
                compatible.AddCompletionDedupKey(dedupKey);
                compatible.PromoteToImmediate();
                if (compatible.InFlight)
                {
                    _coordinator.PromotePriority(
                        compatible.Kind,
                        compatible.SourceText,
                        compatible.Context);
                }
                return;
            }
        }

        if (TryFindPlayableContext(kind, sourceText, context, out var cachedContext))
        {
            RequestCachedRefinement(
                kind, sourceText, cachedContext, source, observation.Location,
                TranslationCoordinator.RequestPriority.Live, generation);
            completed.Add(dedupKey);
            completedCatalogTexts.Add(textKey);
            return;
        }

        _coordinator.ObserveProgress(kind, context, sourceText);
        var candidate = new RuntimeMissCandidate(
            key,
            dedupKey,
            kind,
            sourceText,
            context,
            source,
            observation.Location,
            DateTimeOffset.MinValue,
            RuntimeMissWorkPriority.Immediate,
            generation,
            ordinal,
            candidateSequence++);
        candidates[key] = candidate;
        _timeline.Record(
            "live_buffered",
            RuntimeCandidateTimelineFields(candidate, outcome: "current_screen"));
    }

    // Captures and predictions carry the script node, while offline chapters
    // store a scene-free key in the same native language. A hit still belongs
    // to the requested scene for deduplication. Refine only its actual owner.
    private bool TryFindPlayableContext(string kind, string text, string context, out string owner)
    {
        bool Playable(string key) => CacheSatisfiesProvider(_cache, _coordinator.RequiredDisplayQuality,
            _settings.SourceLanguage, _settings.TargetLanguage, kind, key, text);

        owner = context;
        if (Playable(context)) return true;
        var layer = ContextWithoutScene(context);
        if (layer == context || layer.Length == 0 && context.StartsWith(RenPyNativeLanguageContext.Prefix, StringComparison.Ordinal)
            || !Playable(layer)) return false;
        owner = layer;
        return true;
    }

    private void RequestCachedRefinement(
        string kind,
        string text,
        string context,
        string source,
        string node,
        TranslationCoordinator.RequestPriority priority,
        long generation)
    {
        _coordinator.ObserveProgress(kind, context, text);
        if (_coordinator.RequiredDisplayQuality >= _coordinator.RequiredResultQuality
            || CacheSatisfiesProvider(
                _cache,
                _coordinator.RequiredResultQuality,
                _settings.SourceLanguage,
                _settings.TargetLanguage,
                kind,
                context,
                text))
        {
            return;
        }

        // A saved draft is immediately playable, but still owns an independent
        // refinement obligation. The coordinator deduplicates and retains it;
        // it must not occupy this runtime's first-display horizon bookkeeping.
        _coordinator.RequestWithState(
            kind,
            text,
            context: context,
            nodeId: node,
            branchPath: source,
            priority: priority,
            focusGeneration: generation);
    }

    internal void AddRoutePredictionCandidates(
        BridgeRoutePrediction prediction,
        long generation,
        IDictionary<string, RuntimeMissCandidate> candidates,
        ISet<string> completed,
        ref long sequence)
    {
        foreach (var entry in prediction.Entries.Take(LocalTranslationScheduling.TextHorizon(_settings)))
        {
            var text = TextIdentity.Canonicalize(entry.Text);
            text = RuntimeTextSource.Normalize(entry.Kind, text);
            var context = TranslationCache.IdentityContext(entry.Kind,
                TextIdentity.Canonicalize(entry.Context ?? ""));
            var identity = RuntimeDedupKey(entry.Kind, context, text);
            if (completed.Contains(identity)) continue;
            if (FindContextCompatibleCandidate(candidates.Values, generation, entry.Kind, text, context) is not null)
                continue;
            if (TryFindPlayableContext(entry.Kind, text, context, out var cachedContext))
            {
                RequestCachedRefinement(entry.Kind, text, cachedContext, entry.BranchPath ?? "route",
                    entry.NodeId ?? "", TranslationCoordinator.RequestPriority.Lookahead, generation);
                completed.Add(identity);
                continue;
            }
            var key = RuntimeCandidateKey(generation, identity);
            _coordinator.ObserveProgress(entry.Kind, context, text);
            var candidate = new RuntimeMissCandidate(key, identity, entry.Kind, text, context,
                entry.BranchPath ?? "route", entry.NodeId ?? "", DateTimeOffset.MinValue,
                RuntimeMissWorkPriority.Focused, generation, ordinal: -1, sequence++)
            {
                SpeakerKey = entry.SpeakerKey ?? "",
                SpeakerDisplay = entry.SpeakerDisplay ?? "",
            };
            candidates[key] = candidate;
            _timeline.Record("lookahead_buffered",
                RuntimeCandidateTimelineFields(candidate, "reachable_route"));
        }
    }

    internal static bool IsPredictedRouteContinuation(
        BridgeRoutePrediction? previous, BridgeRuntimeTextObservation next)
    {
        if (previous is null || previous.Anchor.ConnectionId != next.ConnectionId) return false;
        return previous.Entries.Any(entry => entry.Kind == next.Kind
            && TextIdentity.Canonicalize(entry.Text) == TextIdentity.Canonicalize(next.Text)
            && TextIdentity.Canonicalize(entry.Context ?? "") == TextIdentity.Canonicalize(next.Context)
            && !string.IsNullOrWhiteSpace(entry.NodeId)
            && string.Equals(entry.NodeId, next.Location, StringComparison.Ordinal));
    }

    internal static RuntimeMissCandidate? FindContextCompatibleCandidate(
        IEnumerable<RuntimeMissCandidate> candidates,
        long generation,
        string kind,
        string sourceText,
        string context) => candidates.FirstOrDefault(candidate =>
        candidate.Generation == generation
        && string.Equals(candidate.Kind, kind, StringComparison.Ordinal)
        && string.Equals(candidate.SourceText, sourceText, StringComparison.Ordinal)
        && CompatibleRuntimeContext(candidate.Context, context));

    private static string ContextWithoutScene(string context) => RenPyNativeLanguageContext.TryRead(context, out var language, out _)
        ? RenPyNativeLanguageContext.Scope(language, "") : "";

    private static bool CompatibleRuntimeContext(string left, string right)
    {
        var leftScoped = RenPyNativeLanguageContext.TryRead(left, out var leftLanguage, out var leftOriginal);
        var rightScoped = RenPyNativeLanguageContext.TryRead(right, out var rightLanguage, out var rightOriginal);
        if (leftScoped || rightScoped) return leftScoped && rightScoped && leftLanguage == rightLanguage
            && (leftOriginal == rightOriginal || leftOriginal.Length == 0 || rightOriginal.Length == 0);
        return left == right || left.Length == 0 || right.Length == 0;
    }

    internal static bool ShouldResetForegroundPlan(
        int screenOrdinal,
        int activeWindowStartOrdinal) =>
        activeWindowStartOrdinal >= 0
        && screenOrdinal - activeWindowStartOrdinal >= ForegroundLagResetThreshold;

    internal static bool CanUseAnchorForLookahead(
        GameEngineKind engine,
        CatalogSourceAnchor anchor) =>
        engine is not (GameEngineKind.UnityMono or GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
        || anchor.SourceResolvedFromLocation;

    internal static bool RequiresNewFocusGeneration(
        RuntimeFocusCursor? settledFocus,
        CatalogSourceAnchor? latestAnchor,
        int? translationFrontierOrdinal = null,
        bool followsPrediction = false)
    {
        if (settledFocus is null)
        {
            return false;
        }

        if (latestAnchor is null)
        {
            return settledFocus.Value.IsReachable;
        }

        if (!settledFocus.Value.IsReachable
            || !string.Equals(
                settledFocus.Value.Source,
                latestAnchor.Batch.Source,
                StringComparison.OrdinalIgnoreCase))
        {
            // A normal predicted cross-file continuation can retain overlapping
            // work. It must not bypass same-source jumps/lag or burst detection.
            return !followsPrediction;
        }

        var delta = latestAnchor.Ordinal - settledFocus.Value.Ordinal;
        if (delta < 0 || delta >= ForegroundLagResetThreshold)
        {
            return true;
        }

        // A player can advance one line at a time for longer than the burst
        // window while the provider is still blocked near the old playback
        // head. Compare against the oldest untranslated position as well as
        // the last observed screen so a 1 -> 11 lag always forces a seek.
        return translationFrontierOrdinal is { } frontier
               && latestAnchor.Ordinal - frontier >= ForegroundLagResetThreshold;
    }

    internal static int CatalogRequestLimit(GameEngineKind engine, bool waitingForBridge,
        bool playbackHeadObserved, bool coldBackgroundSuspended) =>
        waitingForBridge || engine == GameEngineKind.RenPy || coldBackgroundSuspended ? 0
            : playbackHeadObserved ? MaximumCatalogRequestsWhilePlaybackActive : MaximumCatalogRequestsInFlight;

    internal static bool RuntimeMissesAreHistoryOnly(GameEngineKind engine, bool settling,
        bool firstSnapshot, bool hasObservedProgress) =>
        engine == GameEngineKind.RenPy || settling || firstSnapshot && hasObservedProgress;

    internal static bool ShouldTopUpForegroundPlan(
        int focusedWorkCount,
        bool completed) =>
        !completed && focusedWorkCount <= ForegroundRefillLowWatermark;

    internal static CatalogSourceAnchor? SelectForegroundAnchor(
        IReadOnlyList<RuntimeResolvedProgressEntry> observations,
        string? currentPlanSource,
        bool currentPlanCompleted)
    {
        _ = currentPlanSource;
        _ = currentPlanCompleted;
        if (observations.Count == 0)
        {
            return null;
        }

        var page = SelectLatestRpgMakerScreen(observations);
        if (page is not null)
        {
            // A message page is simultaneous visible text. Its first reliable
            // dialogue is the head; the final fragment must not skip siblings.
            return page.Where(value => value.Observation.Kind == "dialogue" && value.Anchor is not null)
                .OrderBy(value => value.Sequence).FirstOrDefault()?.Anchor
                ?? page.Where(value => value.Anchor is not null).OrderBy(value => value.Sequence).FirstOrDefault()?.Anchor;
        }

        // Decide which event family is newest before filtering unresolved
        // anchors. Otherwise an older resolvable dialogue can incorrectly win
        // over the actual current dynamic UI (or vice versa).
        var latestDialogue = observations
            .Where(static value => string.Equals(
                value.Observation.Kind,
                "dialogue",
                StringComparison.Ordinal))
            .OrderBy(static value => value.Sequence)
            .LastOrDefault();
        var interactive = observations
            .Where(static value => IsInteractiveProgressKind(value.Observation.Kind))
            .ToArray();
        var latestInteractive = interactive
            .OrderBy(static value => value.Sequence)
            .LastOrDefault();

        if (latestInteractive is null
            || latestDialogue is not null
            && latestDialogue.Sequence > latestInteractive.Sequence)
        {
            // Null is deliberate when the newest dialogue cannot be mapped:
            // never fall back to an older source and translate stale lookahead.
            return latestDialogue?.Anchor;
        }

        if (latestInteractive.Anchor is null)
        {
            // The current item itself still enters Immediate through
            // SelectCurrentScreenProgress, but without a verified catalog
            // ordinal there is no safe source window to preload.
            return null;
        }

        // The latest visible event family wins. When a phone/menu screen
        // appears after an older dialogue, group every menu/UI record from the
        // same source after that dialogue into one screen so many controls do
        // not look like a ten-line story jump. A single UI record is enough:
        // bridge-side de-duplication may mean it will never be emitted again.
        var afterDialogueSequence = latestDialogue?.Sequence ?? -1;
        var currentGroup = interactive
            .Where(static value => value.Anchor is not null)
            .Where(value => value.Sequence > afterDialogueSequence)
            .Where(value => string.Equals(
                value.Anchor!.Batch.Source,
                latestInteractive.Anchor!.Batch.Source,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return SelectMinimumOrdinalAnchor(currentGroup);
    }

    private const string MenuNarration = "#menu:narration";
    private static bool IsChoicePromptLocation(string location) =>
        location.Length > MenuNarration.Length && location.EndsWith(MenuNarration, StringComparison.Ordinal);

    private static bool IsChoicePrompt(RuntimeProgressEntry row) =>
        row.Kind == "dialogue" && IsChoicePromptLocation(row.Location);

    private static bool IsChoiceContent(RuntimeProgressEntry row) =>
        row.Kind != "dialogue" || IsChoicePrompt(row);

    internal static IReadOnlyList<RuntimeResolvedProgressEntry> SelectCurrentScreenProgress(
        IReadOnlyList<RuntimeResolvedProgressEntry> observations)
    {
        var page = SelectLatestRpgMakerScreen(observations);
        if (page is not null)
            return page.Concat(observations.Where(value => value.Observation.ScreenId.Length == 0
                && value.Observation.Kind is not ("dialogue" or "menu"))).ToArray();
        var latestDialogueSequence = observations
            .Where(static value => string.Equals(
                value.Observation.Kind,
                "dialogue",
                StringComparison.Ordinal))
            .Select(static value => value.Sequence)
            .DefaultIfEmpty(-1)
            .Max();

        var latestInteractiveSequence = observations
            .Where(static value => IsInteractiveProgressKind(value.Observation.Kind))
            .Select(static value => value.Sequence)
            .DefaultIfEmpty(-1)
            .Max();
        if (latestInteractiveSequence > latestDialogueSequence)
        {
            // A later menu/UI event supersedes dialogue history from the same
            // poll or initial tail. Keep all newly visible non-dialogue items
            // after that boundary because one screen can span several sources.
            var prompt = observations.LastOrDefault(x =>
                x.Sequence == latestDialogueSequence && IsChoicePrompt(x.Observation));
            if (prompt is not null)
            {
                // A live prompt and choices share the same Ren'Py AST menu.
                // A newer menu must not inherit the previous question.
                var prefix = prompt.Observation.Location[..^"narration".Length];
                var lastMenu = observations.Where(x => x.Sequence > latestDialogueSequence
                    && x.Observation.Kind == "menu").MaxBy(x => x.Sequence);
                if (lastMenu is not null && !lastMenu.Observation.Location.StartsWith(prefix, StringComparison.Ordinal))
                    prompt = null;
            }
            return observations.Where(value => value == prompt
                || value.Sequence > latestDialogueSequence && value.Observation.Kind != "dialogue").ToArray();
        }

        return observations
            .Where(value => !string.Equals(
                                value.Observation.Kind,
                                "dialogue",
                                StringComparison.Ordinal)
                            || value.Sequence == latestDialogueSequence)
            .ToArray();
    }

    private static IReadOnlyList<RuntimeResolvedProgressEntry>? SelectLatestRpgMakerScreen(
        IReadOnlyList<RuntimeResolvedProgressEntry> observations)
    {
        var latest = observations.Where(value => RpgMakerScreenProtocol.TryGetSession(value.Observation.ScreenId, out _)
            && (value.Observation.Kind == "screen" || value.Observation.Location.StartsWith("rpgm:", StringComparison.Ordinal)))
            .OrderBy(value => value.Observation.ScreenRevision).ThenBy(value => value.Sequence).LastOrDefault();
        return latest is null ? null : observations.Where(value => value.Observation.ScreenId == latest.Observation.ScreenId
            && value.Observation.ScreenRevision == latest.Observation.ScreenRevision
            && value.Observation.Kind != "screen").OrderBy(value => value.Sequence).ToArray();
    }

    private static bool IsInteractiveProgressKind(string kind) =>
        string.Equals(kind, "menu", StringComparison.Ordinal)
        || string.Equals(kind, "name", StringComparison.Ordinal)
        || string.Equals(kind, "description", StringComparison.Ordinal)
        || string.Equals(kind, "ui", StringComparison.Ordinal);

    private static CatalogSourceAnchor SelectMinimumOrdinalAnchor(
        IReadOnlyList<RuntimeResolvedProgressEntry> observations) => observations
        .OrderBy(static value => value.Anchor!.Ordinal)
        .ThenByDescending(static value => value.Sequence)
        .First()
        .Anchor!;

    internal int? FindOldestOutstandingOrdinal(
        IEnumerable<RuntimeMissCandidate> candidates,
        long generation,
        string source)
    {
        var ordinals = candidates
            .Where(candidate => candidate.Generation == generation
                                && candidate.Ordinal >= 0
                                && string.Equals(
                                    candidate.Source,
                                    source,
                                    StringComparison.OrdinalIgnoreCase)
                                && !CacheSatisfiesProvider(
                                    _cache,
                                    _coordinator.RequiredDisplayQuality,
                                    _settings.SourceLanguage,
                                    _settings.TargetLanguage,
                                    candidate.Kind,
                                    candidate.Context,
                                    candidate.SourceText))
            .Select(static candidate => candidate.Ordinal)
            .ToArray();
        return ordinals.Length == 0 ? null : ordinals.Min();
    }

    private static void RemovePassedUnsubmittedFocusedCandidates(
        IDictionary<string, RuntimeMissCandidate> candidates,
        long generation,
        int currentOrdinal)
    {
        foreach (var key in candidates
                     .Where(pair => pair.Value.Generation == generation
                                    && pair.Value.Priority == RuntimeMissWorkPriority.Focused
                                    && !pair.Value.InFlight
                                    && pair.Value.Ordinal >= 0
                                    && pair.Value.Ordinal < currentOrdinal)
                     .Select(static pair => pair.Key)
                     .ToArray())
        {
            candidates.Remove(key);
        }
    }

    private static void RemoveObsoleteRuntimeCandidates(
        IDictionary<string, RuntimeMissCandidate> candidates,
        long activeGeneration)
    {
        foreach (var key in candidates
                     .Where(pair => pair.Value.Generation < activeGeneration)
                     .Select(static pair => pair.Key)
                     .ToArray())
        {
            candidates.Remove(key);
        }
    }

    private static string RuntimeCandidateKey(long generation, string text) =>
        string.Join('\u001e', generation, text);

    internal static string RuntimeDedupKey(string kind, string context, string text) =>
        string.Join('\u001f', kind, TranslationCache.IdentityContext(kind, context), text);

    private static string RuntimeTextKey(string kind, string text) =>
        string.Join('\u001f', kind, text);

    private static TimeSpan Min(TimeSpan left, TimeSpan right) =>
        left <= right ? left : right;

    internal static IReadOnlyList<RuntimeMissCandidate> SelectDueRuntimeMissCandidates(
        IEnumerable<RuntimeMissCandidate> candidates,
        DateTimeOffset now,
        int requestsInFlight,
        int focusedRequestsInFlight,
        long? focusGeneration = null,
        int maximumFocusedRequests = MaximumFocusedCatalogRequestsInFlight)
    {
        var available = Math.Max(0, MaximumRuntimeMissRequestsInFlight - requestsInFlight);
        if (available == 0)
        {
            return [];
        }

        var due = candidates
            .Where(candidate => !candidate.InFlight
                                && candidate.NextAttemptAt <= now
                                && (focusGeneration is null
                                    || candidate.Generation == focusGeneration.Value))
            .ToArray();
        var selected = due
            .Where(candidate => candidate.Priority == RuntimeMissWorkPriority.Immediate)
            // Current-only/unresolved captures have no safe ordinal. When the
            // provider falls behind, prefer the newest observed screen instead
            // of draining skipped history from oldest to newest.
            .OrderByDescending(candidate => candidate.Sequence)
            .Take(available)
            .ToList();
        available -= selected.Count;
        if (available == 0)
        {
            return selected;
        }

        // Never fill all 64 runtime slots with speculative same-file work.
        // The reserved headroom lets a later on-screen miss enter the live
        // coordinator immediately instead of waiting for a whole file batch.
        var focusedCapacity = Math.Max(
            0,
            Math.Min(MaximumRuntimeMissRequestsInFlight / 2, maximumFocusedRequests) - focusedRequestsInFlight);
        selected.AddRange(due
            .Where(candidate => candidate.Priority == RuntimeMissWorkPriority.Focused)
            .OrderBy(candidate => candidate.Ordinal)
            .ThenBy(candidate => candidate.Sequence)
            .Take(Math.Min(available, focusedCapacity)));
        return selected;
    }

    private async Task<bool> RequestRuntimeMissAsync(
        RuntimeMissCandidate candidate,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TranslationCoordinator.RequestHandle handle;
        lock (_nativeLanguageStateGate)
        {
        if (_game.Engine == GameEngineKind.RenPy && Volatile.Read(ref _nativeLanguageState) is { Version: 2 } state
            && (Volatile.Read(ref _nativeLanguageTransitioning) != 0 || candidate.Generation != _coordinator.CurrentFocusGeneration
                || !RenPyNativeLanguageContext.TryRead(candidate.Context, out var layer, out _) || layer != state.Language)) return false;
        handle = _coordinator.RequestWithState(
            candidate.Kind,
            candidate.SourceText,
            context: candidate.Context,
            speakerKey: candidate.SpeakerKey,
            speakerDisplay: candidate.SpeakerDisplay,
            nodeId: (candidate.Priority == RuntimeMissWorkPriority.Immediate
                ? "runtime-template:"
                : "focused-catalog:") + candidate.Node,
            branchPath: candidate.Source,
            priority: candidate.Priority == RuntimeMissWorkPriority.Immediate
                ? TranslationCoordinator.RequestPriority.Live
                : TranslationCoordinator.RequestPriority.Lookahead,
            focusGeneration: candidate.Generation);
        }
        if (handle.Disposition == TranslationCoordinator.RequestDisposition.Stopped)
        {
            return false;
        }

        return await handle.Completion.WaitAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    internal static IReadOnlyList<RuntimeProgressEntry> ReadRuntimeProgressUpdates(
        string path,
        RuntimeProgressTailState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                32 * 1024,
                FileOptions.SequentialScan);
            if (state.Initialized
                && (stream.Length < state.Offset
                    || !RuntimeProgressTailAnchorMatches(stream, state)))
            {
                state.Reset();
            }

            var initializing = !state.Initialized;
            var historical = new List<RuntimeProgressEntry>(
                MaximumInitialRuntimeProgressEntries);
            var updates = new List<RuntimeProgressEntry>();
            stream.Position = Math.Min(state.Offset, stream.Length);
            var nextOffset = stream.Position;
            var line = new List<byte>(state.Carry);
            var discardLine = state.DiscardingOversizedLine;
            var buffer = new byte[32 * 1024];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    break;
                }

                nextOffset += read;
                for (var index = 0; index < read; index++)
                {
                    var value = buffer[index];
                    if (value == (byte)'\n')
                    {
                        if (!discardLine)
                        {
                            if (line.Count > 0 && line[^1] == (byte)'\r')
                            {
                                line.RemoveAt(line.Count - 1);
                            }

                            if (TryParseRuntimeProgressBytes(line, out var parsed))
                            {
                                if (parsed[0].ScreenId.Length > 0)
                                {
                                    var destination = initializing ? historical : updates;
                                    var previous = destination.LastOrDefault(value => value.ScreenId.Length > 0);
                                    var sameSession = previous is not null
                                        && RpgMakerScreenProtocol.TryGetSession(previous.ScreenId, out var previousSession)
                                        && RpgMakerScreenProtocol.TryGetSession(parsed[0].ScreenId, out var parsedSession)
                                        && previousSession == parsedSession;
                                    if (!sameSession || parsed[0].ScreenRevision > previous!.ScreenRevision)
                                    {
                                        destination.RemoveAll(value => value.ScreenId.Length > 0);
                                        destination.AddRange(parsed);
                                    }
                                }
                                else if (initializing)
                                {
                                    AddBoundedHistoricalProgress(historical, parsed[0]);
                                }
                                else
                                {
                                    updates.Add(parsed[0]);
                                }
                            }
                        }

                        line.Clear();
                        discardLine = false;
                        continue;
                    }

                    if (discardLine)
                    {
                        continue;
                    }

                    if (line.Count >= MaximumRuntimeProgressLineBytes)
                    {
                        line.Clear();
                        discardLine = true;
                        continue;
                    }

                    line.Add(value);
                }
            }

            state.Carry = line.ToArray();
            state.DiscardingOversizedLine = discardLine;
            state.Offset = nextOffset;
            state.Initialized = true;
            state.TailAnchor = ReadRuntimeProgressTailAnchor(stream, nextOffset);
            return initializing ? historical : updates;
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or DecoderFallbackException)
        {
            return [];
        }
    }

    private static void AddBoundedHistoricalProgress(
        IList<RuntimeProgressEntry> entries,
        RuntimeProgressEntry entry)
    {
        var existing = entries
            .Select(static (value, index) => (value, index))
            .FirstOrDefault(value => value.value.ScreenId.Length == 0 && string.Equals(
                                         value.value.Kind,
                                         entry.Kind,
                                         StringComparison.Ordinal)
                                     && string.Equals(
                                         value.value.Text,
                                         entry.Text,
                                         StringComparison.Ordinal)
                                     && string.Equals(
                                         value.value.Context,
                                         entry.Context,
                                         StringComparison.Ordinal)
                                     && string.Equals(
                                         value.value.Location,
                                         entry.Location,
                                         StringComparison.Ordinal));
        if (existing.value is not null)
        {
            entries.RemoveAt(existing.index);
        }

        entries.Add(entry);
        while (entries.Count(value => value.ScreenId.Length == 0) > MaximumInitialRuntimeProgressEntries)
        {
            var oldestLegacy = entries.Select((value, index) => (value, index))
                .First(value => value.value.ScreenId.Length == 0).index;
            entries.RemoveAt(oldestLegacy);
        }
    }

    private static bool RuntimeProgressTailAnchorMatches(
        FileStream stream,
        RuntimeProgressTailState state)
    {
        if (state.TailAnchor.Length == 0 || state.Offset == 0)
        {
            return true;
        }

        var expected = state.TailAnchor;
        var start = state.Offset - expected.Length;
        if (start < 0 || stream.Length < state.Offset)
        {
            return false;
        }

        var actual = new byte[expected.Length];
        stream.Position = start;
        var read = 0;
        while (read < actual.Length)
        {
            var count = stream.Read(actual, read, actual.Length - read);
            if (count == 0)
            {
                return false;
            }

            read += count;
        }

        return actual.AsSpan().SequenceEqual(expected);
    }

    private static byte[] ReadRuntimeProgressTailAnchor(FileStream stream, long offset)
    {
        var length = (int)Math.Min(RuntimeProgressTailAnchorBytes, offset);
        if (length <= 0)
        {
            return [];
        }

        var anchor = new byte[length];
        stream.Position = offset - length;
        var read = 0;
        while (read < anchor.Length)
        {
            var count = stream.Read(anchor, read, anchor.Length - read);
            if (count == 0)
            {
                return anchor[..read];
            }

            read += count;
        }

        return anchor;
    }

    internal static bool TryParseRuntimeProgressLine(
        string line,
        out RuntimeProgressEntry entry)
    {
        entry = null!;
        if (string.IsNullOrEmpty(line))
        {
            return false;
        }

        try
        {
            if (StrictUtf8.GetByteCount(line) > MaximumRuntimeProgressLineBytes)
            {
                return false;
            }
        }
        catch (EncoderFallbackException)
        {
            return false;
        }

        var parts = line.Split('\t');
        var languageSession = "";
        long languageRevision = 0;
        var start = 1;
        if (parts.Length == 7 && parts[0] == "v3")
        {
            if (!BridgeServer.ValidLanguageSession(parts[1])
                || !long.TryParse(parts[2], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out languageRevision)
                || languageRevision is <= 0 or > 9_007_199_254_740_991) return false;
            languageSession = parts[1];
            start = 3;
        }
        else if (parts.Length != 5 || parts[0] != "v1") return false;
        if (!BridgeServer.IsTextKind(parts[start]) && parts[start] != "script"
            || parts[start] == "description" && parts[0] != "v1")
        {
            return false;
        }

        if (!TryDecodeRuntimeProgressField(
                parts[start + 1],
                MaximumRuntimeProgressTextChars,
                allowEmpty: false,
                out var text)
            || !TryDecodeRuntimeProgressField(
                parts[start + 2],
                MaximumRuntimeProgressContextChars,
                allowEmpty: true,
                out var context)
            || !TryDecodeRuntimeProgressField(
                parts[start + 3],
                MaximumRuntimeProgressLocationChars,
                allowEmpty: false,
                out var location))
        {
            return false;
        }

        text = TextIdentity.Canonicalize(text);
        context = TextIdentity.Canonicalize(context);
        location = location.Trim();
        if (text.Length == 0
            || text.Length > MaximumRuntimeProgressTextChars
            || DiagnosticTextPolicy.IsRenPyParseReport(text)
            || text.Contains('\0')
            || context.Length > MaximumRuntimeProgressContextChars
            || context.Contains('\0')
            || location.Length == 0
            || location.Length > MaximumRuntimeProgressLocationChars
            || location.Any(char.IsControl))
        {
            return false;
        }

        entry = new RuntimeProgressEntry(parts[start], text, context, location,
            LanguageSessionId: languageSession, LanguageRevision: languageRevision);
        return true;
    }

    private static bool TryParseRuntimeProgressBytes(
        IReadOnlyList<byte> bytes,
        out IReadOnlyList<RuntimeProgressEntry> entries)
    {
        entries = [];
        if (bytes.Count == 0 || bytes.Count > MaximumRuntimeProgressLineBytes)
        {
            return false;
        }

        try
        {
            var value = bytes is byte[] array
                ? StrictUtf8.GetString(array)
                : StrictUtf8.GetString(bytes.ToArray());
            return TryParseRuntimeProgressEntries(value, out entries);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    internal static bool TryParseRuntimeProgressEntries(string line, out IReadOnlyList<RuntimeProgressEntry> entries)
    {
        entries = [];
        if (line.StartsWith("v2\tscreen\t", StringComparison.Ordinal))
        {
            if (line.Length > MaximumRuntimeProgressLineBytes || line.AsSpan(10).Contains('\t')) return false;
            if (!TryDecodeRuntimeProgressField(line[10..], RpgMakerScreenProtocol.MaximumJsonBytes,
                allowEmpty: false, out var json)
                || !RpgMakerScreenProtocol.TryParse(json, "", out var screen)) return false;
            entries = ScreenProgress(screen);
            return true;
        }
        if (!TryParseRuntimeProgressLine(line, out var entry)) return false;
        entries = [entry];
        return true;
    }

    private static IReadOnlyList<RuntimeProgressEntry> ScreenProgress(BridgeRuntimeScreenObservation screen) =>
        screen.Entries.Count == 0 ? [new("screen", "", "", "", screen.ScreenId, screen.ScreenRevision)]
        : screen.Entries.Select(value => new RuntimeProgressEntry(value.Kind, value.Text, value.Context, value.Location,
            screen.ScreenId, screen.ScreenRevision, value.SpeakerKey, value.SpeakerDisplay)).ToArray();

    private static bool TryDecodeRuntimeProgressField(
        string encoded,
        int maximumChars,
        bool allowEmpty,
        out string value)
    {
        value = string.Empty;
        if (encoded.Any(char.IsWhiteSpace))
        {
            return false;
        }

        try
        {
            value = StrictUtf8.GetString(Convert.FromBase64String(encoded));
            return value.Length <= maximumChars && (allowEmpty || value.Length > 0);
        }
        catch (Exception exception) when (exception is FormatException
                                          or DecoderFallbackException)
        {
            value = string.Empty;
            return false;
        }
    }

    internal static IReadOnlyList<string> ReadRuntimeSourceHints(
        string path,
        CancellationToken cancellationToken = default)
    {
        var hints = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
        {
            return hints;
        }

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                16 * 1024,
                FileOptions.SequentialScan);
            using var reader = new StreamReader(
                stream,
                StrictUtf8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 16 * 1024,
                leaveOpen: false);
            while (hints.Count < MaximumRuntimeSourceHints
                   && reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (line.Length == 0 || line.Length > MaximumRuntimeSourceEncodedChars)
                {
                    continue;
                }

                string hint;
                try
                {
                    hint = StrictUtf8.GetString(Convert.FromBase64String(line)).Trim();
                }
                catch (Exception exception) when (exception is FormatException
                                                  or DecoderFallbackException)
                {
                    continue;
                }

                if (hint.Length == 0
                    || hint.Length > 512
                    || hint.Any(char.IsControl)
                    || !seen.Add(hint))
                {
                    continue;
                }

                hints.Add(hint);
            }
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or DecoderFallbackException)
        {
            // A bridge may be appending while this snapshot is read. The next
            // stamp change will retry, and a partial line is never trusted.
        }

        return hints;
    }

    private static bool TryGetRuntimeFileStamp(
        string path,
        out RuntimeTelemetryFileStamp stamp)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                stamp = default;
                return false;
            }

            stamp = new RuntimeTelemetryFileStamp(info.LastWriteTimeUtc.Ticks, info.Length);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            stamp = default;
            return false;
        }
    }

    internal enum RuntimeMissWorkPriority
    {
        Immediate = 0,
        Focused = 1,
    }

    internal sealed class RuntimeMissCandidate(
        string key,
        string dedupKey,
        string kind,
        string sourceText,
        string context,
        string source,
        string node,
        DateTimeOffset nextAttemptAt,
        RuntimeMissWorkPriority priority,
        long generation,
        int ordinal,
        long sequence)
    {
        private readonly HashSet<string> _completionDedupKeys = new(StringComparer.Ordinal);

        public string Key { get; } = key;
        public string DedupKey { get; } = dedupKey;
        public string Kind { get; } = kind;
        public string SourceText { get; } = sourceText;
        public string Context { get; } = context;
        public string Source { get; } = source;
        public string Node { get; } = node;
        public string SpeakerKey { get; init; } = "";
        public string SpeakerDisplay { get; init; } = "";
        public DateTimeOffset NextAttemptAt { get; set; } = nextAttemptAt;
        public RuntimeMissWorkPriority Priority { get; private set; } = priority;
        public long Generation { get; } = generation;
        public int Ordinal { get; } = ordinal;
        public long Sequence { get; } = sequence;
        public bool InFlight { get; set; }
        public IReadOnlyCollection<string> CompletionDedupKeys => _completionDedupKeys;

        public void AddCompletionDedupKey(string dedupKey)
        {
            if (!string.Equals(dedupKey, DedupKey, StringComparison.Ordinal))
            {
                _completionDedupKeys.Add(dedupKey);
            }
        }

        public void PromoteToImmediate()
        {
            Priority = RuntimeMissWorkPriority.Immediate;
            NextAttemptAt = DateTimeOffset.MinValue;
        }
    }

    internal sealed record RuntimeProgressEntry(
        string Kind,
        string Text,
        string Context,
        string Location,
        string ScreenId = "",
        long ScreenRevision = 0,
        string SpeakerKey = "",
        string SpeakerDisplay = "",
        string LanguageSessionId = "",
        long LanguageRevision = 0);

    internal sealed class RuntimeNativeLanguageProgressInbox
    {
        private readonly List<(RuntimeProgressEntry Entry, DateTimeOffset Seen)> _future = [];
        internal IReadOnlyList<RuntimeProgressEntry> Drain(IReadOnlyList<RuntimeProgressEntry> incoming,
            BridgeNativeLanguageState? state, DateTimeOffset now)
        {
            bool Matches(RuntimeProgressEntry row) => state is { Version: 2 }
                ? row.LanguageSessionId == state.LanguageSessionId && row.LanguageRevision == state.LanguageRevision
                    && RenPyNativeLanguageContext.TryRead(row.Context, out var language, out _) && language == state.Language
                : row.LanguageSessionId.Length == 0 && row.LanguageRevision == 0;
            var ready = incoming.Where(Matches).ToList();
            foreach (var row in incoming.Where(row => row.LanguageRevision > 0 && !Matches(row)))
            {
                if (state is { Version: 2 } && row.LanguageSessionId == state.LanguageSessionId
                    && row.LanguageRevision < state.LanguageRevision) continue;
                _future.Add((row, now));
            }
            ready.AddRange(_future.Where(value => now - value.Seen <= TimeSpan.FromSeconds(10) && Matches(value.Entry)).Select(value => value.Entry));
            _future.RemoveAll(value => Matches(value.Entry) || now - value.Seen > TimeSpan.FromSeconds(10)
                || state is { Version: 2 } && value.Entry.LanguageSessionId == state.LanguageSessionId
                    && value.Entry.LanguageRevision < state.LanguageRevision);
            if (_future.Count > 128) _future.RemoveRange(0, _future.Count - 128);
            return DistinctRuntimeProgress(ready);
        }
    }

    internal sealed class RuntimeRpgMakerScreenInbox
    {
        private readonly object _gate = new();
        private string _session = "";
        private string _connection = "";
        private long _revision;
        private BridgeRuntimeScreenObservation? _pending;
        private BridgeRuntimeScreenObservation? _current;
        private bool _disconnected;
        private readonly HashSet<string> _retiredSessions = new(StringComparer.Ordinal);
        private readonly Queue<string> _retiredOrder = new();
        internal bool HasSession { get { lock (_gate) return _session.Length > 0; } }
        internal bool HasPending { get { lock (_gate) return _pending is not null; } }
        internal BridgeRuntimeScreenObservation? CurrentPage
        {
            get { lock (_gate) return _current is { Entries.Count: > 0 } ? _current : null; }
        }

        internal bool Offer(BridgeRuntimeScreenObservation screen)
        {
            if (!RpgMakerScreenProtocol.TryGetSession(screen.ScreenId, out var session)) return false;
            lock (_gate)
            {
                if (_session != session)
                {
                    // Only a current socket capture may activate a new game
                    // session. An old durable tail cannot resurrect its pages.
                    if (_retiredSessions.Contains(session)
                        || screen.ConnectionId.Length == 0 && _session.Length > 0) return false;
                    if (_session.Length > 0)
                    {
                        _retiredSessions.Add(_session);
                        _retiredOrder.Enqueue(_session);
                        while (_retiredOrder.Count > 32) _retiredSessions.Remove(_retiredOrder.Dequeue());
                    }
                    _session = session;
                    _revision = 0;
                }
                // After disconnect only a current socket may restore a page.
                // A delayed durable row is history, even with a newer revision.
                if (_disconnected && screen.ConnectionId.Length == 0) return false;
                if (screen.ScreenRevision <= _revision) return false;
                _revision = screen.ScreenRevision;
                if (screen.ConnectionId.Length > 0)
                {
                    _connection = screen.ConnectionId;
                    _disconnected = false;
                }
                _current = screen;
                _pending = screen;
                return true;
            }
        }

        internal BridgeRuntimeScreenObservation? TakeLatest(IReadOnlyList<RuntimeProgressEntry> fileProgress)
        {
            lock (_gate)
            {
                var frames = fileProgress.Where(value => value.ScreenId.Length > 0)
                    .GroupBy(value => (value.ScreenId, value.ScreenRevision)).ToArray();
                if (_session.Length == 0 && frames.Length > 0)
                    RpgMakerScreenProtocol.TryGetSession(frames[^1].Key.ScreenId, out _session);
                foreach (var frame in frames)
                {
                    if (!RpgMakerScreenProtocol.TryGetSession(frame.Key.ScreenId, out var fileSession)
                        || fileSession != _session) continue;
                    var entries = frame.Where(value => value.Kind != "screen").Select(value =>
                        new BridgeRuntimeTextObservation("", value.Kind, value.Text, value.Context, value.Location,
                            value.Location, "", ConnectionId: _connection, SpeakerKey: value.SpeakerKey, SpeakerDisplay: value.SpeakerDisplay,
                            ScreenId: value.ScreenId, ScreenRevision: value.ScreenRevision)).ToArray();
                    Offer(new(frame.Key.ScreenId, frame.Key.ScreenRevision, entries, _connection));
                }
                var pending = _pending;
                _pending = null;
                return pending;
            }
        }

        internal bool IsLatest(string screenId, long revision)
        {
            lock (_gate) return RpgMakerScreenProtocol.TryGetSession(screenId, out var session)
                && _current is not null && session == _session && revision == _revision;
        }

        internal void Disconnect(string connection)
        {
            lock (_gate) if (_connection == connection)
            { _pending = null; _current = null; _connection = ""; _disconnected = true; }
        }
    }

    private sealed record RuntimeDirectProgressEntry(RuntimeProgressEntry Observation, long CaptureRevision);

    internal sealed record RuntimeResolvedProgressEntry(
        RuntimeProgressEntry Observation,
        CatalogSourceAnchor? Anchor,
        int Sequence);

    internal readonly record struct RuntimeFocusCursor(
        string? Source,
        int Ordinal,
        bool IsReachable);

    internal sealed record RuntimeFocusUpdate(
        CatalogSourceAnchor? Anchor,
        IReadOnlyList<RuntimeResolvedProgressEntry> CurrentScreen);

    internal sealed class RuntimeFocusSettler
    {
        private readonly TimeSpan _settleDelay;
        private RuntimeFocusUpdate? _pending;
        private DateTimeOffset _lastUpdatedAt;
        private bool _held;

        public RuntimeFocusSettler(TimeSpan settleDelay)
        {
            _settleDelay = settleDelay > TimeSpan.Zero
                ? settleDelay
                : TimeSpan.Zero;
        }

        public bool HasPending => _pending is not null;

        internal void DiscardPending() => _pending = null;

        internal void Hold(bool held, DateTimeOffset changedAt)
        {
            if (_held && !held && _pending is not null) _lastUpdatedAt = changedAt;
            _held = held;
        }

        public void Replace(RuntimeFocusUpdate update, DateTimeOffset observedAt)
        {
            ArgumentNullException.ThrowIfNull(update);
            if (_pending is not null && SameFocus(_pending, update))
            {
                // A bridge can report the same visible widget repeatedly.
                // Refresh the payload without postponing the quiet deadline.
                _pending = update;
                return;
            }

            _pending = update;
            _lastUpdatedAt = observedAt;
        }

        public TimeSpan TimeUntilSettled(DateTimeOffset now)
        {
            if (_held) return _settleDelay;
            if (_pending is null)
            {
                return TimeSpan.Zero;
            }

            var remaining = _settleDelay - (now - _lastUpdatedAt);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        public bool TryTakeSettled(
            DateTimeOffset now,
            out RuntimeFocusUpdate update)
        {
            if (_pending is null || TimeUntilSettled(now) > TimeSpan.Zero)
            {
                update = null!;
                return false;
            }

            update = _pending;
            _pending = null;
            return true;
        }

        internal static bool SameFocus(RuntimeFocusUpdate left, RuntimeFocusUpdate right)
        {
            var leftScreen = left.CurrentScreen;
            var rightScreen = right.CurrentScreen;
            if (leftScreen.Any(value => value.Observation.ScreenId.Length > 0)
                || rightScreen.Any(value => value.Observation.ScreenId.Length > 0))
            {
                // A validated RPG Maker atomic page owns its quiet deadline.
                // Legacy HUD deltas refresh the pending payload, but cannot
                // keep an unchanged new dialogue page unsettled indefinitely.
                leftScreen = leftScreen.Where(value => value.Observation.ScreenId.Length > 0).ToArray();
                rightScreen = rightScreen.Where(value => value.Observation.ScreenId.Length > 0).ToArray();
            }
            if (left.Anchor?.Ordinal != right.Anchor?.Ordinal
                || !string.Equals(
                    left.Anchor?.Batch.Source,
                    right.Anchor?.Batch.Source,
                    StringComparison.OrdinalIgnoreCase)
                || leftScreen.Count != rightScreen.Count)
            {
                return false;
            }

            for (var index = 0; index < leftScreen.Count; index++)
            {
                var leftObservation = leftScreen[index].Observation;
                var rightObservation = rightScreen[index].Observation;
                if (!string.Equals(leftObservation.Kind, rightObservation.Kind, StringComparison.Ordinal)
                    || !string.Equals(leftObservation.Text, rightObservation.Text, StringComparison.Ordinal)
                    || !string.Equals(leftObservation.Context, rightObservation.Context, StringComparison.Ordinal)
                    || !string.Equals(leftObservation.Location, rightObservation.Location, StringComparison.Ordinal)
                    || !string.Equals(leftObservation.ScreenId, rightObservation.ScreenId, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }

    internal sealed class RuntimeProgressBurstDetector(
        TimeSpan burstWindow,
        int resetThreshold)
    {
        private string? _source;
        private int _baselineOrdinal;
        private DateTimeOffset _burstStartedAt;
        private bool _initialized;

        public bool Observe(
            RuntimeFocusCursor? settledFocus,
            CatalogSourceAnchor? latestAnchor,
            DateTimeOffset observedAt)
        {
            if (settledFocus is null
                || !settledFocus.Value.IsReachable
                || latestAnchor is null
                || !string.Equals(
                    settledFocus.Value.Source,
                    latestAnchor.Batch.Source,
                    StringComparison.OrdinalIgnoreCase)
                || latestAnchor.Ordinal < settledFocus.Value.Ordinal)
            {
                return false;
            }

            if (!_initialized
                || !string.Equals(
                    _source,
                    latestAnchor.Batch.Source,
                    StringComparison.OrdinalIgnoreCase)
                || observedAt - _burstStartedAt > burstWindow)
            {
                _source = latestAnchor.Batch.Source;
                _baselineOrdinal = settledFocus.Value.Ordinal;
                _burstStartedAt = observedAt;
                _initialized = true;
            }

            return latestAnchor.Ordinal - _baselineOrdinal >= resetThreshold;
        }

        public void Reset(RuntimeFocusCursor? settledFocus, DateTimeOffset observedAt)
        {
            if (settledFocus is null || !settledFocus.Value.IsReachable)
            {
                Clear();
                return;
            }

            var reachable = settledFocus.Value;
            _source = reachable.Source;
            _baselineOrdinal = reachable.Ordinal;
            _burstStartedAt = observedAt;
            _initialized = true;
        }

        public void Clear()
        {
            _source = null;
            _baselineOrdinal = 0;
            _burstStartedAt = default;
            _initialized = false;
        }
    }

    internal sealed class RuntimeUntrustedProgressBurstDetector(
        TimeSpan burstWindow,
        int resetThreshold)
    {
        private string? _lastScreen;
        private DateTimeOffset _burstStartedAt;
        private int _distinctAdvances;
        private bool _initialized;

        public bool Observe(
            RuntimeFocusCursor? settledFocus,
            IReadOnlyList<RuntimeResolvedProgressEntry> currentScreen,
            DateTimeOffset observedAt)
        {
            if (settledFocus is null
                || settledFocus.Value.IsReachable
                || currentScreen.Count == 0)
            {
                Clear();
                return false;
            }

            var fingerprint = ScreenFingerprint(currentScreen);
            if (!_initialized || observedAt - _burstStartedAt > burstWindow)
            {
                _lastScreen = fingerprint;
                _burstStartedAt = observedAt;
                _distinctAdvances = 0;
                _initialized = true;
                return false;
            }

            if (string.Equals(_lastScreen, fingerprint, StringComparison.Ordinal))
            {
                return false;
            }

            _lastScreen = fingerprint;
            _distinctAdvances++;
            return _distinctAdvances >= resetThreshold;
        }

        public void Reset(
            RuntimeFocusCursor? settledFocus,
            IReadOnlyList<RuntimeResolvedProgressEntry> currentScreen,
            DateTimeOffset observedAt)
        {
            if (settledFocus is null
                || settledFocus.Value.IsReachable
                || currentScreen.Count == 0)
            {
                Clear();
                return;
            }

            _lastScreen = ScreenFingerprint(currentScreen);
            _burstStartedAt = observedAt;
            _distinctAdvances = 0;
            _initialized = true;
        }

        public void Clear()
        {
            _lastScreen = null;
            _burstStartedAt = default;
            _distinctAdvances = 0;
            _initialized = false;
        }

        private static string ScreenFingerprint(
            IReadOnlyList<RuntimeResolvedProgressEntry> currentScreen) => string.Join(
            '\u001d',
            currentScreen
                .Select(static value => RuntimeProgressIdentity(value.Observation))
                .OrderBy(static value => value, StringComparer.Ordinal));
    }

    internal sealed class RuntimeProgressTailState
    {
        internal bool Initialized { get; set; }
        internal long Offset { get; set; }
        internal byte[] Carry { get; set; } = [];
        internal byte[] TailAnchor { get; set; } = [];
        internal bool DiscardingOversizedLine { get; set; }

        internal void Reset()
        {
            Initialized = false;
            Offset = 0;
            Carry = [];
            TailAnchor = [];
            DiscardingOversizedLine = false;
        }
    }

    internal sealed class RuntimeForegroundPlan(
        CatalogSourceBatch batch,
        long generation,
        int startOrdinal)
    {
        private readonly SortedSet<int> _bufferedPositions = [];

        public CatalogSourceBatch Batch { get; } = batch;
        public int StartOrdinal { get; } = startOrdinal;
        public long Generation { get; } = generation;
        public int NextWindowOrdinal { get; set; } = startOrdinal;
        public int CurrentWindowStartOrdinal { get; set; } = startOrdinal;
        public bool HasScheduledWindow { get; set; }
        public bool Completed { get; set; }
        public int EndOrdinalExclusive { get; private set; } = CatalogSourceBatchIndex.GetPredictionScopeEnd(batch, startOrdinal);
        public bool HasReadControlBoundary { get; private set; }
        public int BufferedTextCount => _bufferedPositions.Count;

        public void TrackBufferedPosition(int ordinal) => _bufferedPositions.Add(ordinal);
        public void ReleaseBufferedPositions(Predicate<int> isFinal) => _bufferedPositions.RemoveWhere(isFinal);
        public void ApplyControlBoundary(int end)
        {
            EndOrdinalExclusive = Math.Min(EndOrdinalExclusive, Math.Max(StartOrdinal, end));
            HasReadControlBoundary = true;
            if (NextWindowOrdinal >= EndOrdinalExclusive) Completed = true;
        }

        public void AdvancePlaybackHead(int ordinal)
        {
            _bufferedPositions.RemoveWhere(position => position < ordinal);
            NextWindowOrdinal = Math.Max(NextWindowOrdinal, ordinal);
        }
    }

    private readonly record struct RuntimeTelemetryFileStamp(long WriteTicks, long Length);

    private TranslationTimelineFields RuntimeCandidateTimelineFields(
        RuntimeMissCandidate candidate,
        string outcome) => new(
        TextId: _coordinator.TextId(
            candidate.Kind,
            candidate.SourceText,
            candidate.Context),
        Text: candidate.SourceText,
        Kind: candidate.Kind,
        Context: candidate.Context,
        Source: candidate.Source,
        Node: candidate.Node,
        Priority: candidate.Priority == RuntimeMissWorkPriority.Immediate
            ? TranslationCoordinator.RequestPriority.Live.ToString()
            : TranslationCoordinator.RequestPriority.Lookahead.ToString(),
        FocusGeneration: candidate.Generation,
        Ordinal: candidate.Ordinal >= 0 ? candidate.Ordinal : null,
        Outcome: outcome);

    private void BridgeRuntimeTextObserved(BridgeRuntimeTextObservation observation)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_playbackState.AcceptsConnection(observation.ConnectionId))
        {
            return;
        }
        if (!AcceptsNativeLanguage(observation.LanguageSessionId, observation.LanguageRevision)
            || DiagnosticTextPolicy.IsRenPyParseReport(observation.Text)) return;

        _coordinator.SignalPlaybackActivity();
        _coordinator.ObserveGameContext(observation);
        Volatile.Write(ref _runtimePlaybackHeadObserved, 1);
        var entry = new RuntimeProgressEntry(
            observation.Kind,
            TextIdentity.Canonicalize(observation.Text),
            TextIdentity.Canonicalize(observation.Context),
            TextIdentity.Canonicalize(observation.Location),
            LanguageSessionId: observation.LanguageSessionId, LanguageRevision: observation.LanguageRevision);
        if (entry.Text.Length == 0)
        {
            return;
        }

        var captureRevision = _routePredictions.ObservePendingAnchor(observation, DateTimeOffset.UtcNow);
        _directRuntimeProgress.Enqueue(new(entry, captureRevision));
        Interlocked.Increment(ref _directRuntimeProgressCount);
        while (Volatile.Read(ref _directRuntimeProgressCount) > MaximumDirectRuntimeProgressEntries
               && _directRuntimeProgress.TryDequeue(out var discarded))
        {
            Interlocked.Decrement(ref _directRuntimeProgressCount);
            _routePredictions.CompleteCapture(discarded.CaptureRevision);
        }
        _progressSignal.Notify();

        _timeline.Record(
            "progress_observed",
            new TranslationTimelineFields(
                TextId: _coordinator.TextId(entry.Kind, entry.Text, entry.Context),
                Text: entry.Text,
                Kind: entry.Kind,
                Context: entry.Context,
                Source: observation.BranchPath,
                Node: observation.NodeId,
                Location: entry.Location,
                Priority: TranslationCoordinator.RequestPriority.Live.ToString(),
                Outcome: "bridge_direct",
                BridgeMessageId: observation.MessageId));
    }

    private void BridgeRuntimeScreenObserved(BridgeRuntimeScreenObservation screen)
    {
        if (Volatile.Read(ref _disposed) != 0
            || _game.Engine is not (GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
            || !_playbackState.AcceptsConnection(screen.ConnectionId) || !_rpgMakerScreens.Offer(screen)) return;
        _coordinator.SignalPlaybackActivity();
        Volatile.Write(ref _runtimePlaybackHeadObserved, 1);
        _progressSignal.Notify();
    }

    private BridgeRuntimeScreenObservation EnrichRpgMakerScreenContext(BridgeRuntimeScreenObservation screen)
    {
        if (_catalogSourceBatchIndex is null || screen.Entries.Count == 0) return screen;
        return screen with
        {
            Entries = screen.Entries.Select(row =>
            {
                if (!_catalogSourceBatchIndex.TryResolveAnchor(row.Kind, row.Text, row.Location, out var anchor)
                    || !anchor.SourceResolvedFromLocation) return row;
                var positioned = anchor.Ordinal >= 0 && anchor.Ordinal < anchor.Batch.PositionedEntries.Count
                    ? anchor.Batch.PositionedEntries[anchor.Ordinal] : null;
                if (positioned is null || positioned.Ordinal != anchor.Ordinal || positioned.Entry.Node.Length == 0
                    || positioned.Entry.Kind != row.Kind
                    || !TextIdentity.Canonicalize(positioned.Entry.Text).Equals(TextIdentity.Canonicalize(row.Text), StringComparison.Ordinal))
                    return row;
                // Context-only alias for a catalog request promoted to Live.
                // Preserve raw location and all progress/cache identities.
                return row with { NodeId = positioned.Entry.Node, BranchPath = anchor.Batch.Source };
            }).ToArray(),
        };
    }

    private void BridgeRoutePredictionObserved(BridgeRoutePrediction prediction)
    {
        if (Volatile.Read(ref _disposed) == 0 && _playbackState.AcceptsConnection(prediction.Anchor.ConnectionId)
            && AcceptsNativeLanguage(prediction.Anchor.LanguageSessionId, prediction.Anchor.LanguageRevision)
            && (prediction.Page == 0 || !_playbackState.Snapshot.IsSkipping)
            && _routePredictions.Offer(prediction))
        {
            _coordinator.ObserveGameContext(prediction);
            _progressSignal.Notify();
        }
    }

    private void BridgePlaybackStateObserved(BridgePlaybackState state)
    {
        if (Volatile.Read(ref _disposed) == 0 && _playbackState.Observe(state, DateTimeOffset.UtcNow))
        {
            if (state.IsSkipping && !state.WaitingInput)
            {
                _coordinator.ClearPlaybackHistory();
                if (_coordinator.HasStoryChapters) HoldProjectCatalogForUnresolved([], forceClear: true);
            }
            _progressSignal.Notify();
        }
    }

    private void BridgeConnectionStateObserved(BridgeConnectionState state)
    {
        if (Volatile.Read(ref _disposed) == 0 && _playbackState.ObserveConnection(state, DateTimeOffset.UtcNow))
        {
            _routePredictions.CancelPendingCapture();
            if (!state.Connected) _rpgMakerScreens.Disconnect(state.ConnectionId);
            Volatile.Write(ref _nativeLanguagePaused, 0);
            _progressSignal.Notify();
        }
    }

    private void BridgeNativeLanguageStateObserved(BridgeNativeLanguageState state)
    {
        lock (_nativeLanguageStateGate) ApplyNativeLanguageState(state);
    }

    private void ApplyNativeLanguageState(BridgeNativeLanguageState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_playbackState.AcceptsConnection(state.ConnectionId)) return;
        var previous = Volatile.Read(ref _nativeLanguageState);
        var changed = state.Version == 2 && (previous is not { Version: 2 }
            || previous.LanguageSessionId != state.LanguageSessionId || previous.LanguageRevision != state.LanguageRevision
            || previous.ConnectionId != state.ConnectionId) || !state.Active;
        if (changed) Volatile.Write(ref _nativeLanguageTransitioning, 1);
        void PublishNativeContext()
        {
            Volatile.Write(ref _nativeLanguageState, state);
            Volatile.Write(ref _nativeLanguagePaused, state.Active ? 0 : 1);
            var hint = state.Version == 2
                ? NativeTextPolicy.NativeLanguageHint(state.Language, state.ExpectedLanguage, _settings.TargetLanguage) : "";
            if (state.Version==2 && state.Language.Length==0 && _settings.SourceLanguage=="auto"
                && _launchLanguagePlan?.Selection is {Source:"ja", SourceName:null}) hint="ja";
            _coordinator.SetNativeSourceLanguageHint(hint,state.Version == 2 ? state.Language : null);
        }
        if (!changed) PublishNativeContext();
        if (changed)
        {
            try
            {
            var obsoleteCatalogAdmission = Volatile.Read(ref _catalogRunCancellation);
            // Claim publication and producer admission before taking unrelated
            // locks or invoking any cancellation callback.
            _coordinator.AdvanceFocusGeneration(_coordinator.CurrentFocusGeneration + 1,
                discardObsoleteResults: true, invalidateBackground: true, cancelAdmission: obsoleteCatalogAdmission,
                publishFocusContext: PublishNativeContext);
            lock (_gameProcessGate)
            {
                _projectCatalogAnchor = null;
                _projectCatalogGeneration = -1;
                _projectCatalogCompletedFrontier = 0;
                _projectCatalogHoldForUnresolved = true;
                _projectUnresolvedText = "";
            }
            _routePredictions.ResetLanguage();
            while (_directRuntimeProgress.TryDequeue(out var stale))
            {
                Interlocked.Decrement(ref _directRuntimeProgressCount);
                _routePredictions.CompleteCapture(stale.CaptureRevision);
            }
            _coordinator.FollowChapter(-1);
            _coordinator.ResetLanguageContext();
            Interlocked.Increment(ref _nativeLanguageChangeRevision);
            lock (_gameProcessGate)
                if (OfflineTranslationEnabled && _backgroundWorkStarted != 0) ScheduleCatalogPretranslation();
            _progressSignal.Notify();
            }
            finally { Volatile.Write(ref _nativeLanguageTransitioning, 0); }
        }
        _timeline.Record("native_language_state", new TranslationTimelineFields(
            Source: state.Language.Length == 0 ? "default" : state.Language,
            Context: state.ExpectedLanguage, Outcome: state.Active ? "active" : "legacy_bridge_paused",
            Detail: state.LanguageSessionId, Counts: new Dictionary<string, long> { ["languageRevision"] = state.LanguageRevision }));
        ForwardDebug($"游戏语言：{(state.Language.Length == 0 ? "原语言" : state.Language)}；翻译目标：{state.ExpectedLanguage}；捕获：{(state.Active ? "已启用" : "已暂停")}。");
        ForwardStatus(state.Active ? "游戏语言已同步，继续按翻译器设置捕获并翻译文本。"
            : "游戏文字桥需要更新。请保存进度后正常退出游戏，再开始翻译。");
    }

    private bool AcceptsNativeLanguage(string session, long revision)
    {
        var state = Volatile.Read(ref _nativeLanguageState);
        return state is not { Version: 2 } ? session.Length == 0 && revision == 0
            : state.LanguageSessionId == session && state.LanguageRevision == revision;
    }

    private bool NativeMonitorLanguageChanged(long revision) => _game.Engine == GameEngineKind.RenPy
        && (revision != Volatile.Read(ref _nativeLanguageChangeRevision) || Volatile.Read(ref _nativeLanguageTransitioning) != 0);

    private void RequeueCurrentNativeProgress(IReadOnlyList<RuntimeProgressEntry> progress)
    {
        // A language switch may arrive between the monitor's epoch snapshot and
        // socket drain. Preserve valid new rows for the new plan's next poll.
        foreach (var entry in progress.Where(AcceptsNativeProgress))
        {
            _directRuntimeProgress.Enqueue(new(entry, 0));
            Interlocked.Increment(ref _directRuntimeProgressCount);
        }
        while (Volatile.Read(ref _directRuntimeProgressCount) > MaximumDirectRuntimeProgressEntries
            && _directRuntimeProgress.TryDequeue(out var discarded))
        {
            Interlocked.Decrement(ref _directRuntimeProgressCount);
            _routePredictions.CompleteCapture(discarded.CaptureRevision);
        }
        _progressSignal.Notify();
    }

    private void ConfigureCatalogNativeLanguageScope()
    {
        if (_game.Engine != GameEngineKind.RenPy || _launchLanguagePlan?.RuntimeOnly == true) return;
        var language = _launchLanguagePlan?.Layer?.LanguageName ?? "";
        var hint = _settings.SourceLanguage=="auto" && _launchLanguagePlan?.Selection?.Source=="ja"
            ? "ja" : NativeTextPolicy.NativeLanguageHint(language, "configured_target", _settings.TargetLanguage);
        _coordinator.SetNativeSourceLanguageHint(hint, language);
    }
    private bool AcceptsNativeProgress(RuntimeProgressEntry entry)
    {
        if (_game.Engine != GameEngineKind.RenPy) return true;
        var state = Volatile.Read(ref _nativeLanguageState);
        return AcceptsNativeLanguage(entry.LanguageSessionId, entry.LanguageRevision) && (state is not { Version: 2 }
            || RenPyNativeLanguageContext.TryRead(entry.Context, out var language, out _) && language == state.Language);
    }

    private bool CanUseNativeLanguageCatalog()
    {
        var state = Volatile.Read(ref _nativeLanguageState);
        return _game.Engine != GameEngineKind.RenPy || state is not { Version: 2 }
            || state.Language == state.ExpectedLanguage
            || state.Language == (_launchLanguagePlan?.RuntimeSourceLanguage ?? "");
    }

    private bool IsExpectedNativeLanguageTarget(string expected)
    {
        if (expected == _settings.TargetLanguage || expected == _cache.NativeStore?.LanguageName
            || expected == _launchLanguagePlan?.Selection?.TargetName
            || _launchLanguagePlan is { RuntimeOnly: true } runtime && expected == runtime.RuntimeSourceLanguage) return true;
        var aliases = RenPySourceLanguageLayer.LanguageAliases(_settings.TargetLanguage);
        var chineseTarget = _settings.TargetLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        return _launchLanguagePlan?.Languages.Any(language => !language.Managed && language.Name == expected
            && aliases.Contains(language.Name) && (language.CompiledFiles > 0
                || (chineseTarget ? language.ChineseSourceFiles > 0 : language.SourceFiles > 0))) == true;
    }

    private void DrainDirectRuntimeProgress(ICollection<RuntimeProgressEntry> destination)
    {
        while (_directRuntimeProgress.TryDequeue(out var observation))
        {
            Interlocked.Decrement(ref _directRuntimeProgressCount);
            _routePredictions.CompleteCapture(observation.CaptureRevision);
            if (AcceptsNativeProgress(observation.Observation)) destination.Add(observation.Observation);
        }
    }

    internal static IReadOnlyList<RuntimeProgressEntry> DistinctRuntimeProgress(
        IEnumerable<RuntimeProgressEntry> progress) => progress
        .DistinctBy(RuntimeProgressIdentity)
        .ToArray();

    internal static IReadOnlyList<RuntimeProgressEntry> SelectDirectRuntimeFallbacks(
        IReadOnlyList<RuntimeProgressEntry> fileProgress,
        IReadOnlyList<RuntimeProgressEntry> directProgress)
    {
        var durableKeys = fileProgress
            .Select(RuntimeProgressIdentity)
            .ToHashSet(StringComparer.Ordinal);
        return directProgress
            .Where(observation => !durableKeys.Contains(RuntimeProgressIdentity(observation)))
            .DistinctBy(RuntimeProgressIdentity)
            .ToArray();
    }

    internal static IReadOnlyList<RuntimeResolvedProgressEntry> MergeCurrentScreenProgress(
        IReadOnlyList<RuntimeResolvedProgressEntry> authoritativeProgress,
        IReadOnlyList<RuntimeResolvedProgressEntry> directFallbackProgress)
    {
        if (authoritativeProgress.Concat(directFallbackProgress).Any(value => value.Observation.ScreenId.Length > 0))
            return SelectCurrentScreenProgress(authoritativeProgress.Concat(directFallbackProgress).ToArray())
                .DistinctBy(static resolved => RuntimeProgressIdentity(resolved.Observation)).ToArray();
        return SelectCurrentScreenProgress(authoritativeProgress)
            .Concat(SelectCurrentScreenProgress(directFallbackProgress))
            .DistinctBy(static resolved => RuntimeProgressIdentity(resolved.Observation))
            .ToArray();
    }

    private static string RuntimeProgressIdentity(RuntimeProgressEntry observation) =>
        string.Join(
            '\u001e',
            observation.Kind,
            observation.Text,
            observation.Context,
            observation.Location,
            observation.ScreenId,
            observation.ScreenRevision,
            observation.LanguageSessionId,
            observation.LanguageRevision);

    internal static IReadOnlyList<RuntimeProgressEntry> SelectAuthoritativeRuntimeProgress(
        IReadOnlyList<RuntimeProgressEntry> fileProgress,
        IReadOnlyList<RuntimeProgressEntry> directProgress) =>
        // Ren'Py writes the durable progress row before emitting its matching
        // socket capture. If both exist in one poll, the file batch is the
        // ordered source of truth; a delayed direct fallback must not make the
        // playback head jump backward. A newer direct event discarded here is
        // present in the file and will be consumed on the next short poll.
        fileProgress.Count > 0 ? fileProgress : directProgress;

    private void GameProcessExited(object? sender, EventArgs eventArgs)
    {
        if (sender is not Process exitedProcess)
        {
            return;
        }

        bool waitingForRenPyHandoff;
        bool resumeOffline = false;
        lock (_gameProcessGate)
        {
            if (Volatile.Read(ref _disposed) != 0
                || !ReferenceEquals(_gameProcess, exitedProcess))
            {
                return;
            }

            exitedProcess.Exited -= GameProcessExited;
            _gameProcess = null;
            waitingForRenPyHandoff = _game.Engine == GameEngineKind.RenPy
                                     && !_bridgeProcessIdentified && Volatile.Read(ref _liveAttachmentRequested) != 0;
            _bridgeProcessIdentified = false;
            if (!waitingForRenPyHandoff)
            {
                resumeOffline = OfflineTranslationEnabled;
                if (resumeOffline) _liveDetachCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _liveAttached, 0);
                Volatile.Write(ref _liveAttachmentRequested, 0);
                Volatile.Write(ref _terminalGameExited, resumeOffline ? 0 : 1);
                _timeline.Record(
                    "game_exited",
                    new TranslationTimelineFields(
                        Source: _game.ExecutablePath,
                        Outcome: OfflineTranslationEnabled ? "offline_continues" : "terminal"));
                try
                {
                    RuntimeSessionStore.Delete(_dataDirectory);
                }
                catch
                {
                }
            }
        }
        exitedProcess.Dispose();

        if (waitingForRenPyHandoff)
        {
            ForwardStatus("Ren'Py 启动器已完成交接，正在等待实际游戏进程连接。");
            return;
        }

        _dlss5Startup.Stop();
        if (resumeOffline) ResumeOfflineAfterDetach();
        GameExited?.Invoke(this);
    }

    private void ResumeOfflineAfterDetach()
    {
        TaskCompletionSource? detach;
        lock (_gameProcessGate) detach = _liveDetachCompletion;
        try
        {
        Interlocked.Increment(ref _dlss5AttachmentRevision);
        ConfigureCatalogNativeLanguageScope();
        _coordinator.ClearPlaybackHistory();
        _dlss5Startup.Stop();
        _dlss5Display.Stop();
        _coordinator.FollowChapter(-1);
        _coordinator.AdvanceFocusGeneration(_coordinator.CurrentFocusGeneration + 1);
        _routePredictions.CancelContinuation();
        Interlocked.Increment(ref _liveDetachRevision);
        lock (_gameProcessGate)
        {
            if (_dlss5Session is { } renderer)
            {
                _dlss5Session = null;
                var previousCleanup = _dlss5DetachCleanup;
                _dlss5DetachCleanup = Task.Run(async () =>
                {
                    await previousCleanup.ConfigureAwait(false);
                    await renderer.DisposeAsync().ConfigureAwait(false);
                });
            }
            _projectCatalogAnchor = null;
            _projectCatalogGeneration = -1;
            _projectCatalogHoldForUnresolved = false;
            _projectUnresolvedText = "";
            if (_wholeProjectQueued && OfflineProgressSnapshot.IsFinished) return;
            _catalogRunCancellation?.Cancel();
            _coordinator.ResetProjectBackground();
            if (OfflineTranslationEnabled && _backgroundWorkStarted != 0 && Volatile.Read(ref _disposed) == 0)
                ScheduleCatalogPretranslation();
        }
        }
        finally { detach?.TrySetResult(); }
    }

    private bool IsSelectedGameProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited && process.MainModule?.FileName is { } executable
                && RuntimeSessionStore.IsRuntimeExecutable(ProcessIdentity.ExecutablePath, executable);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private void BridgeReportedProcess(int processId)
    {
        if (Volatile.Read(ref _liveAttachmentRequested) == 0) return;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                process.Dispose();
                return;
            }

            var runningExecutable = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(runningExecutable)
                || !RuntimeSessionStore.IsRuntimeExecutable(
                    ProcessIdentity.ExecutablePath,
                    runningExecutable))
            {
                process.Dispose();
                ForwardDebug($"桥报告的进程 {processId} 不属于当前所选游戏，已忽略。");
                return;
            }

            var adopted = AttachGameProcess(process, bridgeIdentified: true);
            process = null;
            if (adopted)
            {
                ForwardStatus("已识别并接管实际游戏进程，翻译会话继续运行。");
            }
        }
        catch (Exception exception)
        {
            process?.Dispose();
            ForwardDebug($"无法接管桥报告的游戏进程 {processId}：{exception.Message}");
        }
    }

    private bool AttachGameProcess(Process process, bool bridgeIdentified)
    {
        var processId = process.Id;
        Process? replaced = null;
        var adopted = false;
        lock (_gameProcessGate)
        {
            if (Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _terminalGameExited) != 0)
            {
                process.Dispose();
                return false;
            }

            // A very fast bridge can identify the real Ren'Py child before
            // Process.Start returns the short-lived launcher handle. Never
            // replace the verified child with that unverified launcher.
            if (!bridgeIdentified
                && _bridgeProcessIdentified
                && _gameProcess is not null)
            {
                process.Dispose();
                return false;
            }

            if (_gameProcess is not null && _gameProcess.Id == processId)
            {
                _bridgeProcessIdentified |= bridgeIdentified;
                if (!ReferenceEquals(_gameProcess, process))
                {
                    process.Dispose();
                }
            }
            else
            {
                replaced = _gameProcess;
                if (replaced is not null)
                {
                    replaced.Exited -= GameProcessExited;
                }

                _gameProcess = process;
                _dlss5Startup.SetGameProcessId(processId);
                _bridgeProcessIdentified = bridgeIdentified;
                process.Exited += GameProcessExited;
                adopted = true;
            }

            RuntimeSessionStore.Save(
                _dataDirectory,
                RuntimeSessionStore.Create(ProcessIdentity.ExecutablePath, processId, _bridgePort,
                    _settings.SourceLanguage, _settings.TargetLanguage, null,
                    _game.Engine == GameEngineKind.Godot ? GodotGameAdapter.BridgeRevision : null,
                    _game.Engine == GameEngineKind.UnityIl2Cpp ? ModeLifeGameAdapter.BridgeRevision : null));
            _timeline.Record(
                "game_attached",
                new TranslationTimelineFields(
                    Source: _game.ExecutablePath,
                    Outcome: bridgeIdentified ? "bridge_identified" : "launcher_process",
                    Counts: new Dictionary<string, long>(StringComparer.Ordinal)
                    {
                        ["processId"] = processId,
                        ["bridgePort"] = _bridgePort,
                    }));
            if (adopted)
            {
                process.EnableRaisingEvents = true;
            }
        }

        replaced?.Dispose();

        return adopted;
    }

    internal bool CanReadRpgTitle =>
        _game.Engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz
        && SessionMode == TranslationSessionMode.LiveAttached && Volatile.Read(ref _disposed) == 0 && !HasTerminalGameExited;

    internal (int ProcessId, string Title)? ReadAttachedRpgTitle()
    {
        // Different RPG Maker games routinely share Game.exe. Never search by
        // executable name, active window or title across processes.
        lock (_gameProcessGate)
        {
            if (_gameProcess == null || !CanReadRpgTitle) return null;
            try
            {
                _gameProcess.Refresh();
                if (!_gameProcess.HasExited && GameProjectTitle.FromWindow(_gameProcess.MainWindowTitle) is { } title)
                    return (_gameProcess.Id, title);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                or NotSupportedException) { }
            return null;
        }
    }

    internal nint TryGetDlss5GameWindowHandle()
    {
        lock (_gameProcessGate)
        {
            if (_gameProcess is null || Volatile.Read(ref _disposed) != 0 || HasTerminalGameExited) return 0;
            try
            {
                _gameProcess.Refresh();
                return _gameProcess.HasExited ? 0 : _gameProcess.MainWindowHandle;
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return 0;
            }
        }
    }

    internal bool ToggleDlss5Display()
    {
        var session = _dlss5Session;
        return IsDlss5DisplayControlAvailable && session is not null && _dlss5Display.Toggle(session.SetDisplayPaused);
    }

    internal void RecordDlss5Notification(string detail)
    {
        var bounded = detail.Length > 2048 ? detail[..2048] : detail;
        _dlss5Session?.RecordNotification(bounded);
        ForwardDebug("DLSS5 通知：" + bounded);
    }

    private void HandleDlss5Signal(Dlss5SessionSignal signal)
    {
        if (Volatile.Read(ref _disposed) != 0 || HasTerminalGameExited) return;
        if (signal.Kind == Dlss5SessionSignalKind.Presented) _dlss5Startup.Succeed(signal.GameNotificationsAvailable);
        else if (signal.Kind == Dlss5SessionSignalKind.Failed)
        {
            // The socket can close before Process.Exited is delivered during an
            // ordinary game exit. Give that terminal event time to suppress a toast.
            if (signal.ReasonCode is "bridge_disconnected" or "helper_exited")
                _ = _dlss5Startup.FailAfterExitGraceAsync(signal.ReasonCode, Task.Delay(750), Dlss5GameEnded);
            else _dlss5Startup.Fail(signal.ReasonCode, signal.GameNotificationsAvailable);
        }
    }

    private bool Dlss5GameEnded()
    {
        if (Volatile.Read(ref _disposed) != 0 || HasTerminalGameExited) return true;
        lock (_gameProcessGate)
        {
            try
            {
                return _bridgeProcessIdentified && (_gameProcess is null || _gameProcess.HasExited);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
        }
    }

    private void ForwardStatus(string status)
    {
        var publish = false;
        lock (_debugLogGate)
        {
            if (_debugLogDisposed == 0)
            {
                _debugLog.WriteLine($"状态：{status}");
                publish = Volatile.Read(ref _disposed) == 0;
            }
        }
        if (publish)
        {
            StatusChanged?.Invoke(status);
        }
    }

    private void ForwardDebug(string message)
    {
        var publish = false;
        lock (_debugLogGate)
        {
            if (_debugLogDisposed == 0)
            {
                _debugLog.WriteLine(message);
                publish = Volatile.Read(ref _disposed) == 0;
            }
        }
        if (publish)
        {
            DebugMessage?.Invoke(message);
        }
    }
}

internal sealed class KeyedInFlightRequests<TState>
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public int Count => _entries.Count;

    public IEnumerable<Entry> Entries => _entries.Values;

    public IEnumerable<Entry> Completed => _entries.Values.Where(entry => entry.Task.IsCompleted);

    public IEnumerable<Task<bool>> DistinctTasks => _entries.Values
        .Select(entry => entry.Task)
        .Distinct();

    public void Add(string key, TState state, Task<bool> task)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(task);
        _entries.Add(key, new Entry(key, state, task));
    }

    public bool Remove(string key, out Entry entry) => _entries.Remove(key, out entry);

    internal readonly record struct Entry(string Key, TState State, Task<bool> Task);
}
