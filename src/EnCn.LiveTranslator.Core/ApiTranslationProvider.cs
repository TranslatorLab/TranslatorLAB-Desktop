using TranslatorLab.Adapters;
namespace EnCn.LiveTranslator.App;

internal sealed class ApiTranslationProvider(ITextAdapter adapter) : ITranslationProvider,
    ITranslationProviderCapacity,ITranslationProviderResultQuality
{
    public string DisplayName=>"API";
    public TranslationResultQuality DefaultResultQuality=>TranslationResultQuality.MachineDraft;
    public int MaximumBatchItems=>1;
    public long MaximumBatchUtf8Bytes=>12000;
    public TimeSpan MinimumRequestInterval(AppSettings settings)=>TimeSpan.FromMilliseconds(250);
    public async Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token)
    {
        var plan=OfflineTextPlan.Create(items,sourceLanguage:settings.SourceLanguage,targetLanguage:settings.TargetLanguage);
        var output=new List<string>();
        try
        {
            foreach(var text in plan.Texts)
                output.Add(await adapter.TranslateAsync(text,settings.SourceLanguage,settings.TargetLanguage,token).ConfigureAwait(false));
            return plan.Restore(output);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(Exception ex)
        {
            throw new TranslationProviderException(ex is InvalidDataException or InvalidOperationException && ex.Message.StartsWith("API ",StringComparison.Ordinal)
                ? ex.Message : "API translation failed.",false,"API_REQUEST",isConfigurationError:true,
                failureKind:TranslationProviderFailureKind.RequestRejected,providerIdentity:"API");
        }
    }
}
