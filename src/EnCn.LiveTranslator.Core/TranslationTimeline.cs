using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace EnCn.LiveTranslator.App;

internal sealed record TranslationTimelineFields(
    string? TraceId = null,
    string? TextId = null,
    string? Text = null,
    string? Translation = null,
    string? Kind = null,
    string? Context = null,
    string? Source = null,
    string? Node = null,
    string? Location = null,
    string? Priority = null,
    long? FocusGeneration = null,
    int? Ordinal = null,
    long? BatchNumber = null,
    int? Lane = null,
    string? Provider = null,
    TranslationResultQuality? Quality = null,
    long? CacheRevision = null,
    long? DurationMs = null,
    long? QueueWaitMs = null,
    string? Outcome = null,
    string? Detail = null,
    IReadOnlyDictionary<string, long>? Counts = null,
    string? RelatedTraceId = null,
    string? BridgeMessageId = null);

/// <summary>
/// Writes a best-effort, session-scoped JSONL timeline for translation events.
/// Record only snapshots and enqueues data; a single background writer owns all
/// file access so telemetry can never perform storage I/O on a translation or
/// bridge thread.
/// </summary>
internal sealed class TranslationTimeline : IDisposable
{
    internal const int CurrentSchemaVersion = 1;
    internal const long DefaultMaximumFileBytes = 4L * 1024 * 1024;
    internal const int DefaultQueueCapacity = 2_048;
    internal const int MaximumQueuedCharacters = 4 * 1024 * 1024;
    internal const int MaximumEventCharacters = 128 * 1024;
    internal const int DefaultMaximumEntries = 300;
    internal static readonly TimeSpan DefaultCleanupInterval = Timeout.InfiniteTimeSpan;

    private const int DefaultFlushBatchSize = 64;
    private const int ProgressCapacityPercent = 75;
    private const int MaximumRetryExponent = 5;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan FlushWaitTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _enqueueGate = new();
    private readonly object _stateGate = new();
    private readonly bool _pathUsable;
    private readonly long _maximumFileBytes;
    private readonly TimeSpan _cleanupInterval;
    private readonly int _maximumEntries;
    private int _writtenEntries;
    private readonly int _flushBatchSize;
    private readonly int _progressHighWatermark;
    private readonly long _startedTimestamp = Stopwatch.GetTimestamp();
    private readonly Channel<WriterCommand> _commands;
    private readonly CancellationTokenSource _retryDelayCancellation = new();
    private readonly Task _writerTask;
    private readonly Timer? _flushTimer;
    private FileStream? _stream;
    private long _lastCleanupTimestamp = Stopwatch.GetTimestamp();
    private long _expiredBeforeElapsedMs;
    private long _sequence;
    private long _lastElapsedMs;
    private long _flushedSequence;
    private long _blockedSequence;
    private long _firstPermanentlyFailedSequence;
    private string? _lastWriteError;
    private int _queuedCommandCount;
    private int _queuedCharacters;
    private int _flushSignalQueued;
    private int _consecutiveWriteFailures;
    private int _writerStopped;
    private int _retryCancellationDisposed;
    private bool _disposed;

    public TranslationTimeline(
        string path,
        string? sessionId = null,
        long maximumFileBytes = DefaultMaximumFileBytes,
        int queueCapacity = DefaultQueueCapacity,
        TimeSpan? cleanupInterval = null,
        int maximumEntries = DefaultMaximumEntries)
    {
        SessionId = string.IsNullOrWhiteSpace(sessionId)
            ? Guid.NewGuid().ToString("N")
            : sessionId.Trim();
        _maximumFileBytes = maximumFileBytes > 0
            ? maximumFileBytes
            : DefaultMaximumFileBytes;
        _cleanupInterval = cleanupInterval ?? DefaultCleanupInterval;
        _maximumEntries = Math.Max(1, maximumEntries);
        if (_cleanupInterval <= TimeSpan.Zero && _cleanupInterval != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(cleanupInterval));
        queueCapacity = Math.Max(4, queueCapacity);
        _progressHighWatermark = Math.Max(
            1,
            queueCapacity * ProgressCapacityPercent / 100);
        _flushBatchSize = Math.Min(DefaultFlushBatchSize, queueCapacity);
        _commands = Channel.CreateBounded<WriterCommand>(new BoundedChannelOptions(queueCapacity)
        {
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });

        var candidatePath = path ?? string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(candidatePath))
            {
                throw new ArgumentException("Timeline path is empty.", nameof(path));
            }

            candidatePath = System.IO.Path.GetFullPath(candidatePath);
            _pathUsable = true;
        }
        catch (Exception exception)
        {
            _pathUsable = false;
            _lastWriteError = DescribeFailure(exception);
        }

        Path = candidatePath;
        RotatedPath = BuildRotatedPath(candidatePath);
        if (_pathUsable)
        {
            _writerTask = Task.Run(WriterLoopAsync);
            _flushTimer = new Timer(
                static state => ((TranslationTimeline)state!).QueueFlushSignal(),
                this,
                FlushInterval,
                FlushInterval);
        }
        else
        {
            _writerTask = Task.CompletedTask;
        }
    }

    public string Path { get; }

    public string RotatedPath { get; }

    public string SessionId { get; }

    public string? LastWriteError
    {
        get
        {
            lock (_stateGate)
            {
                return _lastWriteError;
            }
        }
    }

    /// <summary>
    /// Returns true when the complete event was accepted into the bounded
    /// in-memory queue. Durability is intentionally reported by Flush instead
    /// of making the caller perform or wait for file I/O.
    /// </summary>
    public bool Record(string eventName, TranslationTimelineFields? fields = null)
    {
        if (string.IsNullOrWhiteSpace(eventName) || !_pathUsable)
        {
            return false;
        }

        var normalizedEventName = eventName.Trim();
        lock (_enqueueGate)
        {
            if (_disposed || Volatile.Read(ref _writerStopped) != 0)
            {
                return false;
            }

            // Keep the final quarter of the bounded queue available for
            // lifecycle, cache, provider-result and game-ack events. Progress
            // heartbeats are diagnostic and may be dropped under sustained load.
            if (string.Equals(normalizedEventName, "provider_progress", StringComparison.Ordinal)
                && Volatile.Read(ref _queuedCommandCount) >= _progressHighWatermark)
            {
                return false;
            }

            try
            {
                var characters = CountCharacters(normalizedEventName, fields);
                if (characters > MaximumEventCharacters
                    || Volatile.Read(ref _queuedCharacters) + characters > MaximumQueuedCharacters)
                    return false;
                var elapsedMs = Math.Max(
                    _lastElapsedMs,
                    (long)Stopwatch.GetElapsedTime(_startedTimestamp).TotalMilliseconds);
                var sequence = _sequence + 1;
                var value = new TimelineEvent
                {
                    TimestampUtc = DateTimeOffset.UtcNow.ToString("O"),
                    ElapsedMs = elapsedMs,
                    Sequence = sequence,
                    SessionId = SessionId,
                    Event = normalizedEventName,
                    TraceId = fields?.TraceId,
                    RelatedTraceId = fields?.RelatedTraceId,
                    BridgeMessageId = fields?.BridgeMessageId,
                    TextId = fields?.TextId,
                    Text = fields?.Text,
                    Translation = fields?.Translation,
                    Kind = fields?.Kind,
                    Context = fields?.Context,
                    Source = fields?.Source,
                    Node = fields?.Node,
                    Location = fields?.Location,
                    Priority = fields?.Priority,
                    FocusGeneration = fields?.FocusGeneration,
                    Ordinal = fields?.Ordinal,
                    BatchNumber = fields?.BatchNumber,
                    Lane = fields?.Lane,
                    Provider = fields?.Provider,
                    Quality = fields?.Quality?.ToString(),
                    CacheRevision = fields?.CacheRevision,
                    DurationMs = fields?.DurationMs,
                    QueueWaitMs = fields?.QueueWaitMs,
                    Outcome = fields?.Outcome,
                    Detail = fields?.Detail,
                    Counts = SnapshotCounts(fields?.Counts),
                };

                Interlocked.Add(ref _queuedCharacters, characters);
                if (!TryQueueCommand(new EventCommand(value, characters)))
                {
                    Interlocked.Add(ref _queuedCharacters, -characters);
                    return false;
                }

                _sequence = sequence;
                _lastElapsedMs = elapsedMs;
                return true;
            }
            catch (Exception exception)
            {
                CaptureFailure(exception);
                return false;
            }
        }
    }

    /// <summary>
    /// Waits for observations accepted before this call to be flushed or
    /// intentionally expired by retention. This is not a durable history API.
    /// The caller may wait, but never performs file I/O itself.
    /// </summary>
    public bool Flush()
    {
        long targetSequence;
        lock (_enqueueGate)
        {
            if (_disposed || !_pathUsable || Volatile.Read(ref _writerStopped) != 0)
            {
                return false;
            }

            targetSequence = _sequence;
            if (targetSequence == 0)
            {
                return true;
            }

            QueueFlushSignal();
        }

        var deadline = Stopwatch.GetTimestamp()
                       + (long)(FlushWaitTimeout.TotalSeconds * Stopwatch.Frequency);
        lock (_stateGate)
        {
            while (_flushedSequence < targetSequence)
            {
                if ((_firstPermanentlyFailedSequence > 0
                     && _firstPermanentlyFailedSequence <= targetSequence)
                    || (_blockedSequence > 0 && _blockedSequence <= targetSequence)
                    || Volatile.Read(ref _writerStopped) != 0)
                {
                    return false;
                }

                var remainingTicks = deadline - Stopwatch.GetTimestamp();
                if (remainingTicks <= 0)
                {
                    return false;
                }

                var remaining = TimeSpan.FromSeconds(
                    (double)remainingTicks / Stopwatch.Frequency);
                Monitor.Wait(_stateGate, remaining);
            }

            return true;
        }
    }

    public void Dispose()
    {
        var initiateShutdown = false;
        lock (_enqueueGate)
        {
            if (!_disposed)
            {
                _disposed = true;
                initiateShutdown = true;
                _flushTimer?.Dispose();
                try
                {
                    _retryDelayCancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                _commands.Writer.TryComplete();
            }
        }

        try
        {
            _writerTask.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            CaptureFailure(exception);
        }

        if (initiateShutdown
            && Interlocked.Exchange(ref _retryCancellationDisposed, 1) == 0)
        {
            try
            {
                _retryDelayCancellation.Dispose();
            }
            catch (Exception exception)
            {
                CaptureFailure(exception);
            }
        }
    }

    private async Task WriterLoopAsync()
    {
        var unflushedCount = 0;
        long lastWrittenSequence = 0;
        var discardRemainingOnShutdown = false;
        try
        {
            // Only the single writer touches these exact, disposable diagnostic
            // files. A new translation session never inherits old log history.
            TryClearDiagnosticFiles();
            while (await _commands.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_commands.Reader.TryRead(out var command))
                {
                    Interlocked.Decrement(ref _queuedCommandCount);
                    if (ClearExpiredDiagnostics())
                    {
                        PublishFlushed(lastWrittenSequence);
                        unflushedCount = 0;
                    }
                    if (command is FlushCommand)
                    {
                        Volatile.Write(ref _flushSignalQueued, 0);
                        if (unflushedCount > 0)
                        {
                            if (TryFlushStream())
                            {
                                PublishFlushed(lastWrittenSequence);
                            }
                            else
                            {
                                MarkPermanentlyFailed(lastWrittenSequence);
                                discardRemainingOnShutdown = IsStopping;
                                if (!discardRemainingOnShutdown)
                                {
                                    await DelayAfterFlushFailureAsync(lastWrittenSequence)
                                        .ConfigureAwait(false);
                                    discardRemainingOnShutdown = IsStopping;
                                }
                            }

                            unflushedCount = 0;
                        }

                        continue;
                    }

                    var eventCommand = (EventCommand)command;
                    Interlocked.Add(ref _queuedCharacters, -eventCommand.Characters);
                    var timelineEvent = eventCommand.Value;
                    if (timelineEvent.ElapsedMs < _expiredBeforeElapsedMs)
                    {
                        // These are observation snapshots, never translation
                        // jobs. Do not refill an emptied log from its old queue.
                        PublishFlushed(timelineEvent.Sequence);
                        continue;
                    }
                    if (discardRemainingOnShutdown)
                    {
                        MarkPermanentlyFailed(timelineEvent.Sequence);
                        continue;
                    }

                    if (!TrySerialize(timelineEvent, out var line))
                    {
                        MarkPermanentlyFailed(timelineEvent.Sequence);
                        continue;
                    }

                    var writeResult = await WriteWithRetryAsync(
                            timelineEvent.Sequence,
                            timelineEvent.ElapsedMs,
                            line)
                        .ConfigureAwait(false);
                    if (!writeResult.Success)
                    {
                        MarkPermanentlyFailed(timelineEvent.Sequence);
                        discardRemainingOnShutdown = IsStopping;
                        continue;
                    }

                    if (writeResult.Rotated && lastWrittenSequence > 0)
                    {
                        // Rotation closes and flushes the previous current file.
                        PublishFlushed(lastWrittenSequence);
                        unflushedCount = 0;
                    }

                    lastWrittenSequence = timelineEvent.Sequence;
                    unflushedCount++;
                    if (unflushedCount < _flushBatchSize)
                    {
                        continue;
                    }

                    if (TryFlushStream())
                    {
                        PublishFlushed(lastWrittenSequence);
                    }
                    else
                    {
                        MarkPermanentlyFailed(lastWrittenSequence);
                        discardRemainingOnShutdown = IsStopping;
                        if (!discardRemainingOnShutdown)
                        {
                            await DelayAfterFlushFailureAsync(lastWrittenSequence)
                                .ConfigureAwait(false);
                            discardRemainingOnShutdown = IsStopping;
                        }
                    }

                    unflushedCount = 0;
                }
            }

            if (unflushedCount > 0)
            {
                if (TryFlushStream())
                {
                    PublishFlushed(lastWrittenSequence);
                }
                else
                {
                    MarkPermanentlyFailed(lastWrittenSequence);
                }
            }
        }
        catch (Exception exception)
        {
            CaptureFailure(exception);
            if (lastWrittenSequence > 0)
            {
                MarkPermanentlyFailed(lastWrittenSequence);
            }
        }
        finally
        {
            TryCloseStream();
            Volatile.Write(ref _writerStopped, 1);
            lock (_stateGate)
            {
                Monitor.PulseAll(_stateGate);
            }
        }
    }

    private async Task<WriteResult> WriteWithRetryAsync(long sequence, long elapsedMs, byte[] line)
    {
        while (true)
        {
            ClearExpiredDiagnostics();
            if (elapsedMs < _expiredBeforeElapsedMs)
            {
                ResetRetryState(sequence);
                PublishFlushed(sequence);
                return new WriteResult(true, true);
            }
            var result = TryWriteLine(line);
            if (result.Success)
            {
                ResetRetryState(sequence);
                return result;
            }

            var retryDelay = RegisterRetryFailure(sequence);
            if (IsStopping)
            {
                return WriteResult.Failed;
            }

            try
            {
                await Task.Delay(retryDelay, _retryDelayCancellation.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (IsStopping)
            {
                // Disposal interrupts the breaker delay. The next loop
                // iteration is the one final immediate storage attempt.
            }
        }
    }

    private async Task DelayAfterFlushFailureAsync(long sequence)
    {
        var retryDelay = RegisterRetryFailure(sequence);
        MarkPermanentlyFailed(sequence);
        try
        {
            await Task.Delay(retryDelay, _retryDelayCancellation.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsStopping)
        {
        }
    }

    private bool TrySerialize(TimelineEvent value, out byte[] line)
    {
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
            if (json.LongLength + 1 > _maximumFileBytes)
            {
                // An oversized diagnostic is not allowed to defeat the disk
                // cap; the actual source/cache/provider data remains untouched.
                line = [];
                return false;
            }
            line = new byte[json.Length + 1];
            json.CopyTo(line, 0);
            line[^1] = (byte)'\n';
            return true;
        }
        catch (Exception exception)
        {
            CaptureFailure(exception);
            line = [];
            return false;
        }
    }

    private WriteResult TryWriteLine(byte[] line)
    {
        long writeStart = -1;
        try
        {
            if (!TryOpenStream())
            {
                return WriteResult.Failed;
            }

            var rotated = false;
            if (_stream!.Length > 0
                && (_writtenEntries >= _maximumEntries || _stream.Length + line.Length > _maximumFileBytes))
            {
                if (!TryRotate()) return WriteResult.Failed;
                rotated = true;
            }

            writeStart = _stream!.Length;
            _stream.Position = writeStart;
            _stream.Write(line);
            _writtenEntries++;
            return new WriteResult(true, rotated);
        }
        catch (Exception exception)
        {
            CaptureFailure(exception);
            if (writeStart >= 0) TryRemovePartialLine(writeStart);
            TryCloseStream(flush: false);
            return WriteResult.Failed;
        }
    }

    private bool TryOpenStream()
    {
        if (_stream is not null)
        {
            return true;
        }

        FileStream? stream = null;
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path);
            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new InvalidOperationException("Timeline path has no parent directory.");
            }

            Directory.CreateDirectory(directory);
            stream = new FileStream(
                Path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.Read | FileShare.Delete,
                16 * 1024,
                FileOptions.SequentialScan);
            RepairIncompleteTail(stream);
            stream.Position = stream.Length;
            _stream = stream;
            stream = null;
            return true;
        }
        catch (Exception exception)
        {
            try
            {
                stream?.Dispose();
            }
            catch
            {
            }

            CaptureFailure(exception);
            _stream = null;
            return false;
        }
    }

    private bool TryRotate()
    {
        // Keep one bounded preceding segment so rotation cannot erase the
        // queue/provider/ack events needed to explain a just-observed delay.
        try
        {
            _stream!.Flush();
            File.Copy(Path, RotatedPath, overwrite: true);
        }
        catch (Exception exception) { CaptureFailure(exception); return false; }
        return TryClearDiagnosticFiles(removeArchive: false);
    }

    private bool ClearExpiredDiagnostics()
    {
        if (_cleanupInterval == Timeout.InfiniteTimeSpan) return false;
        var now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_lastCleanupTimestamp, now) < _cleanupInterval)
            return false;
        _lastCleanupTimestamp = now;
        _expiredBeforeElapsedMs = (long)Stopwatch.GetElapsedTime(_startedTimestamp, now).TotalMilliseconds;
        return TryClearDiagnosticFiles();
    }

    private bool TryClearDiagnosticFiles(bool removeArchive = true)
    {
        try
        {
            if (!TryOpenStream()) return false;
            _stream!.SetLength(0);
            _stream.Position = 0;
            _stream.Flush();
            _writtenEntries = 0;
        }
        catch (Exception exception)
        {
            CaptureFailure(exception);
            TryCloseStream(flush: false);
            return false;
        }

        try
        {
            // v1.4.11 kept one 64 MiB archive. Its exact known path is the only
            // historical file retired here; caches and protocol files are not logs.
            if (removeArchive && File.Exists(RotatedPath)) File.Delete(RotatedPath);
        }
        catch (Exception exception)
        {
            // A locked legacy archive must not invalidate a healthy current
            // writer. Retire it on the next cleanup and retain one error detail.
            CaptureFailure(exception);
        }
        return true;
    }

    private void TryRemovePartialLine(long writeStart)
    {
        try
        {
            if (_stream is not null && _stream.CanSeek)
            {
                _stream.SetLength(Math.Max(0, writeStart));
                _stream.Position = _stream.Length;
            }
        }
        catch (Exception exception)
        {
            CaptureFailure(exception);
        }
    }

    private bool TryFlushStream()
    {
        if (_stream is null)
        {
            return true;
        }

        try
        {
            _stream.Flush();
            return true;
        }
        catch (Exception exception)
        {
            CaptureFailure(exception);
            TryCloseStream(flush: false);
            return false;
        }
    }

    private bool TryCloseStream(bool flush = true)
    {
        var stream = _stream;
        _stream = null;
        if (stream is null)
        {
            return true;
        }

        var success = true;
        if (flush)
        {
            try
            {
                stream.Flush();
            }
            catch (Exception exception)
            {
                CaptureFailure(exception);
                success = false;
            }
        }

        try
        {
            stream.Dispose();
        }
        catch (Exception exception)
        {
            CaptureFailure(exception);
            success = false;
        }

        return success;
    }

    private bool TryQueueCommand(WriterCommand command)
    {
        Interlocked.Increment(ref _queuedCommandCount);
        if (_commands.Writer.TryWrite(command))
        {
            return true;
        }

        Interlocked.Decrement(ref _queuedCommandCount);
        return false;
    }

    private void QueueFlushSignal()
    {
        if (!_pathUsable
            || Volatile.Read(ref _writerStopped) != 0
            || Interlocked.Exchange(ref _flushSignalQueued, 1) != 0)
        {
            return;
        }

        if (!TryQueueCommand(FlushCommand.Instance))
        {
            Volatile.Write(ref _flushSignalQueued, 0);
        }
    }

    private TimeSpan RegisterRetryFailure(long sequence)
    {
        lock (_stateGate)
        {
            _blockedSequence = sequence;
            _consecutiveWriteFailures = Math.Min(
                _consecutiveWriteFailures + 1,
                MaximumRetryExponent + 1);
            Monitor.PulseAll(_stateGate);
            var exponent = Math.Min(
                _consecutiveWriteFailures - 1,
                MaximumRetryExponent);
            return TimeSpan.FromTicks(InitialRetryDelay.Ticks * (1L << exponent));
        }
    }

    private void ResetRetryState(long sequence)
    {
        lock (_stateGate)
        {
            if (_blockedSequence == sequence)
            {
                _blockedSequence = 0;
            }

            _consecutiveWriteFailures = 0;
            Monitor.PulseAll(_stateGate);
        }
    }

    private void PublishFlushed(long sequence)
    {
        lock (_stateGate)
        {
            _flushedSequence = Math.Max(_flushedSequence, sequence);
            Monitor.PulseAll(_stateGate);
        }
    }

    private void MarkPermanentlyFailed(long sequence)
    {
        if (sequence <= 0)
        {
            return;
        }

        lock (_stateGate)
        {
            if (_firstPermanentlyFailedSequence == 0
                || sequence < _firstPermanentlyFailedSequence)
            {
                _firstPermanentlyFailedSequence = sequence;
            }

            if (_blockedSequence == sequence)
            {
                _blockedSequence = 0;
            }

            Monitor.PulseAll(_stateGate);
        }
    }

    private void CaptureFailure(Exception exception)
    {
        lock (_stateGate)
        {
            _lastWriteError = DescribeFailure(exception);
            Monitor.PulseAll(_stateGate);
        }
    }

    private bool IsStopping
    {
        get
        {
            lock (_enqueueGate)
            {
                return _disposed;
            }
        }
    }

    private static IReadOnlyDictionary<string, long>? SnapshotCounts(
        IReadOnlyDictionary<string, long>? counts)
    {
        if (counts is null)
        {
            return null;
        }

        var snapshot = new Dictionary<string, long>(counts.Count, StringComparer.Ordinal);
        foreach (var pair in counts)
        {
            snapshot[pair.Key] = pair.Value;
        }

        return snapshot;
    }

    private static string DescribeFailure(Exception exception)
    {
        var message = exception.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return exception.GetType().Name + (message.Length > 0 ? ": " + message : string.Empty);
    }

    private static string BuildRotatedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path + ".1";
        }

        try
        {
            var directory = System.IO.Path.GetDirectoryName(path) ?? string.Empty;
            var extension = System.IO.Path.GetExtension(path);
            var fileName = System.IO.Path.GetFileNameWithoutExtension(path);
            return System.IO.Path.Combine(directory, fileName + ".1" + extension);
        }
        catch
        {
            return path + ".1";
        }
    }

    private static void RepairIncompleteTail(FileStream stream)
    {
        if (stream.Length == 0)
        {
            return;
        }

        stream.Position = stream.Length - 1;
        if (stream.ReadByte() == (byte)'\n')
        {
            return;
        }

        const int bufferSize = 4096;
        var buffer = new byte[bufferSize];
        var cursor = stream.Length;
        while (cursor > 0)
        {
            var count = (int)Math.Min(buffer.Length, cursor);
            cursor -= count;
            stream.Position = cursor;
            var read = stream.Read(buffer, 0, count);
            for (var index = read - 1; index >= 0; index--)
            {
                if (buffer[index] != (byte)'\n')
                {
                    continue;
                }

                stream.SetLength(cursor + index + 1);
                return;
            }
        }

        stream.SetLength(0);
    }

    private abstract record WriterCommand;

    private static int CountCharacters(string name, TranslationTimelineFields? fields)
    {
        if (fields is null) return name.Length;
        long count = name.Length;
        foreach (var value in new[] { fields.TraceId, fields.RelatedTraceId, fields.BridgeMessageId,
                     fields.TextId, fields.Text, fields.Translation, fields.Kind, fields.Context,
                     fields.Source, fields.Node, fields.Location, fields.Priority, fields.Provider,
                     fields.Outcome, fields.Detail })
            count += value?.Length ?? 0;
        if (fields.Counts is { } counts)
        {
            if (counts.Count > 64) return MaximumEventCharacters + 1;
            foreach (var key in counts.Keys) count += key.Length;
        }
        return (int)Math.Min(count, MaximumEventCharacters + 1L);
    }

    private sealed record EventCommand(TimelineEvent Value, int Characters) : WriterCommand;

    private sealed record FlushCommand : WriterCommand
    {
        public static FlushCommand Instance { get; } = new();
    }

    private readonly record struct WriteResult(bool Success, bool Rotated)
    {
        public static WriteResult Failed { get; } = new(false, false);
    }

    private sealed class TimelineEvent
    {
        public int SchemaVersion { get; init; } = CurrentSchemaVersion;

        public required string TimestampUtc { get; init; }

        public long ElapsedMs { get; init; }

        public long Sequence { get; init; }

        public required string SessionId { get; init; }

        public required string Event { get; init; }

        public string? TraceId { get; init; }

        public string? RelatedTraceId { get; init; }

        public string? BridgeMessageId { get; init; }

        public string? TextId { get; init; }

        public string? Text { get; init; }

        public string? Translation { get; init; }

        public string? Kind { get; init; }

        public string? Context { get; init; }

        public string? Source { get; init; }

        public string? Node { get; init; }

        public string? Location { get; init; }

        public string? Priority { get; init; }

        public long? FocusGeneration { get; init; }

        public int? Ordinal { get; init; }

        public long? BatchNumber { get; init; }

        public int? Lane { get; init; }

        public string? Provider { get; init; }

        public string? Quality { get; init; }

        public long? CacheRevision { get; init; }

        public long? DurationMs { get; init; }

        public long? QueueWaitMs { get; init; }

        public string? Outcome { get; init; }

        public string? Detail { get; init; }

        public IReadOnlyDictionary<string, long>? Counts { get; init; }
    }
}
