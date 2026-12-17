using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

// One instance per export. The journal keeps the v1 keys so interrupted
// projects from earlier versions can be resumed without sending their text.
internal sealed class CreatorBatch(CreatorFormat format,AppSettings settings,ITranslationProvider provider,
    Dictionary<string,string> cache,TextWriter journal,IProgress<int>? progress)
{
    internal bool CanBatch => provider is ITranslationProviderCapacity { MaximumBatchItems: > 1 };
    private readonly HashSet<string> narration = new(StringComparer.Ordinal);
    private readonly HashSet<string> nameFragments = new(StringComparer.Ordinal);
    internal void RegisterNameFragment(string text) => nameFragments.Add(Digest(text));
    internal void RegisterNarration(string body) => narration.Add(Digest(body));
    private bool Valid(string id,string value) => format == CreatorFormat.RpgMaker
        ? (nameFragments.Contains(id) ? CreatorRpgMaker.SafeNameFragment(value) : CreatorRpgMaker.SafeFragment(value))
          && (!narration.Contains(id) || RpgMakerTextSyntax.SafeNarrationBody(value))
        : !string.IsNullOrWhiteSpace(value);
    private bool Cached(string id) => cache.TryGetValue(id,out var value) && Valid(id,value);

    private CreatorRenPyContext? Projection(ProtectedText text)
    {
        if(format!=CreatorFormat.RenPyProject || provider is not ILocalRenPySentenceProvider)return null;
        return CreatorRenPySentence.Eligible(text)
            ? new(CreatorRenPySentence.Prefix+CreatorRenPySentence.ModelInput(text,settings.SourceLanguage),[]) : CreatorRenPyContext.TryCreate(text);
    }

    internal string ProjectInput(ProtectedText text) => Projection(text)?.Input ?? text.Text;

    internal Task<string?> TranslateProjectAsync(string text,CancellationToken token)
    {
        var prepared=CreatorRenPy.PrepareForTranslation(text);
        if(prepared==null)return Task.FromResult<string?>(null);
        var projection=Projection(prepared);
        if(projection==null)return CreatorRenPy.TranslateCheckedAsync(text,Translate,token,false,prepared);
        return CreatorRenPy.TranslateCheckedAsync(text,async (_,ct)=>
            projection.Expand(await Translate(projection.Input,ct).ConfigureAwait(false)),token,false,prepared);
    }

    private int processed;
    private bool prepared;
    internal void ReportReuse()
    {
        if(++processed%100==0)progress?.Report(processed);
    }
    private static string Digest(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private string CacheId(string text) => provider is OfflineTranslationProvider &&
        LocationCodes.Create(text,settings.SourceLanguage)!=null ? Digest("\0location-code-v1:"+text) : (format is CreatorFormat.Csv or CreatorFormat.UnityMono) && text.Contains("__RPT_",StringComparison.Ordinal)
        ? Digest("\0csv-protected-v1:"+text) : Digest(text);

    private TranslationRequestItem Request(string text,string id)
    {
        if(format==CreatorFormat.RenPyProject && provider is ILocalRenPySentenceProvider)
        {
            if(text.StartsWith(CreatorRenPyContext.WaitPrefix,StringComparison.Ordinal))
                return new(id,CreatorRenPyContext.WaitKind,text[CreatorRenPyContext.WaitPrefix.Length..],ProtectedPlaceholderPrefix:"__RPT_");
            if(text.StartsWith(CreatorRenPyContext.KeyPrefix,StringComparison.Ordinal))
                return new(id,CreatorRenPySentence.Kind,text[CreatorRenPyContext.KeyPrefix.Length..],ProtectedPlaceholderPrefix:"__RPT_");
            if(text.StartsWith(CreatorRenPySentence.Prefix,StringComparison.Ordinal))
                return new(id,CreatorRenPySentence.Kind,text[CreatorRenPySentence.Prefix.Length..],ProtectedPlaceholderPrefix:"__RPT_");
        }
        var prefix=format is CreatorFormat.RenPy or CreatorFormat.RenPyProject or CreatorFormat.Csv or CreatorFormat.UnityMono
            ? Regex.Match(text,@"__RPT[0-9]*_(?=[0-9]{4}__)").Value : "";
        return new(id,"dialogue",text,ProtectedPlaceholderPrefix:prefix);
    }

    public async Task<string> Translate(string text,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string id=CacheId(text);
        if(!cache.TryGetValue(id,out var value) || !Valid(id,value))
        {
            await Send([Request(text,id)],token).ConfigureAwait(false);
            value=cache[id];
        }
        if(!prepared)progress?.Report(++processed);
        return value;
    }

    public async Task PrepareAsync(IEnumerable<string> texts,CancellationToken token)
    {
        if(provider is not ITranslationProviderCapacity limit || limit.MaximumBatchItems<=1)return;
        var max=Math.Min(30,limit.MaximumBatchItems);
        long bytes=Math.Clamp(limit.MaximumBatchUtf8Bytes,1L,12000L);
        var chunk=new Dictionary<string,TranslationRequestItem>(StringComparer.Ordinal);
        long size=0;
        async Task Flush()
        {
            if(chunk.Count>0)
            {
                await Send(chunk.Values.ToArray(),token).ConfigureAwait(false);
                chunk.Clear();
                size=0;
            }
            progress?.Report(processed);
        }
        foreach(var text in texts)
        {
            token.ThrowIfCancellationRequested();
            var id=CacheId(text);
            if(!Cached(id) && !chunk.ContainsKey(id))
            {
                int length=Encoding.UTF8.GetByteCount(text);
                if(chunk.Count>0 && (chunk.Count>=max || size+length>bytes))
                    await Flush().ConfigureAwait(false);
                chunk.Add(id,Request(text,id));
                size+=length;
            }
            processed++;
        }
        await Flush().ConfigureAwait(false);
        prepared=true;
    }

    private async Task Send(TranslationRequestItem[] requests,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var sentences=new Dictionary<string,CreatorRenPySentence>(StringComparer.Ordinal);
        var outbound=requests.Select(item=>{
            if(item.Kind is not (CreatorRenPySentence.Kind or CreatorRenPyContext.WaitKind))return item;
            var sentence=item.Kind==CreatorRenPyContext.WaitKind
                ? new CreatorRenPySentence(CreatorRenPyContext.PauseMask(item.Text),[],item.Text)
                : CreatorRenPySentence.Create(item.Text);
            sentences.Add(item.Id,sentence);
            return item with {Kind="dialogue",Text=sentence.Masked,ProtectedPlaceholderPrefix=""};
        }).ToArray();
        var expected=requests.ToDictionary(item=>item.Id,StringComparer.Ordinal);
        // Collect only completed items. A partial stream is never treated as
        // a completed batch and a later final response takes precedence.
        var received=new Dictionary<string,string>(StringComparer.Ordinal);
        void Accept(TranslationProviderItem result)
        {
            if(!expected.ContainsKey(result.Id))return;
            var value=sentences.TryGetValue(result.Id,out var sentence)?sentence.Restore(result.Text):result.Text;
            if(value!=null && Valid(result.Id,value))
                lock(received)received[result.Id]=value;
        }
        void Save()
        {
            foreach(var (id,value) in received)
            {
                // Keep a rejected cell for this pass only, so the exporter can report
                // it without resending it. A later export should get a fresh attempt.
                if((format is CreatorFormat.Csv or CreatorFormat.UnityMono) && !CreatorCsv.CanResume(expected[id].Text,value))
                {
                    cache[id]=value;
                    continue;
                }
                var encoded=Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
                journal.Write($"\n{id} {Digest(encoded)} {encoded}");
                cache[id]=value;
            }
            journal.Flush();
        }
        IReadOnlyDictionary<string,string> final;
        try
        {
            final=provider is IStreamingTranslationProvider stream
                ? await stream.TranslateStreamingAsync(outbound,settings,null,Accept,token).ConfigureAwait(false)
                : await provider.TranslateAsync(outbound,settings,null,token).ConfigureAwait(false);
        }
        catch(TranslationProviderException e) when(provider is OfflineTranslationProvider && requests.Length>1 &&
            e.ErrorCode is "INPUT_LIMIT" or "TARGET_LANGUAGE" or "INVALID_RESPONSE")
        {
            // A failed terminal validation can invalidate even a previously
            // streamed item. Only retry smaller groups for the local provider.
            token.ThrowIfCancellationRequested();
            int pivot=requests.Length/2;
            await Send(requests[..pivot],token).ConfigureAwait(false);
            await Send(requests[pivot..],token).ConfigureAwait(false);
            return;
        }
        catch(TranslationProviderException e) when(requests.Length==1 && sentences.Count==1 &&
            e.ErrorCode is "INPUT_LIMIT" or "TARGET_LANGUAGE" or "INVALID_RESPONSE")
        {
            token.ThrowIfCancellationRequested();
            await Send([requests[0] with {Kind="dialogue"}],token).ConfigureAwait(false);
            return;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {
            Save();
            throw;
        }
        var fallback=new List<TranslationRequestItem>();
        foreach(var item in requests)
        {
            final.TryGetValue(item.Id,out var value);
            if(sentences.TryGetValue(item.Id,out var sentence))
            {
                value=sentence.Restore(value??"");
                if(value==null)
                {
                    received.Remove(item.Id);
                    fallback.Add(item with {Kind="dialogue"});
                    continue;
                }
            }
            if(value==null || !Valid(item.Id,value))throw new InvalidDataException("Incomplete translation batch.");
            received[item.Id]=value;
        }
        Save();
        if(fallback.Count>0)await Send(fallback.ToArray(),token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }
}
