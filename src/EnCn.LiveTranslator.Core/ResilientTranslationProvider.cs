namespace EnCn.LiveTranslator.App;

/// <summary>
/// Session-wide admission for one service. Failures survive individual batches
/// and log rotation. Only one request probes recovery after a cooldown.
/// </summary>
internal sealed class ResilientTranslationProvider : IStreamingTranslationProvider,
    ITranslationProviderCapacity, ITranslationProviderResultQuality,
    ITranslationProviderHealth, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly TimeSpan _rateDelay;
    private readonly TimeSpan _transientDelay;
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource _changed = NewSignal();
    private TranslationProviderHealthSnapshot _health;
    private TranslationProviderException? _failure;
    private long _epoch;
    private bool _probe;
    private int _disposed;

    internal ResilientTranslationProvider(ITranslationProvider inner,
        TimeProvider? clock = null, TimeSpan? rateDelay = null, TimeSpan? transientDelay = null)
    {
        Inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _clock = clock ?? TimeProvider.System;
        _rateDelay = rateDelay ?? TimeSpan.FromSeconds(65);
        _transientDelay = transientDelay ?? TimeSpan.FromSeconds(15);
        ProviderIdentity = TranslationProviderIdentity.For(inner);
        _health = Ready();
    }

    internal ITranslationProvider Inner { get; }
    public string ProviderIdentity { get; }
    public string DisplayName => Inner.DisplayName;
    public int MaximumBatchItems => (Inner as ITranslationProviderCapacity)?.MaximumBatchItems ?? int.MaxValue;
    public long MaximumBatchUtf8Bytes => (Inner as ITranslationProviderCapacity)?.MaximumBatchUtf8Bytes ?? long.MaxValue;
    public TranslationResultQuality DefaultResultQuality =>
        (Inner as ITranslationProviderResultQuality)?.DefaultResultQuality ?? TranslationResultQuality.CodexFinal;
    public TimeSpan MinimumRequestInterval(AppSettings settings) => Inner.MinimumRequestInterval(settings);
    public IReadOnlyList<TranslationProviderHealthSnapshot> ProviderHealth
    {
        get { lock (_gate) return [_health]; }
    }

    public Task<IReadOnlyDictionary<string, string>> TranslateAsync(
        IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
        Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken) =>
        TranslateStreamingAsync(items, settings, progress, null, cancellationToken);

    public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
        IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
        Action<TranslationRequestProgress>? progress, Action<TranslationProviderItem>? itemCompleted,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        var token = linked.Token;
        var lease = await AdmitAsync(items.Count, progress, token).ConfigureAwait(false);
        try
        {
            IReadOnlyDictionary<string, string> result;
            if (Inner is IStreamingTranslationProvider streaming)
                result = await streaming.TranslateStreamingAsync(items, settings, progress, itemCompleted, token).ConfigureAwait(false);
            else
            {
                result = await Inner.TranslateAsync(items, settings, progress, token).ConfigureAwait(false);
                foreach (var pair in result)
                    itemCompleted?.Invoke(new TranslationProviderItem(pair.Key, pair.Value, DefaultResultQuality));
            }
            RecordSuccess(lease);
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var failure = Classify(exception);
            if (failure is null) throw;
            throw RecordFailure(lease, failure);
        }
        finally
        {
            lock (_gate)
            {
                // Cancellation of a recovery probe must not strand other callers.
                if (lease.Probe && lease.Epoch == _epoch && _probe)
                {
                    _probe = false;
                    _health = _health with { State = TranslationProviderAvailability.CoolingDown };
                    Pulse();
                }
            }
        }
    }

    private readonly record struct Lease(long Epoch, bool Probe);

    private async Task<Lease> AdmitAsync(int count, Action<TranslationRequestProgress>? progress, CancellationToken token)
    {
        var waitingReported = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task changed;
            TimeSpan remaining;
            lock (_gate)
            {
                if (_health.State == TranslationProviderAvailability.RequiresAction)
                    throw _failure!;
                if (_health.State == TranslationProviderAvailability.Ready)
                    return new Lease(_epoch, false);
                remaining = (_health.RetryAtUtc ?? _clock.GetUtcNow()) - _clock.GetUtcNow();
                if (!_probe && remaining <= TimeSpan.Zero)
                {
                    _probe = true;
                    _health = _health with { State = TranslationProviderAvailability.Probing, UpdatedAtUtc = _clock.GetUtcNow() };
                    return new Lease(_epoch, true);
                }
                changed = _changed.Task;
                if (_probe) remaining = Timeout.InfiniteTimeSpan;
            }
            if (!waitingReported)
            {
                progress?.Invoke(new TranslationRequestProgress(TranslationRequestStage.WaitingForCapacity,
                    "等待服务恢复后重试", _clock.GetUtcNow(), count, Provider: ProviderIdentity));
                waitingReported = true;
            }
            if (remaining == Timeout.InfiniteTimeSpan)
                await changed.WaitAsync(token).ConfigureAwait(false);
            else
            {
                using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                // Recheck very long server deadlines in bounded timer slices.
                var delay = Task.Delay(remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : remaining,
                    _clock, delayCancellation.Token);
                await Task.WhenAny(changed, delay).WaitAsync(token).ConfigureAwait(false);
                delayCancellation.Cancel();
            }
        }
    }

    private void RecordSuccess(Lease lease)
    {
        lock (_gate)
        {
            // A response admitted before a newer failure cannot reopen the service.
            if (lease.Epoch != _epoch || _health.State == TranslationProviderAvailability.RequiresAction) return;
            _health = Ready();
            _failure = null;
            _probe = false;
            Pulse();
        }
    }

    private TranslationProviderException RecordFailure(Lease lease, TranslationProviderException failure)
    {
        var kind = failure.FailureKind;
        var requiresAction = failure.IsConfigurationError || kind is TranslationProviderFailureKind.QuotaExhausted
            or TranslationProviderFailureKind.Authentication or TranslationProviderFailureKind.AccessDenied;
        if (!requiresAction && (!failure.IsTransient || failure.IsCapacityError)) return failure;
        lock (_gate)
        {
            if (_health.State == TranslationProviderAvailability.RequiresAction) return _failure!;
            var now = _clock.GetUtcNow();
            if (lease.Epoch != _epoch && !requiresAction)
            {
                // A late generic error cannot downgrade a newer limit. However,
                // a concurrent 429 or a longer explicit Retry-After is still
                // authoritative and must not be lost behind an earlier 500.
                var upgradeRate = kind == TranslationProviderFailureKind.RateLimited
                    && _health.FailureKind != TranslationProviderFailureKind.RateLimited;
                var lateDelay = failure.RetryAfter ?? TimeSpan.Zero;
                if (upgradeRate && lateDelay < _rateDelay) lateDelay = _rateDelay;
                var lateDeadline = Deadline(now, lateDelay);
                if (upgradeRate || (lateDelay > TimeSpan.Zero && lateDeadline > (_health.RetryAtUtc ?? now)))
                {
                    var deadline = _health.RetryAtUtc is { } latePrevious && latePrevious > lateDeadline ? latePrevious : lateDeadline;
                    var authoritative = upgradeRate || _failure is null ? failure : _failure;
                    _failure = CopyFailure(authoritative, authoritative.FailureKind, deadline - now, false);
                    _health = new TranslationProviderHealthSnapshot(ProviderIdentity,
                        TranslationProviderAvailability.CoolingDown, authoritative.FailureKind,
                        authoritative.ErrorCode, authoritative.ServiceErrorCode, authoritative.HttpStatusCode,
                        SafeMessage(authoritative.FailureKind), deadline, Math.Max(1, _health.ConsecutiveFailures), now);
                    _epoch++;
                    _probe = false;
                    Pulse();
                }
                return CopyFailure(failure, kind,
                    _health.RetryAtUtc is { } retryDeadline && retryDeadline > now ? retryDeadline - now : null, false);
            }
            var count = _health.ConsecutiveFailures;
            // Concurrent failures of the same wave count once. A recovery probe
            // that fails again increases the delay across batches.
            if (lease.Epoch == _epoch || requiresAction)
            {
                count++;
                _epoch++;
                _probe = false;
            }
            var basis = kind == TranslationProviderFailureKind.RateLimited ? _rateDelay : _transientDelay;
            var ceiling = kind == TranslationProviderFailureKind.RateLimited ? 600d : 120d;
            var delay = TimeSpan.FromSeconds(Math.Min(ceiling, basis.TotalSeconds * Math.Pow(2, Math.Min(8, Math.Max(0, count - 1)))));
            // Explicit Retry-After takes precedence even when longer than our cap.
            if (failure.RetryAfter is { } serverDelay && serverDelay > delay) delay = serverDelay;
            DateTimeOffset? retryAt = requiresAction ? null : Deadline(now, delay);
            if (!requiresAction && _health.RetryAtUtc is { } previous && previous > retryAt) retryAt = previous;
            _failure = CopyFailure(failure, kind, requiresAction ? null : retryAt - now, requiresAction);
            _health = new TranslationProviderHealthSnapshot(ProviderIdentity,
                requiresAction ? TranslationProviderAvailability.RequiresAction : TranslationProviderAvailability.CoolingDown,
                kind, failure.ErrorCode, failure.ServiceErrorCode, failure.HttpStatusCode,
                SafeMessage(kind), retryAt, Math.Max(1, count), now);
            Pulse();
            return _failure;
        }
    }

    private TranslationProviderException? Classify(Exception exception)
    {
        if (exception is TranslationProviderException failure)
        {
            var kind = failure.FailureKind;
            if (kind == TranslationProviderFailureKind.Unknown)
                kind = failure.ErrorCode switch
                {
                    "HTTP 429" => TranslationProviderFailureKind.RateLimited,
                    "usageLimitExceeded" => TranslationProviderFailureKind.QuotaExhausted,
                    _ when failure.IsCapacityError => TranslationProviderFailureKind.Capacity,
                    _ when failure.ErrorCode.Contains("TIMEOUT", StringComparison.OrdinalIgnoreCase) => TranslationProviderFailureKind.Timeout,
                    _ when failure.IsTransient => TranslationProviderFailureKind.ServiceUnavailable,
                    _ => TranslationProviderFailureKind.Unknown,
                };
            return CopyFailure(failure, kind, failure.RetryAfter, failure.IsConfigurationError);
        }
        var inferred = exception switch
        {
            HttpRequestException or IOException => TranslationProviderFailureKind.Network,
            TimeoutException or OperationCanceledException => TranslationProviderFailureKind.Timeout,
            _ => TranslationProviderFailureKind.Unknown,
        };
        return inferred == TranslationProviderFailureKind.Unknown ? null : new TranslationProviderException(
            SafeMessage(inferred), true, inferred.ToString().ToUpperInvariant(), innerException: exception,
            failureKind: inferred, providerIdentity: ProviderIdentity);
    }

    private TranslationProviderException CopyFailure(TranslationProviderException failure,
        TranslationProviderFailureKind kind, TimeSpan? delay, bool configuration) => new(
            failure.Message, configuration ? false : failure.IsTransient, failure.ErrorCode,
            delay, failure.Detail, failure.IsCapacityError, failure, configuration,
            kind, failure.ServiceErrorCode, failure.HttpStatusCode, ProviderIdentity);

    private TranslationProviderHealthSnapshot Ready() => new(ProviderIdentity,
        TranslationProviderAvailability.Ready, TranslationProviderFailureKind.Unknown, "", null, null,
        "", null, 0, _clock.GetUtcNow());

    private static string SafeMessage(TranslationProviderFailureKind kind) => kind switch
    {
        TranslationProviderFailureKind.QuotaExhausted => "服务商可用额度已用尽，处理后重新启动翻译。",
        TranslationProviderFailureKind.Authentication => "登录或密钥无效，处理后重新启动翻译。",
        TranslationProviderFailureKind.AccessDenied => "服务访问被拒绝，检查账号及资源配置。",
        TranslationProviderFailureKind.RateLimited => "服务商限速，冷却后仅发送一次恢复探测。",
        TranslationProviderFailureKind.Network => "服务网络连接失败，稍后自动重试。",
        TranslationProviderFailureKind.Timeout => "服务响应超时，稍后自动重试。",
        _ => "服务暂不可用，请查看服务状态。",
    };

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static DateTimeOffset Deadline(DateTimeOffset now, TimeSpan delay) =>
        delay <= TimeSpan.Zero ? now : delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
    private void Pulse() { var old = _changed; _changed = NewSignal(); old.TrySetResult(); }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        if (Inner is IAsyncDisposable asynchronous) await asynchronous.DisposeAsync().ConfigureAwait(false);
        else if (Inner is IDisposable disposable) disposable.Dispose();
        _shutdown.Dispose();
    }
}
