using System.Globalization;

namespace EnCn.LiveTranslator.App;

/// <summary>Current service state only: never retains request history or schedules retries.</summary>
internal static class ProviderHealthPresentation
{
    internal static TranslationProviderHealthSnapshot[] Visible(IEnumerable<TranslationProviderHealthSnapshot>? health) =>
        health?.Where(item => item.State != TranslationProviderAvailability.Ready)
            .OrderByDescending(item => item.State == TranslationProviderAvailability.RequiresAction)
            .ThenBy(item => item.Provider, StringComparer.OrdinalIgnoreCase).ToArray() ?? [];

    internal static bool IsMachineProvider(string provider) => provider.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)
        || provider.Contains("Google", StringComparison.OrdinalIgnoreCase);

    internal static TranslationProviderHealthSnapshot? ForLane(IEnumerable<TranslationProviderHealthSnapshot> health,
        bool machine, bool refinement) => Visible(health).FirstOrDefault(item =>
            refinement ? !IsMachineProvider(item.Provider) : !machine || IsMachineProvider(item.Provider));

    internal static bool IsObservationNoise(string eventName, string category) => category != "Failure"
        && eventName is "focus_anchor" or "progress_observed" or "progress_resolved" or "provider_progress";

    internal static string Format(TranslationProviderHealthSnapshot health, DateTimeOffset nowUtc, string language)
    {
        if (health.State == TranslationProviderAvailability.Ready) return string.Empty;
        var reason = UiStrings.Translate(health.FailureKind switch
        {
            TranslationProviderFailureKind.RateLimited => "服务限流",
            TranslationProviderFailureKind.QuotaExhausted => "服务额度已用尽",
            TranslationProviderFailureKind.Authentication => "登录或密钥无效",
            TranslationProviderFailureKind.AccessDenied => "服务访问被拒绝",
            TranslationProviderFailureKind.Network => "服务网络连接失败",
            TranslationProviderFailureKind.Timeout => "服务响应超时",
            TranslationProviderFailureKind.RequestRejected => "服务未接受请求",
            TranslationProviderFailureKind.Capacity => "请求超出服务容量",
            _ => "服务暂不可用",
        }, language);
        var recovery = health.State switch
        {
            TranslationProviderAvailability.RequiresAction => UiStrings.Translate("需要处理，完成后重新启动翻译", language),
            TranslationProviderAvailability.Probing => UiStrings.Translate("正在确认服务恢复", language),
            _ when health.RetryAtUtc is { } retryAt && retryAt > nowUtc => string.Format(CultureInfo.GetCultureInfo(language),
                UiStrings.Translate("{0:N0} 秒后自动重试", language), Math.Ceiling((retryAt - nowUtc).TotalSeconds)),
            _ => UiStrings.Translate("等待自动重试", language),
        };
        return health.Provider + " · " + reason + " · " + recovery;
    }

    internal static string Summary(IEnumerable<TranslationProviderHealthSnapshot>? health, DateTimeOffset nowUtc, string language) =>
        string.Join("\n", Visible(health).Select(item => Format(item, nowUtc, language)));
}
