using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using TranslatorLab.Adapters;
namespace TranslatorLab.App;

internal sealed class ApiTranslationProvider(ITextAdapter adapter) : ITranslationProvider,
    ITranslationProviderCapacity,ITranslationProviderResultQuality
{
    public string DisplayName=>"API";

    internal async Task<string> ProbeAsync(CancellationToken token)
    {
        // Use the same grouped JSON and validation as pretranslation. No game
        // files, glossary, selected lines or user configuration enter the probe.
        var result=await SendGroupAsync(["The door is open."],"",new AppSettings
        { SourceLanguage="en", TargetLanguage="zh-CN" },token,"ui",true).ConfigureAwait(false);
        if(result[0].Length>80 || result[0].Any(char.IsControl) ||
            !result[0].Any(c=>c is >= '\u3400' and <= '\u9fff'))
            throw new InvalidDataException("API invalid translation.");
        return result[0];
    }
    public TranslationResultQuality DefaultResultQuality=>TranslationResultQuality.MachineDraft;
    public int MaximumBatchItems=>adapter is IGroupedTextAdapter ? int.MaxValue : 1;
    public long MaximumBatchUtf8Bytes=>adapter is IGroupedTextAdapter ? long.MaxValue : 12000;
    private static readonly JsonSerializerOptions Wire = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Regex Variables = new(@"\[V[0-9]+\]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    public TimeSpan MinimumRequestInterval(AppSettings settings)=>TimeSpan.FromMilliseconds(250);
    public async Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            // Per-item plans keep repeated lines with different contexts in their
            // original positions. Only visible fragments cross the API boundary.
            if (items.Select(i=>i.Id).Distinct(StringComparer.Ordinal).Count()!=items.Count)
                throw new InvalidDataException("API duplicate request ids.");
            var results=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var batch in CatalogSchedule.Requests(items))
            {
                token.ThrowIfCancellationRequested();
                var plans=batch.Select(item=>OfflineTextPlan.Create([item],
                    sourceLanguage:settings.SourceLanguage,targetLanguage:settings.TargetLanguage)).ToArray();
                var texts=plans.SelectMany(p=>p.Texts).ToArray();
                var terms=string.Join("\n",batch.Select(i=>i.GameContext?.Terms)
                    .Where(s=>!string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal));
                // A single protected string can have several visible spans. Legacy
                // string-only exporters can carry opaque delimiters in that one call.
                var output=plans.Length==1 && texts.Length>1 && adapter is not IGroupedTextAdapter
                    ? await SendProtectedStringAsync(texts,settings,token).ConfigureAwait(false)
                    : await SendGroupAsync(texts,terms,settings,token,CatalogSchedule.Role(batch.Key)).ConfigureAwait(false);
                var offset=0;
                foreach(var plan in plans)
                {
                    var end=offset+plan.Texts.Count;
                    foreach(var (key,value) in plan.Restore(output[offset..end]))results.Add(key,value);
                    offset=end;
                }
            }
            ServiceFailureInfo.Record(adapter,null);
            return results;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(Exception ex){throw RequestFailure(ex);}
    }

    internal async Task<IReadOnlyList<string>> TranslateChapterAsync(IReadOnlyList<string> texts,
        string terms,AppSettings settings,Action<int> progress,CancellationToken token)
    {
        // The non-streaming transport has no verified intermediate line count.
        // The coordinator owns progress before dispatch and after atomic validation.
        try
        {
            var translated=await SendGroupAsync(texts,terms,settings,token).ConfigureAwait(false);
            ServiceFailureInfo.Record(adapter,null);
            return translated;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(Exception ex){throw RequestFailure(ex);}
    }

    private async Task<string[]> SendProtectedStringAsync(string[] fragments,AppSettings settings,CancellationToken token)
    {
        const string prefix="__RPT_";
        if(fragments.Any(t=>t.Contains(prefix,StringComparison.Ordinal)))
            throw new InvalidDataException("API ambiguous fragment markers.");
        var input=string.Concat(fragments.Select((s,i)=>i==0?s:$"{prefix}{i:D4}__{s}"));
        var translated=await adapter.TranslateAsync(input,settings.SourceLanguage,settings.TargetLanguage,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var split=Regex.Split(translated,@"(__RPT_[0-9]{4}__)");
        if(split.Length!=fragments.Length*2-1)throw new InvalidDataException("API fragment count changed.");
        for(int i=0;i<fragments.Length;i++)
        {
            if(i>0 && split[2*i-1]!=$"{prefix}{i:D4}__")throw new InvalidDataException("API fragment order changed.");
            fragments[i]=ValidateLine(fragments[i],split[2*i],settings.TargetLanguage,i+1);
        }
        return fragments;
    }

    private async Task<string[]> SendGroupAsync(IReadOnlyList<string> texts,string terms,
        AppSettings settings,CancellationToken token,string kind="story",bool probe=false)
    {
        token.ThrowIfCancellationRequested();
        if (texts.Count==0) return [];
        if (texts.Any(t=>string.IsNullOrWhiteSpace(t) || t.Contains('\0')))
            throw new InvalidDataException("API invalid source line.");
        if (texts.Count==1 && (adapter is not IGroupedTextAdapter ||
            !probe && (kind is "ui" or "story") && string.IsNullOrEmpty(terms) && texts[0].Length<=16000 && !Variables.IsMatch(texts[0])))
        {
            var single=await adapter.TranslateAsync(texts[0],settings.SourceLanguage,settings.TargetLanguage,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return [ValidateLine(texts[0],single,settings.TargetLanguage,1)];
        }
        if(adapter is not IGroupedTextAdapter grouped)
            throw new InvalidOperationException("API adapter cannot translate an ordered group in one request.");
        var data=JsonSerializer.Serialize(new { kind, terms, lines=texts.Select((text,i)=>new { id=i+1,text }) },Wire);
        var response=await grouped.TranslateGroupAsync(data,settings.SourceLanguage,settings.TargetLanguage,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var parsed=JsonDocument.Parse(response,new JsonDocumentOptions {MaxDepth=4});
        var array=parsed.RootElement;
        if(array.ValueKind!=JsonValueKind.Array || array.GetArrayLength()!=texts.Count)
            throw new InvalidDataException("API wrong line count. Entire translation discarded.");
        var result=new string[texts.Count];
        int index=0;
        foreach(var row in array.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if(row.ValueKind!=JsonValueKind.Object || row.EnumerateObject().Count()!=2
                || !row.TryGetProperty("id",out var id) || id.ValueKind!=JsonValueKind.Number
                || !id.TryGetInt32(out var number) || number!=index+1
                || !row.TryGetProperty("text",out var text) || text.ValueKind!=JsonValueKind.String)
                throw new InvalidDataException($"API invalid row or line order at {index+1}. Entire translation discarded.");
            if(adapter is ChatAdapter chat && chat.EchoesKey(text.GetString()!))
                throw new InvalidDataException("API invalid response.");
            result[index]=ValidateLine(texts[index],text.GetString()!,settings.TargetLanguage,index+1);
            index++;
        }
        return result;
    }

    private static string ValidateLine(string source,string text,string target,int number)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0') ||
            text.Count(c=>c=='\n')!=source.Count(c=>c=='\n') ||
            text.Count(c=>c=='\r')!=source.Count(c=>c=='\r') ||
            !Variables.Matches(source).Select(m=>m.Value).SequenceEqual(Variables.Matches(text).Select(m=>m.Value)) ||
            !TranslationTargetScript.IsPlausible(text,target))
            throw new InvalidDataException($"API invalid text or changed placeholders on line {number}. Entire translation discarded.");
        return text.Trim();
    }

    // Capacity errors would trigger recursive splitting in the regular queue.
    // A rejected or truncated API request must remain a single billable attempt.
    private TranslationProviderException RequestFailure(Exception ex)
    {
        ServiceFailureInfo.Record(adapter,ex);
        return new(
        ex is InvalidDataException or InvalidOperationException && ex.Message.StartsWith("API ",StringComparison.Ordinal)
            ? ex.Message : ex is JsonException ? "API invalid JSON. Entire translation discarded." : "API translation failed.",
        false,"API_REQUEST",isConfigurationError:true,
        failureKind:TranslationProviderFailureKind.RequestRejected,providerIdentity:"API");
    }
}
