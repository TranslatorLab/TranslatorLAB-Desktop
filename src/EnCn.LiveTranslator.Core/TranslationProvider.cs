using System.Text.Json.Serialization;

namespace EnCn.LiveTranslator.App;

internal sealed record TranslationRequestItem(
    string Id,
    string Kind,
    string Text,
    string Context = "",
    string SpeakerKey = "",
    string SpeakerDisplay = "",
    string NodeId = "",
    string BranchPath = "",
    string ExistingTranslation = "",
    TranslationResultQuality? ExistingQuality = null,
    string ProtectedPlaceholderPrefix = "",
    string RequestIdentity = "",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GameTranslationContext? GameContext = null,
    [property: JsonIgnore] string NativeSourceLanguageHint = "");

internal enum TranslationResultQuality
{
    MachineDraft = 0,
    CodexFinal = 100,
    Curated = 200,
}

internal enum TranslationRequestStage
{
    PreparingRequest,
    WaitingForResponseHeaders,
    ResponseHeadersReceived,
    ReceivingResponseBody,
    ParsingResponse,
    BranchDegraded,
    Completed,
    WaitingForCapacity,
    BranchStarted,
    BranchCompleted,
    BranchCancelled,
    BranchSkipped,
    BranchFailed,
    ServerInitialized,
    ThreadReady,
    TurnAccepted,
}

internal sealed record TranslationRequestProgress(
    TranslationRequestStage Stage,
    string Description,
    DateTimeOffset Timestamp,
    int ExpectedItems,
    long RequestBytes = 0,
    long ResponseBytes = 0,
    long? ExpectedResponseBytes = null,
    int ParsedItems = 0,
    int? HttpStatusCode = null,
    long InputTokens = 0,
    long OutputTokens = 0,
    long? ModelContextWindow = null,
    string? Provider = null);

internal static class TranslationProviderIdentity
{
    public static string For(ITranslationProvider provider) => provider switch
    {
        ResilientTranslationProvider resilient => resilient.ProviderIdentity,


        _ => provider.DisplayName,
    };
}

internal interface ITranslationProvider
{
    string DisplayName { get; }

    TimeSpan MinimumRequestInterval(AppSettings settings);

    Task<IReadOnlyDictionary<string, string>> TranslateAsync(
        IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,
        Action<TranslationRequestProgress>? progress,
        CancellationToken cancellationToken);
}

internal sealed record TranslationProviderItem(
    string Id,
    string Text,
    TranslationResultQuality Quality = TranslationResultQuality.CodexFinal);

/// <summary>
/// Declares the quality assigned to dictionary results returned by a provider.
/// Streaming providers should still put the explicit quality on every emitted
/// <see cref="TranslationProviderItem"/>. The coordinator uses this value for
/// the non-streaming/dictionary fallback path.
/// </summary>
internal interface ITranslationProviderResultQuality
{
    TranslationResultQuality DefaultResultQuality { get; }
}

internal interface IStreamingTranslationProvider : ITranslationProvider
{
    Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(
        IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,
        Action<TranslationRequestProgress>? progress,
        Action<TranslationProviderItem>? itemCompleted,
        CancellationToken cancellationToken);
}

/// <summary>
/// A fast display stage may finish before the bounded refinement lifecycle.
/// The returned task owns all callbacks and must still be awaited at shutdown.
/// </summary>
internal interface IStagedTranslationProvider : IStreamingTranslationProvider
{
    TranslationResultQuality DisplayResultQuality { get; }

    Task<IReadOnlyDictionary<string, string>> TranslateStagedAsync(
        IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,
        Action<TranslationRequestProgress>? progress,
        Action<TranslationProviderItem>? itemCompleted,
        bool enableRefinement,
        Action firstStageCompleted,
        CancellationToken cancellationToken);
}

internal interface ITranslationProviderCapacity
{
    int MaximumBatchItems { get; }

    long MaximumBatchUtf8Bytes { get; }
}

internal class TranslationProviderException : Exception
{
    public TranslationProviderException(
        string message,
        bool isTransient,
        string errorCode,
        TimeSpan? retryAfter = null,
        string? detail = null,
        bool isCapacityError = false,
        Exception? innerException = null,
        bool isConfigurationError = false,
        TranslationProviderFailureKind failureKind = TranslationProviderFailureKind.Unknown,
        string? serviceErrorCode = null,
        int? httpStatusCode = null,
        string? providerIdentity = null)
        : base(message, innerException)
    {
        IsTransient = isTransient;
        ErrorCode = errorCode;
        RetryAfter = retryAfter;
        Detail = detail;
        IsCapacityError = isCapacityError;
        IsConfigurationError = isConfigurationError;
        FailureKind = failureKind;
        ServiceErrorCode = serviceErrorCode;
        HttpStatusCode = httpStatusCode;
        ProviderIdentity = providerIdentity;
    }

    public bool IsTransient { get; }

    public string ErrorCode { get; }

    public TimeSpan? RetryAfter { get; }

    public string? Detail { get; }

    public bool IsCapacityError { get; }

    // Non-transient describes retrying this request, not disabling a service.
    // Only an explicit account/configuration diagnosis can stop other requests.
    public bool IsConfigurationError { get; }

    public TranslationProviderFailureKind FailureKind { get; }

    public string? ServiceErrorCode { get; }

    public int? HttpStatusCode { get; }

    public string? ProviderIdentity { get; }
}
