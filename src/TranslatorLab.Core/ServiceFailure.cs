using System.Runtime.CompilerServices;

namespace TranslatorLab.Adapters;

internal enum ServiceFailure
{
    Login, Budget, Rate, Funds, Denied, Model, Parameters, Busy, Reply, Tool, Batch, Limit, Timeout, Upgrade, Network
}

// Store closed categories only. An upstream error may quote source data, a key or a URL.
internal static class ServiceFailureInfo
{
    private sealed class State { internal volatile int Code; }
    private static readonly ConditionalWeakTable<ITextAdapter,State> Errors = new();
    internal static ServiceFailure? For(ITextAdapter? adapter) =>
        adapter!=null && Errors.TryGetValue(adapter,out var state) && state.Code is >0 and var code
        ? (ServiceFailure)(code-1):null;

    internal static void Record(ITextAdapter adapter, Exception? ex) =>
        Errors.GetOrCreateValue(adapter).Code=ex==null?0:1+(int)Classify(ex);

    internal static ServiceFailure Classify(Exception ex)
    {
        var message=ex.Message;
        bool Has(string text)=>message.Contains(text,StringComparison.OrdinalIgnoreCase);
        if(Has("request limit reached"))return ServiceFailure.Budget;
        if(Has("HTTP 402") || Has("insufficient_quota"))return ServiceFailure.Funds;
        if(Has("HTTP 429") || Has("usage limit"))return ServiceFailure.Rate;
        if(Has("HTTP 401") || Has("login") || Has("authentication"))return ServiceFailure.Login;
        if(Has("HTTP 403"))return ServiceFailure.Denied;
        if(Has("HTTP 404"))return ServiceFailure.Model;
        if(Has("token limit") || Has("limit exceeded") || Has("oversized") || Has("size limit") ||
            Has("8 MiB") || Has("HTTP 413"))return ServiceFailure.Limit;
        if(Has("HTTP 400") || Has("HTTP 422") || Has("effort or speed"))return ServiceFailure.Parameters;
        if(Has("HTTP 5"))return ServiceFailure.Busy;
        if(Has("CLI version") || Has("CLI missing"))return ServiceFailure.Upgrade;
        if(Has("tool or action"))return ServiceFailure.Tool;
        if(Has("timed out") || ex is OperationCanceledException)return ServiceFailure.Timeout;
        if(Has("placeholders") || Has("line order") || Has("line count") || Has("fragment"))return ServiceFailure.Batch;
        if(ex is InvalidDataException or System.Text.Json.JsonException || Has("incomplete") ||
            Has("invalid JSON") || Has("invalid event stream") || Has("final message") || Has("response discarded"))return ServiceFailure.Reply;
        return ServiceFailure.Network;
    }
}
