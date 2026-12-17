using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EnCn.LiveTranslator.App;

// Carry translations only. No old database, event, control or path is imported.
// Hash the whole field before splitting it into model-sized fragments.
internal sealed class RpgMakerReuse(string sourceLanguage,string targetLanguage)
{
    internal const string Entry="TranslatorLAB-rpg.json";
    private const int MaxBytes=64*1024*1024;
    private const int MaxRows=500000;
    private readonly Dictionary<string,string[]> previous=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string[]> current=new(StringComparer.Ordinal);
    internal int Reused { get; private set; }
    internal int Omitted { get; private set; }
    private int size=0;

    internal static string Key(string source) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

    internal string[]? Find(string key)=>previous.GetValueOrDefault(key);

    internal void Record(string key,List<string> parts,bool reused)
    {
        if(parts.Count==0)return;
        if(reused)Reused++;
        if(current.ContainsKey(key))return;
        long bytes=72L+parts.Sum(p=>3L+6L*p.Length);
        if(current.Count>=MaxRows || parts.Count>4096 || bytes>MaxBytes-4096-size)
        {
            Omitted++;
            return;
        }
        current.Add(key,parts.ToArray());
        size+=(int)bytes;
    }

    internal void Load(string path,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var zip=ZipFile.OpenRead(path);
        Load(zip,token);
    }

    internal void Load(ZipArchive zip,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var entries=zip.Entries.Where(e=>e.FullName.Equals(Entry,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if(entries.Length!=1 || entries[0].Length is <=0 or >MaxBytes)
            throw new InvalidDataException("Choose an RPG Maker ZIP exported with TranslatorLAB 1.4.116 or later.");
        using var stream=entries[0].Open();
        var bytes=new byte[(int)entries[0].Length];
        for(int i=0;i<bytes.Length;i+=65536)
        {
            token.ThrowIfCancellationRequested();
            stream.ReadExactly(bytes.AsSpan(i,Math.Min(65536,bytes.Length-i)));
        }
        if(stream.ReadByte()!=-1)throw new InvalidDataException();
        using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=4});
        var root=doc.RootElement;
        if(root.ValueKind!=JsonValueKind.Object || root.EnumerateObject().Count()!=4 ||
           !root.TryGetProperty("format",out var version) || version.ToString()!="rpg-1" ||
           !root.TryGetProperty("source",out var from) || from.ToString()!=sourceLanguage ||
           !root.TryGetProperty("target",out var to) || to.ToString()!=targetLanguage ||
           !root.TryGetProperty("fields",out var fields) || fields.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("Incompatible RPG Maker pack or language pair.");
        foreach(var field in fields.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if(previous.Count>=MaxRows || field.Name.Length!=64 || !field.Name.All(char.IsAsciiHexDigit) ||
                field.Value.ValueKind!=JsonValueKind.Array || field.Value.GetArrayLength() is 0 or >4096)
                throw new InvalidDataException("Invalid RPG Maker translation index.");
            var parts=new List<string>();
            foreach(var value in field.Value.EnumerateArray())
            {
                if(value.ValueKind!=JsonValueKind.String || !CreatorRpgMaker.SafeFragment(value.GetString()!))
                    throw new InvalidDataException("Invalid RPG Maker translation fragment.");
                parts.Add(value.GetString()!);
            }
            if(!previous.TryAdd(field.Name,parts.ToArray()))throw new InvalidDataException("Duplicate RPG Maker field.");
        }
    }

    internal void Write(ZipArchive zip,CancellationToken token,int changes)
    {
        using(var report=new StreamWriter(zip.CreateEntry("TranslatorLAB-report.txt").Open()))
        {
            report.WriteLine($"RPG Maker MV/MZ | {sourceLanguage} -> {targetLanguage} | {changes} changes");
            report.WriteLine("Merge only into a separate copy of the same version. Check dialogue, variables and layout.");
            report.WriteLine($"Reused fields: {Reused}. Fields omitted from reuse index: {Omitted}. Keep this ZIP for the next export.");
        }
        using var output=zip.CreateEntry(Entry,CompressionLevel.Optimal).Open();
        using var writer=new Utf8JsonWriter(output);
        writer.WriteStartObject();
        writer.WriteString("format","rpg-1");
        writer.WriteString("source",sourceLanguage);
        writer.WriteString("target",targetLanguage);
        writer.WriteStartObject("fields");
        foreach(var item in current)
        {
            token.ThrowIfCancellationRequested();
            writer.WriteStartArray(item.Key);
            foreach(var value in item.Value)writer.WriteStringValue(value);
            writer.WriteEndArray();
            if(writer.BytesPending>65536)writer.Flush();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
