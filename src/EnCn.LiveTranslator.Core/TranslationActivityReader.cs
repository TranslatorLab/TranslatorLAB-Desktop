using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace EnCn.LiveTranslator.App;

internal enum TranslationActivityCategory
{
    Capture,
    Queue,
    Request,
    FastTranslation,
    Refinement,
    Cache,
    Delivery,
    Failure,
    Lifecycle,
    Diagnostic,
}

internal sealed record TranslationActivityEntry(
    DateTimeOffset TimestampUtc,
    string SessionId,
    long Sequence,
    string Event,
    TranslationActivityCategory Category,
    string Title,
    string? Text = null,
    string? Translation = null,
    string? Provider = null,
    string? Quality = null,
    long? DurationMs = null,
    long? QueueWaitMs = null,
    string? TraceId = null,
    string? RelatedTraceId = null,
    string? TextId = null,
    long? BatchNumber = null,
    int? Lane = null,
    string? Outcome = null,
    string? Detail = null,
    string? Kind = null,
    string? Context = null,
    string? Priority = null,
    long? ElapsedMs = null,
    IReadOnlyDictionary<string, long>? Counts = null)
{
    // Sequence is scoped to a writer session, and survives file rotation.
    public string Key => SessionId + ":" + Sequence.ToString(CultureInfo.InvariantCulture);
}

internal sealed record TranslationActivityReaderOptions(
    int MaximumReadBytes = 256 * 1024,
    int MaximumEntries = 128,
    int MaximumLineBytes = 1024 * 1024,
    int InitialTailBytes = 512 * 1024);

internal sealed record TranslationActivityReadBatch(
    IReadOnlyList<TranslationActivityEntry> Entries,
    bool HasMore = false,
    bool Reset = false,
    int SkippedLines = 0,
    bool HistoryTruncated = false,
    string? Error = null,
    bool FileAvailable = false);

/// <summary>
/// A bounded, read-only view of the existing best-effort timeline. Poll from the
/// UI independently of translation work; retain/deduplicate rows by Entry.Key.
/// No timers, provider callbacks, writer locks, or unbounded background queues.
/// </summary>
internal sealed class TranslationActivityReader : IAsyncDisposable
{
    private const int PrefixBytes = 128;
    private readonly string _path;
    private readonly TranslationActivityReaderOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly MemoryStream _partial = new();
    private readonly byte[] _readBuffer = new byte[16 * 1024];
    private FileStream? _stream;
    private FileIdentity _identity;
    private byte[] _prefix = [];
    private bool _discardingLine;
    private bool _initialOpen = true;
    private bool _disposed;

    public TranslationActivityReader(string path, TranslationActivityReaderOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _options = options ?? new();
        if (_options.MaximumReadBytes is < 1 or > 1024 * 1024
            || _options.MaximumEntries is < 1 or > 512
            || _options.MaximumLineBytes is < 1 or > 1024 * 1024
            || _options.InitialTailBytes is < 1 or > 4 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Activity reader limits are outside supported bounds.");
        }
    }

    public async Task<TranslationActivityReadBatch> ReadAvailableAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Opening/probing a file includes synchronous OS calls. Keep even
            // these off the caller's UI thread; only one poll can run at a time.
            return await Task.Run(() => ReadCoreAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            _stream?.Dispose();
            _stream = null;
            _partial.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget all unread diagnostic history without touching the file.</summary>
    public async Task SkipToEndAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                _stream?.Dispose();
                _stream = null;
                DiscardPartial();
                _partial.Capacity = 0;
                _prefix = [];
                _initialOpen = false;
                try
                {
                    var current = OpenRead();
                    try
                    {
                        Attach(current, Identify(current), initialTail: false);
                        _stream!.Position = _stream.Length;
                    }
                    catch
                    {
                        current.Dispose();
                        _stream = null;
                        throw;
                    }
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    // The next newly created current file contains new events.
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<TranslationActivityReadBatch> ReadCoreAsync(CancellationToken cancellationToken)
    {
        var entries = new List<TranslationActivityEntry>();
        var reset = false;
        var truncated = false;
        var skipped = 0;
        var readBudget = _options.MaximumReadBytes;
        string? error = null;
        FileStream? candidate = null;
        var fileAvailable = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                candidate = OpenRead();
                fileAvailable = true;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // A session may not have written its first event, or rotation
                // may be between rename and reopen. Keep the old handle alive.
            }
            catch (Exception exception) when (IsFileFailure(exception))
            {
                error = exception.GetType().Name + ": " + exception.Message;
            }

            var candidateIdentity = candidate is null ? default : Identify(candidate);
            if (_stream is null && candidate is not null)
            {
                truncated = Attach(candidate, candidateIdentity, initialTail: _initialOpen);
                candidate = null;
                _initialOpen = false;
            }
            else if (_stream is not null)
            {
                if (candidate is not null && candidateIdentity == _identity)
                {
                    // Probe a fresh handle: the old FileStream can still hold
                    // pre-clear bytes in its read buffer after truncate/regrow.
                    if (candidate.Length < _stream.Position || !PrefixMatches(candidate))
                    {
                        reset = true;
                        skipped += DiscardPartial();
                        _stream.Dispose();
                        Attach(candidate, candidateIdentity, initialTail: false);
                        candidate = null;
                    }
                    else
                    {
                        candidate.Dispose();
                        candidate = null;
                    }
                }
                if (_stream.Length < _stream.Position || !PrefixMatches(_stream))
                {
                    reset = true;
                    skipped += DiscardPartial();
                    _stream.Position = 0;
                    _prefix = ReadPrefix(_stream);
                }
            }

            while (_stream is not null)
            {
                await DrainAsync(entries, cancellationToken).ConfigureAwait(false);
                if (_stream.Position < _stream.Length
                    || readBudget == 0 || entries.Count >= _options.MaximumEntries)
                {
                    break;
                }
                if (candidate is null) break;

                // Drain an open, renamed file before adopting the new current
                // file. Read sharing includes Delete, so rotation never waits.
                skipped += DiscardPartial();
                _stream.Dispose();
                Attach(candidate, candidateIdentity, initialTail: false);
                candidate = null;
                reset = true;
            }

            // A writer may clear while this poll is draining. Never return a
            // mixture of stale buffered rows and a new file generation. Retry
            // from fresh bytes on the next poll, independent of row timestamps.
            if (_stream is not null && fileAvailable)
            {
                try
                {
                    using var probe = OpenRead();
                    if (Identify(probe) == _identity
                        && (probe.Length < _stream.Position || !PrefixMatches(probe)))
                    {
                        entries.Clear();
                        skipped += DiscardPartial();
                        _stream.Dispose();
                        _stream = null;
                        _prefix = [];
                        _initialOpen = false;
                        reset = true;
                    }
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                }
            }

            var hasMore = candidate is not null
                          || (_stream is not null && _stream.Position < _stream.Length);
            return new(entries, hasMore, reset, skipped, truncated, error, fileAvailable);
        }
        catch (Exception exception) when (IsFileFailure(exception))
        {
            // Reopen on a later poll. Already returned rows retain stable keys;
            // the UI can deduplicate the bounded initial tail after recovery.
            _stream?.Dispose();
            _stream = null;
            skipped += DiscardPartial();
            _initialOpen = true;
            return new(entries, Reset: true, SkippedLines: skipped,
                Error: exception.GetType().Name + ": " + exception.Message,
                FileAvailable: fileAvailable);
        }
        finally
        {
            candidate?.Dispose();
        }

        async Task DrainAsync(List<TranslationActivityEntry> destination, CancellationToken token)
        {
            while (readBudget > 0 && destination.Count < _options.MaximumEntries)
            {
                token.ThrowIfCancellationRequested();
                var read = await _stream!.ReadAsync(
                    _readBuffer.AsMemory(0, Math.Min(_readBuffer.Length, readBudget)), token)
                    .ConfigureAwait(false);
                if (read == 0) break;
                readBudget -= read;
                for (var index = 0; index < read; index++)
                {
                    var value = _readBuffer[index];
                    if (value == (byte)'\n')
                    {
                        if (_discardingLine)
                        {
                            skipped++;
                        }
                        else if (TryParse(_partial.GetBuffer().AsMemory(0, (int)_partial.Length), out var entry))
                        {
                            destination.Add(entry!);
                        }
                        else if (_partial.Length > 0)
                        {
                            skipped++;
                        }
                        _partial.SetLength(0);
                        _discardingLine = false;
                        if (destination.Count == _options.MaximumEntries)
                        {
                            _stream.Position -= read - index - 1;
                            break;
                        }
                    }
                    else if (!_discardingLine)
                    {
                        if (_partial.Length == _options.MaximumLineBytes)
                        {
                            _partial.SetLength(0);
                            _discardingLine = true;
                        }
                        else
                        {
                            _partial.WriteByte(value);
                        }
                    }
                }
            }
            // A file created empty has no prefix at attach time. Grow this
            // bounded checkpoint as its first bytes arrive, without decoding.
            if (_prefix.Length < PrefixBytes) _prefix = ReadPrefix(_stream!);
        }
    }

    private FileStream OpenRead() => new(_path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 16 * 1024,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    private bool Attach(FileStream stream, FileIdentity identity, bool initialTail)
    {
        _stream = stream;
        _identity = identity;
        _prefix = ReadPrefix(stream);
        _partial.SetLength(0);
        _discardingLine = false;
        var start = initialTail ? Math.Max(0, stream.Length - _options.InitialTailBytes) : 0;
        if (start > 0)
        {
            stream.Position = start - 1;
            _discardingLine = stream.ReadByte() != (byte)'\n';
        }
        stream.Position = start;
        return start > 0;
    }

    private int DiscardPartial()
    {
        var discarded = _partial.Length > 0 || _discardingLine ? 1 : 0;
        _partial.SetLength(0);
        _discardingLine = false;
        return discarded;
    }

    private bool PrefixMatches(FileStream stream)
    {
        var current = ReadPrefix(stream);
        return current.Length >= _prefix.Length
               && current.AsSpan(0, _prefix.Length).SequenceEqual(_prefix);
    }

    private static byte[] ReadPrefix(FileStream stream)
    {
        var position = stream.Position;
        try
        {
            stream.Position = 0;
            var bytes = new byte[(int)Math.Min(PrefixBytes, stream.Length)];
            var count = 0;
            while (count < bytes.Length)
            {
                var read = stream.Read(bytes, count, bytes.Length - count);
                if (read == 0) break;
                count += read;
            }
            return count == bytes.Length ? bytes : bytes[..count];
        }
        finally
        {
            stream.Position = position;
        }
    }

    private static bool TryParse(ReadOnlyMemory<byte> line, out TranslationActivityEntry? entry)
    {
        entry = null;
        try
        {
            if (line.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) line = line[3..];
            using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Integer(root, "schemaVersion") != TranslationTimeline.CurrentSchemaVersion
                || Integer(root, "sequence") is not > 0
                || Text(root, "sessionId") is not { Length: > 0 } sessionId
                || Text(root, "event") is not { Length: > 0 } eventName
                || Text(root, "timestampUtc") is not { } timestamp
                || !DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var timestampUtc))
            {
                return false;
            }
            var quality = Text(root, "quality");
            var outcome = Text(root, "outcome");
            var (category, title) = Classify(eventName, quality, outcome);
            var lane = Integer(root, "lane");
            if (lane is < int.MinValue or > int.MaxValue) return false;
            IReadOnlyDictionary<string, long>? counts = null;
            if (root.TryGetProperty("counts", out var countsElement) && countsElement.ValueKind != JsonValueKind.Null)
            {
                if (countsElement.ValueKind != JsonValueKind.Object) return false;
                var values = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var property in countsElement.EnumerateObject())
                {
                    if (values.Count >= 64 || !property.Value.TryGetInt64(out var value)) return false;
                    values[property.Name] = value;
                }
                counts = values;
            }
            entry = new(timestampUtc, sessionId, Integer(root, "sequence")!.Value,
                eventName, category, title, Text(root, "text"), Text(root, "translation"),
                Text(root, "provider"), quality, Integer(root, "durationMs"), Integer(root, "queueWaitMs"),
                Text(root, "traceId"), Text(root, "relatedTraceId"), Text(root, "textId"),
                Integer(root, "batchNumber"), (int?)lane, outcome, Text(root, "detail"),
                Text(root, "kind"), Text(root, "context"), Text(root, "priority"), Integer(root, "elapsedMs"), counts);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static string? Text(JsonElement root, string name) =>
        !root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null
            ? null : value.GetString();

    private static long? Integer(JsonElement root, string name) =>
        !root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null
            ? null : value.GetInt64();

    private static (TranslationActivityCategory, string) Classify(string name, string? quality, string? outcome) => name switch
    {
        "capture" => (TranslationActivityCategory.Capture, "捕获游戏文本"),
        "request_received" => (TranslationActivityCategory.Capture, "收到待处理文本"),
        "request_rejected" => (TranslationActivityCategory.Failure, "已跳过本会话失败文本"),
        "queue_enqueued" => (TranslationActivityCategory.Queue, "加入翻译队列"),
        "queue_joined" => (TranslationActivityCategory.Queue, "合并已有请求"),
        "queue_cancelled" => (TranslationActivityCategory.Queue, "取消旧位置请求"),
        "provider_request_start" => (TranslationActivityCategory.Request, "开始翻译请求"),
        "provider_request_complete" => (TranslationActivityCategory.Request, "本轮请求处理完成"),
        "provider_item_result" when outcome == "accepted" && quality == "MachineDraft" =>
            (TranslationActivityCategory.FastTranslation, "快译返回 · 已接受"),
        "provider_item_result" when outcome == "accepted" && quality == "CodexFinal" =>
            (TranslationActivityCategory.Refinement, "成品返回 · 已接受"),
        "provider_item_result" when outcome is "placeholder_damage" or "rejected" =>
            (TranslationActivityCategory.Failure, "返回结果未采用"),
        "provider_item_result" when outcome == "ignored_lower_or_equal_quality" =>
            (TranslationActivityCategory.Diagnostic, "忽略同级或较低质量结果"),
        "provider_item_result" => (TranslationActivityCategory.Diagnostic, "收到翻译结果"),
        "cache_hit" => (TranslationActivityCategory.Cache, "读取已有译文"),
        "cache_publish" when outcome == "rejected" => (TranslationActivityCategory.Cache, "缓存保留已有译文"),
        "cache_publish" when outcome == "unchanged" => (TranslationActivityCategory.Cache, "缓存保持不变"),
        "cache_publish" when outcome == "quality_upgraded" => (TranslationActivityCategory.Cache, "提升缓存译文质量"),
        "cache_publish" when outcome == "text_changed" => (TranslationActivityCategory.Cache, "更新译文缓存"),
        "cache_publish" => (TranslationActivityCategory.Cache, "缓存发布结果"),
        "cache_flush" when outcome == "failed" => (TranslationActivityCategory.Failure, "缓存保存失败"),
        "cache_flush" => (TranslationActivityCategory.Cache, "缓存保存状态"),
        "translation_sent" => (TranslationActivityCategory.Delivery, "译文已发往游戏"),
        "translation_ack" => (TranslationActivityCategory.Delivery, "收到游戏桥回执"),
        "provider_error" or "translation_failed" or "startup_error" => (TranslationActivityCategory.Failure, "翻译处理出现错误"),
        "provider_progress" when outcome == "BranchDegraded" => (TranslationActivityCategory.Failure, "一条翻译分支暂不可用"),
        "provider_progress" when outcome == "BranchFailed" => (TranslationActivityCategory.Failure, "服务分支失败"),
        "provider_progress" when outcome == "WaitingForCapacity" => (TranslationActivityCategory.Queue, "等待独立润色通道"),
        "provider_progress" when outcome == "BranchStarted" => (TranslationActivityCategory.Request, "开始服务分支处理"),
        "provider_progress" when outcome == "BranchCompleted" => (TranslationActivityCategory.Request, "服务分支已返回"),
        "provider_progress" when outcome == "BranchCancelled" => (TranslationActivityCategory.Request, "服务分支已取消"),
        "provider_progress" when outcome == "BranchSkipped" => (TranslationActivityCategory.Failure, "本次服务分支未执行"),
        "provider_progress" when outcome == "ServerInitialized" => (TranslationActivityCategory.Request, "CLI 服务已确认初始化"),
        "provider_progress" when outcome == "ThreadReady" => (TranslationActivityCategory.Request, "CLI 临时线程已建立"),
        "provider_progress" when outcome == "TurnAccepted" => (TranslationActivityCategory.Request, "CLI 已接受本轮请求"),
        "provider_progress" => (TranslationActivityCategory.Diagnostic, "翻译服务进度"),
        "refinement_deferred" => (TranslationActivityCategory.Queue, "后台校准暂缓"),
        "session_start" => (TranslationActivityCategory.Lifecycle, "翻译会话开始"),
        "session_end" => (TranslationActivityCategory.Lifecycle, "翻译会话结束"),
        "game_exited" => (TranslationActivityCategory.Lifecycle, "游戏已退出"),
        "game_attached" => (TranslationActivityCategory.Lifecycle, "已连接游戏"),
        "bridge_connected" => (TranslationActivityCategory.Lifecycle, "游戏文字桥已连接"),
        "bridge_disconnected" => (TranslationActivityCategory.Lifecycle, "游戏文字桥已断开"),
        "startup_cancelled" => (TranslationActivityCategory.Lifecycle, "启动已取消"),
        "startup_stage" => (TranslationActivityCategory.Lifecycle, "启动阶段更新"),
        _ => (TranslationActivityCategory.Diagnostic, name),
    };

    private static bool IsFileFailure(Exception exception) => exception is IOException
        or UnauthorizedAccessException or System.Security.SecurityException;

    private static FileIdentity Identify(FileStream stream)
    {
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info))
            throw new IOException("Cannot identify the timeline file.", Marshal.GetLastWin32Error());
        return new(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
    }

    private readonly record struct FileIdentity(uint Volume, ulong Index);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}
