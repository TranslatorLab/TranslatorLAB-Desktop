using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// One writer per local HTML entry and language pair. Pages only see their
// own translations. Browser storage, dictionaries and provider secrets stay separate.
internal sealed class WebGameTranslation : IAsyncDisposable
{
    private readonly AppSettings settings;
    private readonly string path;
    private readonly FileStream lease;
    private readonly Dictionary<string,string> saved;
    private readonly Dictionary<string,string> known;
    private readonly HashSet<string> catalog;
    private ITranslationProvider? provider;
    private long lastSave;
    private bool dirty;
    private static readonly Regex Variables = new(@"\{(?:#?\d+|[\w.]+)\}|\$\{[^{}]{1,128}\}|%(?:[0-9]+\$)?[sdif]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    internal WebGameCatalog Source {get;}
    internal IReadOnlyDictionary<string,string> Known => known;
    internal int Total => catalog.Count;
    internal int Completed {get; private set;}
    internal int Cached {get;}
    internal string Profile {get;}

    internal static WebGameTranslation Open(AppSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = Path.GetFullPath(settings.GameExecutable);
        if (!WebGameFiles.IsPage(file) || !HyLanguageCatalog.SupportsTarget(settings.TargetLanguage) ||
            settings.SourceLanguage is not ("auto" or "en") || settings.TargetLanguage == "en")
            throw new InvalidOperationException("HTML · Select Auto or English as the source and a different target language.");
        _ = new WebGameFiles(file, false);
        var catalog = WebGameCatalog.Read(file,token);
        return new WebGameTranslation(file,catalog,settings);
    }

    private WebGameTranslation(string file, WebGameCatalog data, AppSettings options)
    {
        settings=options;
        settings.SourceLanguage="en";
        Source=data;
        var id=GameLibrary.Hash(file.ToUpperInvariant());
        var folder=Path.Combine(GameLibrary.Root,"WebGames",id);
        Profile=Path.Combine(folder,"Browser");
        GameLibrary.Guard(Profile);
        path=Path.Combine(folder,"en-"+settings.TargetLanguage+".json");
        GameLibrary.Guard(path);
        var lockPath=path+".lock";
        GameLibrary.Guard(lockPath);
        using (GameLibrary.LockIndex(file))
        {
            Directory.CreateDirectory(folder);
            lease=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        }
        try
        {
            var info=new FileInfo(path);
            if (info.Exists && info.Length > 96L*1024*1024) throw new InvalidDataException("HTML translation cache exceeds the size limit.");
            saved = info.Exists ? JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllBytes(path))
                ?? throw new InvalidDataException("Invalid HTML translation cache.") : new(StringComparer.Ordinal);
            known=new(StringComparer.Ordinal);
            catalog=new(data.Texts,StringComparer.Ordinal);
            if (settings.TargetLanguage == "zh-CN")
                foreach(var (source,translation) in data.Chinese)
                    if (Valid(source,translation)) known[source]=translation;
            foreach(var (source,translation) in saved)
                if (Valid(source,translation)) known.TryAdd(source,translation);
            Cached=Completed=catalog.Count(known.ContainsKey);
        }
        catch {lease.Dispose();throw;}
    }

    internal static bool Valid(string source,string? result) =>
        !string.IsNullOrWhiteSpace(result) && !string.IsNullOrWhiteSpace(source) && source.Length<=6000 &&
        result.Length<=16000 && !result.Contains('\0') && !result.Contains("__RPT_",StringComparison.Ordinal) &&
        !string.Equals(source.Trim(),result.Trim(),StringComparison.Ordinal) &&
        Variables.Matches(source).Select(m=>m.Value).Order(StringComparer.Ordinal)
            .SequenceEqual(Variables.Matches(result).Select(m=>m.Value).Order(StringComparer.Ordinal));

    // The window serializes requests. Pretranslation runs separately, never on
    // two writers for one project. Preserve variables even in partial UI strings.
    internal async Task<IReadOnlyDictionary<string,string>> TranslateAsync(string[] texts,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var need = texts.Where(x=>!string.IsNullOrWhiteSpace(x) && x.Length<=6000 &&
            !x.Contains("__RPT_",StringComparison.Ordinal) && !known.ContainsKey(x)).Distinct(StringComparer.Ordinal).ToArray();
        var cursor=0;
        while(cursor<need.Length)
        {
            token.ThrowIfCancellationRequested();
            var items = new List<TranslationRequestItem>();
            var originals = new Dictionary<string,(string Source,List<string> Slots)>();
            int length=0;
            while(cursor<need.Length && items.Count<20 && length+need[cursor].Length<=10000)
            {
                var text=need[cursor++];
                var slots=new List<string>();
                string input=Variables.Replace(text,m=>{
                    slots.Add(m.Value);
                    return "__RPT_"+slots.Count.ToString("D4",System.Globalization.CultureInfo.InvariantCulture)+"__";
                });
                if (slots.Count>128 || input.Length>8000) continue;
                string id="w"+cursor;
                items.Add(new(id,"ui",input,ProtectedPlaceholderPrefix:slots.Count>0?"__RPT_":""));
                originals[id]=(text,slots);
                length+=input.Length;
            }
            if (items.Count==0) continue;
            provider ??= settings.SessionAdapter is { } adapter
                ? new ApiTranslationProvider(adapter) : new OfflineTranslationProvider(standalone:true);
            var results=await provider.TranslateAsync(items,settings,null,token).ConfigureAwait(false);
            foreach(var (id,text) in results)
            {
                if (!originals.TryGetValue(id,out var row)) continue;
                var value=text;
                for(int i=0;i<row.Slots.Count;i++)
                    value=value.Replace("__RPT_"+(i+1).ToString("D4",System.Globalization.CultureInfo.InvariantCulture)+"__",row.Slots[i],StringComparison.Ordinal);
                if (!Valid(row.Source,value) || !known.TryAdd(row.Source,value)) continue;
                saved[row.Source]=value;
                dirty=true;
                if(catalog.Contains(row.Source)) Completed++;
            }
            if(Environment.TickCount64-lastSave>8000) Save();
        }
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var text in texts) if(known.TryGetValue(text,out var value)) result[text]=value;
        return result;
    }

    internal async Task PretranslateAsync(Action<int,int> report,CancellationToken token)
    {
        report(Completed,Total);
        foreach(var group in Source.Texts.Where(x=>!known.ContainsKey(x)).Chunk(20))
        {
            token.ThrowIfCancellationRequested();
            await TranslateAsync(group,token).ConfigureAwait(false);
            report(Completed,Total);
        }
        Save();
    }

    private void Save()
    {
        if(!dirty) return;
        GameLibrary.Atomic(path,saved);
        dirty=false;
        lastSave=Environment.TickCount64;
    }
    public async ValueTask DisposeAsync()
    {
        try {Save();}
        finally
        {
            lease.Dispose();
            if (provider is IAsyncDisposable disposable) await disposable.DisposeAsync().ConfigureAwait(false);
        }
    }
}
