namespace EnCn.LiveTranslator.App;

// An existing language pack does not require a paid/API connection to display.
// Never fake successful translations for its remaining untranslated entries.
internal sealed class NativeLanguageOnlyProvider(string reason) : ITranslationProvider
{
    public string DisplayName => "游戏原生语言";
    public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
    public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new TranslationProviderException("游戏自带译文可直接使用；此处缺少译文，需要先配置翻译服务：" + reason,
            isTransient: false, errorCode: "native_missing_translation", isConfigurationError: true);
    }
}
