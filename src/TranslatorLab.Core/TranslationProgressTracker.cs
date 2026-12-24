namespace TranslatorLab.App;

/// <summary>Counts actual cache identities discovered in this run, not every line in the game.</summary>
internal sealed record TranslationProgressSnapshot(
    long TotalKnownLines = 0,
    long TranslatedLines = 0,
    long SessionNewlyTranslatedLines = 0,
    double SessionElapsedSeconds = 0,
    double AverageLinesPerSecond = 0,
    bool IsCatalogInitialized = false,
    long RefinedLines = 0,
    long SessionNewlyRefinedLines = 0,
    double AverageRefinementLinesPerSecond = 0,
    bool RefinementAvailable = false)
{
    public double CompletionPercent => TotalKnownLines > 0 ? 100d * TranslatedLines / TotalKnownLines : 0;
    public double RefinementPercent => TotalKnownLines > 0 ? 100d * RefinedLines / TotalKnownLines : 0;
}

/// <summary>
/// One atomic cache baseline at construction, then incremental discovery/publication updates.
/// Snapshot is constant time and contains no source text, translations, paths or credentials.
/// </summary>
internal sealed partial class TranslationProgressTracker : IDisposable
{
    private sealed partial class Entry
    {
        public bool Known;
        public bool Displayable;
        public bool Refined;
        public bool Curated;
        public bool NewlyTranslated;
        public bool NewlyRefined;
        public long MutationVersion;
    }

    private readonly object _gate = new();
    private readonly TranslationCache _cache;
    private readonly string _sourceLanguage;
    private readonly string _targetLanguage;
    private readonly TimeProvider _timeProvider;
    private readonly long _startedAt;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly CacheTranslationObservation _observation;
    private long? _stoppedAt;
    private long _total;
    private long _translated;
    private long _refined;
    private long _newlyTranslated;
    private long _newlyRefined;
    private bool _initialized;
    private bool _disposed;

    internal TranslationProgressTracker(TranslationCache cache, string sourceLanguage, string targetLanguage,
        TimeProvider? timeProvider = null, TranslationResultQuality requiredQuality = TranslationResultQuality.MachineDraft)
    {
        _cache = cache;
        _sourceLanguage = sourceLanguage;
        _targetLanguage = targetLanguage;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _requiresRefined = requiredQuality >= TranslationResultQuality.CodexFinal;
        _startedAt = _timeProvider.GetTimestamp();
        // Publication may start immediately after cache registration. Hold this gate until
        // its atomic baseline has been assigned; callbacks never acquire a cache lock.
        lock (_gate)
            _observation = cache.SubscribeDisplayableTranslations(sourceLanguage, targetLanguage, OnPublication);
    }

    internal TranslationProgressSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                var elapsed = Math.Max(0, _timeProvider.GetElapsedTime(_startedAt,
                    _stoppedAt ?? _timeProvider.GetTimestamp()).TotalSeconds);
                return new(_total, _translated, _newlyTranslated, elapsed,
                    elapsed > 0 ? _newlyTranslated / elapsed : 0, _initialized,
                    _refined, _newlyRefined, elapsed > 0 ? _newlyRefined / elapsed : 0);
            }
        }
    }

    internal void Observe(string kind, string context, string text)
    {
        text = TextIdentity.Canonicalize(text ?? string.Empty);
        if (text.Length == 0) return;
        var key = TranslationCache.Key(_sourceLanguage, _targetLanguage, kind, context, text);
        lock (_gate)
        {
            if (_disposed || _entries.TryGetValue(key, out var known) && known.Known) return;
        }
        // Shared UI is deliberately absent from baseline Entries. Only actual discovered UI
        // labels count, and preinstalled terminology is never session translation throughput.
        var curated = kind == "ui" && _cache.TryGetEntry(_sourceLanguage, _targetLanguage,
            kind, context, text, out var cached) && cached.Quality == TranslationResultQuality.Curated;
        lock (_gate)
        {
            if (_disposed) return;
            var entry = GetOrAdd(key);
            if (entry.Known) return;
            entry.Known = true;
            if (curated)
            {
                entry.Curated = true;
                entry.Displayable = entry.Refined = true;
                entry.NewlyTranslated = entry.NewlyRefined = false;
            }
            RegisterRow(entry, kind, context, curated);
            _total++;
            if (entry.Displayable) _translated++;
            if (entry.Refined) _refined++;
            if (entry.NewlyTranslated) _newlyTranslated++;
            if (entry.NewlyRefined) _newlyRefined++;
        }
    }

    internal void MarkCatalogInitialized()
    {
        lock (_gate)
            if (!_disposed) _initialized = true;
    }

    private Entry GetOrAdd(string key)
    {
        if (_entries.TryGetValue(key, out var entry)) return entry;
        entry = new Entry
        {
            Displayable = _observation.InitiallyDisplayableKeys.Contains(key),
            Refined = _observation.InitiallyRefinedKeys.Contains(key),
            MutationVersion = _observation.MutationVersion,
        };
        _entries.Add(key, entry);
        return entry;
    }

    private void OnPublication(CacheTranslationPublication publication)
    {
        lock (_gate)
        {
            if (_disposed || publication.MutationVersion <= _observation.MutationVersion) return;
            var entry = GetOrAdd(publication.Key);
            if (publication.MutationVersion <= entry.MutationVersion) return;
            entry.MutationVersion = publication.MutationVersion;
            if (entry.Curated) return;
            if (entry.Known)
            {
                if (entry.Displayable) _translated--;
                if (entry.Refined) _refined--;
            }
            entry.Displayable = publication.IsDisplayable;
            entry.Refined = publication.IsDisplayable && publication.Quality >= TranslationResultQuality.CodexFinal;
            UpdateGroupRow(entry);
            if (entry.Displayable && !entry.NewlyTranslated && !_observation.InitiallyDisplayableKeys.Contains(publication.Key))
            {
                entry.NewlyTranslated = true;
                if (entry.Known) _newlyTranslated++;
            }
            if (entry.Refined && !entry.NewlyRefined && !_observation.InitiallyRefinedKeys.Contains(publication.Key))
            {
                entry.NewlyRefined = true;
                if (entry.Known) _newlyRefined++;
            }
            if (entry.Known)
            {
                if (entry.Displayable) _translated++;
                if (entry.Refined) _refined++;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stoppedAt = _timeProvider.GetTimestamp();
        }
        _observation.Dispose();
    }
}
