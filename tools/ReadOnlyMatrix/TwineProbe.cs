using System.IO.Compression;
using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

internal static class TwineProbe
{
    public static async Task<object> Verify(FileInfo file,CancellationToken token)
    {
        var bytes=await File.ReadAllBytesAsync(file.FullName,token);
        var html=Encoding.UTF8.GetString(bytes);
        var catalog=CreatorTwine.Scan(html,token);
        using var stream=new MemoryStream();
        int seen=0;
        int translated=await CreatorTwine.WriteAsync(bytes,stream,"zh-CN",(s,ct)=>
            Task.FromResult("模拟译文"+(++seen)),token);
        stream.Position=0;
        using var zip=new ZipArchive(stream,ZipArchiveMode.Read);
        using var output=zip.GetEntry("TranslatorLAB-zh-CN.html")!.Open();
        using var copy=new MemoryStream();
        output.CopyTo(copy);
        var result=copy.ToArray();
        int before=Encoding.UTF8.GetByteCount(html.AsSpan(0,catalog.Insert));
        int tail=bytes.Length-before;
        bool preserved=result.AsSpan(0,before).SequenceEqual(bytes.AsSpan(0,before))
            && result.AsSpan(result.Length-tail).SequenceEqual(bytes.AsSpan(before));
        string extra=Encoding.UTF8.GetString(result,before,result.Length-bytes.Length);
        int end=extra.IndexOf("</script>",StringComparison.Ordinal);
        using var json=JsonDocument.Parse(extra[CreatorTwine.Marker.Length..end]);
        int matched=0;
        foreach(var row in json.RootElement.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if(catalog.Lines.Remove(row[0].GetString()!) && row[1].GetString()=="模拟译文"+(matched+1))matched++;
        }
        if(!preserved || seen!=translated || matched!=translated || catalog.Lines.Count!=0)
            throw new InvalidDataException("Twine round trip failed.");
        // The first ZIP uses the legacy report without a source language.
        // Replay with no provider cache. Compare the entire generated HTML.
        using var replay=new MemoryStream();
        int requests=0;
        var again=await CreatorTwine.WriteAsync(bytes,replay,"zh-CN",(s,ct)=>{
            requests++;
            throw new InvalidDataException("Unexpected Twine translation request.");
        },token,source:"en",previous:zip);
        replay.Position=0;
        using var next=new ZipArchive(replay,ZipArchiveMode.Read);
        using var page=next.GetEntry("TranslatorLAB-zh-CN.html")!.Open();
        bool equal=System.Security.Cryptography.SHA256.HashData(result)
            .SequenceEqual(System.Security.Cryptography.SHA256.HashData(page));
        if(!equal || again!=translated)throw new InvalidDataException("Twine replay mismatch.");
        return new{catalog.Passages,catalog.Skipped,translated,matched,preserved,again,requests,equal};
    }
}
