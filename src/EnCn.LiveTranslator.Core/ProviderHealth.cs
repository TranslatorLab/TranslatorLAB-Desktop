namespace EnCn.LiveTranslator.App;

internal enum TranslationProviderFailureKind
{
    Unknown, RateLimited, QuotaExhausted, Authentication, AccessDenied,
    Network, Timeout, ServiceUnavailable, RequestRejected, Capacity,
}

internal enum TranslationProviderAvailability
{
    Ready, CoolingDown, Probing, RequiresAction,
}

internal sealed record TranslationProviderHealthSnapshot(
    string Provider,
    TranslationProviderAvailability State,
    TranslationProviderFailureKind FailureKind,
    string ErrorCode,
    string? ServiceErrorCode,
    int? HttpStatusCode,
    string Message,
    DateTimeOffset? RetryAtUtc,
    int ConsecutiveFailures,
    DateTimeOffset UpdatedAtUtc);

internal interface ITranslationProviderHealth
{
    IReadOnlyList<TranslationProviderHealthSnapshot> ProviderHealth { get; }
}
