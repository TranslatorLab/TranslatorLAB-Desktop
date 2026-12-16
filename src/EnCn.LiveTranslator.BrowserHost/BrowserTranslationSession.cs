using System.Text.Json;
using System.Text.Encodings.Web;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.BrowserHost;

internal sealed record BrowserOptions(string Model = "hy-mt2", string Device = "auto", int IdleSeconds = 60,
    string SourceLanguage = "auto", string TargetLanguage = "zh-CN")
{
    internal void Validate()
    {
        if (Model != AppSettings.HyTranslationModel || Device is not ("auto" or "cuda" or "cpu")
            || IdleSeconds is < 10 or > 600)
            throw new InvalidDataException("模型或空闲释放设置无效。");
        var source = HyLanguageCatalog.Normalize(SourceLanguage, allowAuto: true);
        var target = HyLanguageCatalog.Normalize(TargetLanguage);
        if (source is null || !HyLanguageCatalog.SupportsTarget(target) || source == target)
            throw new InvalidDataException("来源或目标语言无效，请选择不同的语言。");
    }
}
internal sealed record BrowserText(string Id, string Text, BrowserTranslationContext? Context = null);
internal sealed record BrowserStatus(string State, string Model, string Device, int Pending,
    int IdleSecondsRemaining, string Error = "");

internal interface IBrowserBackend : IAsyncDisposable
{
    string Device { get; }
    Task<BrowserBatchResult> TranslateAsync(IReadOnlyList<BrowserText> items,
        BrowserOptions options, Action ready, Action<BrowserText> completed, CancellationToken token);
}

internal sealed class OfflineBrowserBackend(string runtimeRoot, string worker) : IBrowserBackend
{
    private readonly OfflineWorkerClient _worker = new(runtimeRoot, worker, usage: "browser");
    private bool _ready;
    public string Device => _ready ? _worker.DeviceDescription : "";
    public async Task<BrowserBatchResult> TranslateAsync(IReadOnlyList<BrowserText> items,
        BrowserOptions options, Action ready, Action<BrowserText> completed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var settings = CreateSettings(options);
        OfflineTranslationProvider.ValidateSettings(settings, checkFiles: false);
        if(HyModels.Read(runtimeRoot)==null) await HyModelDownload.EnsureAsync(runtimeRoot,null,token).ConfigureAwait(false);
        var batch = new BrowserTextBatch(items, options, item => { token.ThrowIfCancellationRequested(); completed(item); });
        try
        {
            IReadOnlyList<string> values;
            if (batch.Contexts.Count == 0)
                values = batch.Texts.Count == 0 ? [] : await _worker.TranslateAsync(batch.Texts, settings,
                    () => { _ready = true; ready(); }, token, batch.Accept);
            else
            {
                var collected = new List<string>(batch.Texts.Count);
                // Repeating bounded page references for many internal pieces must not exceed
                // the JSONL line limit. Four contexts also match the four native model slots.
                for (var offset = 0; offset < batch.Texts.Count; offset += 4)
                {
                    token.ThrowIfCancellationRequested();
                    var start = offset;
                    var texts = batch.Texts.Skip(start).Take(4).ToArray();
                    var contexts = batch.Contexts.Skip(start).Take(4).ToArray();
                    var returned = await _worker.TranslateAsync(texts, settings,
                        () => { _ready = true; ready(); }, token, (index, text) => batch.Accept(start + index, text),
                        browserContexts: contexts);
                    collected.AddRange(returned);
                }
                values = collected;
            }
            token.ThrowIfCancellationRequested();
            return batch.Finish(values);
        }
        catch (TranslationProviderException ex) when (ex.ErrorCode == "OFFLINE_OUTPUT_LIMIT")
        {
            // The worker client has already stopped this exhausted request.
            // Preserve complete items and let subsequent page content continue.
            _ready = false;
            return batch.OutputLimited();
        }
    }
    internal static AppSettings CreateSettings(BrowserOptions options)
    {
        options.Validate();
        return new() {
            PrimaryTranslationEngine = "offline", OfflineTranslationModel = options.Model,
            OfflineTranslationDevice = options.Device,
            SourceLanguage = HyLanguageCatalog.Normalize(options.SourceLanguage, allowAuto: true)!,
            TargetLanguage = HyLanguageCatalog.Normalize(options.TargetLanguage)!,
        };
    }
    public ValueTask DisposeAsync() => _worker.DisposeAsync();
}

/// <summary>One lazily loaded worker per native connection. Status never loads or extends its lifetime.</summary>
internal sealed class BrowserTranslationSession(Func<IBrowserBackend> factory, Func<DateTimeOffset>? clock = null)
    : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _gate = new(1);
    private readonly SemaphoreSlim _unloads = new(1);
    private readonly Dictionary<string, CancellationTokenSource> _jobs = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private IBrowserBackend? _backend;
    private BrowserOptions _options = new();
    private DateTimeOffset _lastWork;
    private string _state = "unloaded", _device = "", _error = "";
    private bool _stopping, _disposed;
    internal event Action<BrowserStatus>? Changed;

    internal BrowserStatus Status
    {
        get { lock (_sync) return new(_state, _options.Model, _device, _jobs.Count,
            _state == "idle" ? Math.Max(0, (int)Math.Ceiling(_options.IdleSeconds - (_now() - _lastWork).TotalSeconds)) : 0, _error); }
    }
    private void SetState(string state, string error = "")
    {
        lock (_sync) { _state = state; _error = error; }
        Changed?.Invoke(Status);
    }
    internal static void ValidateRequest(string id, IReadOnlyList<BrowserText> items, BrowserOptions options)
    {
        options.Validate();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 80 || items.Count is < 1 or > 16
            || items.Sum(x => (long)(x.Text?.Length ?? 0)) > 12_000
            || items.Any(x => string.IsNullOrWhiteSpace(x.Id) || x.Id.Length > 80
                || string.IsNullOrWhiteSpace(x.Text) || x.Text.Length > 4000 || x.Text.Contains('\0'))
            || items.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != items.Count)
            throw new InvalidDataException("网页翻译请求无效或过长。");
        foreach (var item in items) item.Context?.Validate();
        // Leave room for the command/options envelope below the 256 KiB native frame.
        // Measure actual UTF-8 page text, not the serializer's optional Unicode escapes.
        if (JsonSerializer.SerializeToUtf8Bytes(items, new JsonSerializerOptions(NativeProtocol.Json)
                { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Length > 240 * 1024)
            throw new InvalidDataException("网页上下文批次过长，请缩小批次。");
    }

    internal async Task<BrowserBatchResult> TranslateAsync(string id,
        IReadOnlyList<BrowserText> items, BrowserOptions options, Action<BrowserText> completed, CancellationToken token)
    {
        ValidateRequest(id, items, options);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (_sync)
        {
            if (_disposed || _stopping) throw new InvalidOperationException("模型正在释放，请稍后重新开始。");
            if (_jobs.Count >= 8 || !_jobs.TryAdd(id, cancel)) throw new InvalidOperationException("翻译队列已满，请稍后重试。");
        }
        var entered = false;
        try
        {
            await _gate.WaitAsync(cancel.Token);
            entered = true;
            cancel.Token.ThrowIfCancellationRequested();
            if (_backend != null && (options.Model != _options.Model || options.Device != _options.Device))
                await DisposeBackendAsync();
            lock (_sync) _options = options;
            if (_backend == null) { _backend = factory(); SetState("loading"); }
            else SetState(string.IsNullOrEmpty(_device) ? "loading" : "translating");
            var result = await _backend.TranslateAsync(items, options, () => {
                lock (_sync) _device = _backend?.Device ?? "";
                if (!cancel.IsCancellationRequested) SetState("translating");
            }, item => { if (!cancel.IsCancellationRequested) completed(item); }, cancel.Token);
            lock (_sync) { if (!string.IsNullOrEmpty(_device)) _device = _backend.Device; }
            return result;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (entered) { await DisposeBackendAsync(); SetState("error", PublicError(ex)); }
            throw;
        }
        finally
        {
            lock (_sync)
            {
                _jobs.Remove(id);
                if (entered) _lastWork = _now();
            }
            if (entered)
            {
                // A cancelled load can still be draining inside the provider. Dispose
                // before accepting another request, rather than claiming it is idle.
                if (cancel.IsCancellationRequested || string.IsNullOrEmpty(_device)) await DisposeBackendAsync();
                if (!_stopping && _state != "error") SetState(_backend == null ? "unloaded" : "idle");
                _gate.Release();
            }
        }
    }

    internal void Cancel(string id)
    {
        lock (_sync) { if (_jobs.TryGetValue(id, out var job)) job.Cancel(); }
    }
    internal async Task CheckIdleAsync()
    {
        if (!await _gate.WaitAsync(0)) return;
        try
        {
            lock (_sync)
                if (_disposed || _stopping || _jobs.Count != 0 || _backend == null
                    || (_now() - _lastWork).TotalSeconds < _options.IdleSeconds) return;
            await DisposeBackendAsync();
            SetState("unloaded");
        }
        finally { _gate.Release(); }
    }
    internal async Task UnloadAsync()
    {
        await _unloads.WaitAsync();
        try
        {
            lock (_sync) { _stopping = true; foreach (var job in _jobs.Values) job.Cancel(); }
            SetState("unloading");
            await _gate.WaitAsync();
            try { await DisposeBackendAsync(); SetState("unloaded"); }
            finally { lock (_sync) _stopping = false; _gate.Release(); }
        }
        finally { _unloads.Release(); }
    }
    private async Task DisposeBackendAsync()
    {
        if (_backend == null) return;
        SetState("unloading");
        var old = _backend;
        _backend = null;
        await old.DisposeAsync();
        lock (_sync) _device = "";
    }
    internal static string PublicError(Exception ex) => ex switch {
        TranslationProviderException t => t.Message,
        InvalidDataException d => d.Message,
        InvalidOperationException o => o.Message,
        _ => "本地翻译服务异常，请停止后重试，并检查模型组件是否完整。",
    };
    public async ValueTask DisposeAsync()
    {
        lock (_sync) { if (_disposed) return; _disposed = true; }
        await UnloadAsync();
    }
}
