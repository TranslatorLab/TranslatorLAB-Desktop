using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace TranslatorLab.App;

/// <summary>Disposable observations only; never a translation work queue.</summary>
internal sealed class RuntimeDiagnosticLog : TextWriter
{
    internal const long DefaultMaximumFileBytes = 1024 * 1024;
    internal const int MaximumEntryCharacters = 8 * 1024;
    private const int MaximumQueuedEntries = 256;
    private const int MaximumDeduplicationEntries = 256;
    private readonly string _path;
    private readonly long _maximumFileBytes;
    private readonly TimeSpan _cleanupInterval;
    private readonly int _maximumEntries;
    internal string RotatedPath => Path.Combine(Path.GetDirectoryName(_path)!, Path.GetFileNameWithoutExtension(_path) + ".1" + Path.GetExtension(_path));
    private readonly Channel<Entry> _entries = Channel.CreateBounded<Entry>(new BoundedChannelOptions(MaximumQueuedEntries)
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
        FullMode = BoundedChannelFullMode.Wait,
    });
    private readonly Task _writer;
    private readonly Timer _timer;
    private int _disposed;

    public RuntimeDiagnosticLog(string path, long maximumFileBytes = DefaultMaximumFileBytes,
        TimeSpan? cleanupInterval = null, int maximumEntries = TranslationTimeline.DefaultMaximumEntries)
    {
        _path = Path.GetFullPath(path);
        _maximumFileBytes = Math.Max(1, maximumFileBytes);
        _cleanupInterval = cleanupInterval ?? TranslationTimeline.DefaultCleanupInterval;
        _maximumEntries = Math.Max(1, maximumEntries);
        if (_cleanupInterval <= TimeSpan.Zero && _cleanupInterval != Timeout.InfiniteTimeSpan) throw new ArgumentOutOfRangeException(nameof(cleanupInterval));
        var started = Stopwatch.GetTimestamp();
        _entries.Writer.TryWrite(new(null, started));
        _writer = Task.Run(() => WriteLoopAsync(started));
        _timer = new Timer(_ => _entries.Writer.TryWrite(new(null, Stopwatch.GetTimestamp())), null,
            TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
    }

    public override Encoding Encoding => new UTF8Encoding(false);

    public override void WriteLine(string? value)
    {
        if (value is null || Volatile.Read(ref _disposed) != 0) return;
        if (value.Length > MaximumEntryCharacters) value = value[..MaximumEntryCharacters] + "…";
        // A full log queue drops observations; it must never delay the game
        // bridge, cache updates, or delivery of real translation requests.
        _entries.Writer.TryWrite(new(value, Stopwatch.GetTimestamp()));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Complete();
            _writer.GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        Complete();
        await _writer.ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private void Complete()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _timer.Dispose();
        _entries.Writer.TryComplete();
    }

    private async Task WriteLoopAsync(long lastCleanup)
    {
        FileStream? stream = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long expiredBefore = 0;
        long retryAfter = 0;
        var needsClear = true;
        var writtenEntries = 0;
        try
        {
            await foreach (var entry in _entries.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                var now = Stopwatch.GetTimestamp();
                // The first entry of a new interval belongs in the new log.
                // Measuring at dequeue time would expire that very entry if
                // the writer was scheduled late. Use the current clock only for I/O retries.
                if (_cleanupInterval != Timeout.InfiniteTimeSpan
                    && Stopwatch.GetElapsedTime(lastCleanup, entry.Timestamp) >= _cleanupInterval)
                {
                    lastCleanup = expiredBefore = entry.Timestamp;
                    seen.Clear();
                    needsClear = true;
                }
                if (now < retryAfter) continue;
                try
                {
                    if (stream is null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                        stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.Write,
                            FileShare.Read | FileShare.Delete, 16 * 1024);
                    }
                    if (needsClear)
                    {
                        stream.SetLength(0);
                        stream.Position = 0;
                        stream.Flush();
                        writtenEntries = 0;
                        needsClear = false;
                    }
                    if (entry.Text is null || entry.Timestamp < expiredBefore) continue;
                    if (!seen.Add(entry.Text)) continue;
                    if (seen.Count >= MaximumDeduplicationEntries) seen.Clear();
                    var singleLine = entry.Text.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
                    var bytes = Encoding.GetBytes($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {singleLine}{Environment.NewLine}");
                    if (bytes.LongLength > _maximumFileBytes) continue;
                    if (writtenEntries >= _maximumEntries || stream.Length + bytes.Length > _maximumFileBytes)
                    {
                        stream.Flush();
                        File.Copy(_path, RotatedPath, overwrite: true);
                        stream.SetLength(0);
                        stream.Position = 0;
                        writtenEntries = 0;
                        seen.Clear();
                        seen.Add(entry.Text);
                    }
                    stream.Write(bytes);
                    stream.Flush();
                    writtenEntries++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or System.Security.SecurityException or NotSupportedException)
                {
                    try { stream?.Dispose(); } catch { }
                    stream = null;
                    retryAfter = now + Stopwatch.Frequency;
                }
            }
        }
        finally
        {
            try { stream?.Dispose(); } catch { }
            seen.Clear();
        }
    }

    private readonly record struct Entry(string? Text, long Timestamp);
}
