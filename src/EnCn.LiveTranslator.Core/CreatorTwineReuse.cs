using System.IO.Compression;
using System.Text.Json;

namespace EnCn.LiveTranslator.App;

internal static partial class CreatorTwine
{
    // Read data only. Never copy any HTML, script or passage from an older story.
    private static Dictionary<string,string> ReadPrevious(ZipArchive zip,string html,string? source,
        string target,HashSet<string> wanted,CancellationToken token)
    {
        byte[] Read(string name,int limit)
        {
            var entries=zip.Entries.Where(e=>e.FullName.Equals(name,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if(entries.Length!=1 || entries[0].Length<=0 || entries[0].Length>limit)
                throw new InvalidDataException("Choose a TranslatorLAB SugarCube ZIP for the same language.");
            using var input=entries[0].Open();
            var bytes=new byte[(int)entries[0].Length];
            for(int i=0;i<bytes.Length;i+=65536)
            {
                token.ThrowIfCancellationRequested();
                input.ReadExactly(bytes.AsSpan(i,Math.Min(bytes.Length-i,65536)));
            }
            if(input.ReadByte()!=-1)throw new InvalidDataException();
            return bytes;
        }

        const string prefix="Source language: ";
        string report=Utf8.GetString(Read("report.txt",65536));
        if(!report.StartsWith($"Twine 2 / SugarCube 2 · {target}\n",StringComparison.Ordinal))
            throw new InvalidDataException("Incompatible story format or target language.");
        foreach(string line in report.Split('\n'))
            if(line.StartsWith(prefix,StringComparison.Ordinal) && line.TrimEnd()!=prefix+source)
                throw new InvalidDataException("Different source language.");

        var page=Read($"TranslatorLAB-{target}.html",2*MaxInput+1024*1024);
        var marker=Utf8.GetBytes(Marker);
        int start=page.AsSpan().IndexOf(marker);
        if(start<0 || start>MaxInput || page.AsSpan(start+marker.Length).IndexOf(marker)>=0)
            throw new InvalidDataException("Missing or duplicate Twine translation table.");
        var old=Story.Match(Utf8.GetString(page,0,start));
        var next=Story.Match(html);
        if(!old.Success || !next.Success)throw new InvalidDataException("Missing Twine story.");
        var a=old.Groups["attrs"].Value;
        var b=next.Groups["attrs"].Value;
        var id=Attr(a,"ifid").Trim();
        if(!id.Equals(Attr(b,"ifid").Trim(),StringComparison.OrdinalIgnoreCase) ||
            id.Length==0 && Attr(a,"name")!=Attr(b,"name"))
            throw new InvalidDataException("The previous ZIP belongs to a different Twine story.");
        start+=marker.Length;
        int length=page.AsSpan(start).IndexOf("</script>"u8);
        if(length<=0 || length>MaxInput)throw new InvalidDataException("Invalid Twine table size.");
        using var doc=JsonDocument.Parse(page.AsMemory(start,length),new JsonDocumentOptions{MaxDepth=2});
        if(doc.RootElement.ValueKind!=JsonValueKind.Array || doc.RootElement.GetArrayLength() is 0 or >200000)
            throw new InvalidDataException("Invalid Twine translation table.");
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var row in doc.RootElement.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if(row.ValueKind!=JsonValueKind.Array || row.GetArrayLength()!=2 ||
               row[0].ValueKind!=JsonValueKind.String || row[1].ValueKind!=JsonValueKind.String)
                throw new InvalidDataException("Invalid Twine translation row.");
            string key=row[0].GetString()!;
            if(!wanted.Contains(key))continue;
            string value=row[1].GetString()!;
            if(string.IsNullOrWhiteSpace(value) || value==key || value.Length>8192 || value.Any(char.IsControl)
                || !result.TryAdd(key,value))throw new InvalidDataException("Invalid or duplicate Twine translation.");
        }
        return result;
    }
}
