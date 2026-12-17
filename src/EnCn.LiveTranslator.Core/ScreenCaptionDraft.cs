using System.IO.Compression;

namespace EnCn.LiveTranslator.App;

// One explicit recording session. Nothing is persisted until the reviewed export.
internal sealed class ScreenCaptionDraft
{
    internal sealed class Row(string key,string value,bool fromPack)
    {
        public string Key {get;}=key;
        public string Value {get;set;}=value;
        public bool Include {get;set;}=true;
        private readonly string initial=value;
        internal bool Reused=>fromPack && Value==initial;
        public override string ToString()=>Key;
    }

    private readonly Dictionary<string,Row> rows=new(StringComparer.Ordinal);
    private readonly string project,source,target;
    internal IReadOnlyCollection<Row> Rows=>rows.Values;
    internal int Skipped {get;private set;}
    internal const int Limit=20000;
    internal static bool ValidName(string name)=>name.Length is >0 and <=60 &&
        name==name.Trim() && name.All(ch=>char.IsLetterOrDigit(ch) || " .-_".Contains(ch)) && name.Any(char.IsLetterOrDigit);

    internal ScreenCaptionDraft(string name,string source,string target)
    {
        if(!ValidName(name) || source==target || source.Length is <2 or >24 || target.Length is <2 or >24)
            throw new InvalidDataException("Invalid caption project or language pair.");
        (project,this.source,this.target)=("OCR-"+name,source,target);
    }

    internal async Task Import(ZipArchive zip,CancellationToken token)
    {
        if(rows.Count!=0)throw new InvalidOperationException();
        var table=await CreatorCaptions.ReadPrevious(zip,project,source,target,token).ConfigureAwait(false);
        if(table==null || table.Count>Limit)throw new InvalidDataException("Caption limit exceeded.");
        foreach(var (key,value) in table.Pairs)rows.Add(key,new(key,value,true));
    }

    internal string? Lookup(string text)=>rows.GetValueOrDefault(CaptionLookup.Normalize(text))?.Value;
    internal static bool ValidValue(string text)=>!string.IsNullOrWhiteSpace(text) &&
        text.Length<=2048 && !text.Any(char.IsControl);
    internal void Observe(string text,string result)
    {
        if(result.Length==0 || result.StartsWith("⚠",StringComparison.Ordinal))return;
        var key=CaptionLookup.Normalize(text);
        if(rows.ContainsKey(key))return;
        var value=CaptionLookup.Normalize(result);
        if(key==value || key.Length is 0 or >512 || key.Any(char.IsControl) ||
           !key.Any(char.IsLetter) || !ValidValue(value) || rows.Count>=Limit){Skipped++;return;}
        rows.Add(key,new(key,value,false));
    }

    internal Task<int> Write(Stream output,string viewer,CancellationToken token)
    {
        var selected=rows.Values.Where(r=>r.Include).ToArray();
        if(selected.Length==0 || selected.Any(r=>!ValidValue(r.Value)))
            throw new InvalidDataException("Check selected captions.");
        var entries=selected.ToDictionary(r=>r.Key,r=>r.Value.Trim(),StringComparer.Ordinal);
        return CreatorCaptions.WriteTable(output,source,target,project,entries,selected.Count(r=>r.Reused),viewer,token);
    }

    internal async Task<int> Save(string path,string? gameDirectory,string viewer,CancellationToken token)
    {
        path=Path.GetFullPath(path);
        if(!path.EndsWith(".zip",StringComparison.OrdinalIgnoreCase) || File.Exists(path)
            || gameDirectory!=null && GameLibrary.Inside(gameDirectory,path))
            throw new IOException("Choose a new ZIP outside the game.");
        for(var folder=Directory.GetParent(path);folder!=null;folder=folder.Parent)
            if(folder.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new IOException("Linked output folder.");
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        bool created=false;
        try
        {
            int count;
            await using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created=true;
                count=await Write(stream,viewer,token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp,path);
            return count;
        }
        finally {if(created && File.Exists(temp))File.Delete(temp);}
    }
}
