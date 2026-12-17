using System.IO.Compression;
using System.Text;

namespace EnCn.LiveTranslator.App;

internal static partial class CreatorCsv
{
    // The current project and the previous pack must agree on what constitutes
    // an unambiguous row, even when a duplicate has an empty translation.
    private sealed class Ambiguity
    {
        private readonly HashSet<string> duplicateKeys=new(StringComparer.Ordinal);
        private readonly HashSet<long> duplicateIds=new();
        private readonly Layout layout;

        internal Ambiguity(List<Row> rows,Layout layout,CancellationToken token)
        {
            this.layout=layout;
            var keys=new HashSet<string>(StringComparer.Ordinal);
            var ids=new HashSet<long>();
            foreach(var row in rows.Skip(1))
            {
                token.ThrowIfCancellationRequested();
                var f=row.Fields;
                if(f.Length!=rows[0].Fields.Length)continue;
                var key=f[layout.Key].Value.Trim();
                if(!keys.Add(key))duplicateKeys.Add(key);
                if(layout.Id>=0 && long.TryParse(f[layout.Id].Value,out var id) && !ids.Add(id))
                    duplicateIds.Add(id);
            }
        }

        internal bool Contains(Field[] fields)
        {
            var key=fields[layout.Key].Value.Trim();
            return key.Length==0 || duplicateKeys.Contains(key) || (layout.Id>=0 &&
                (!long.TryParse(fields[layout.Id].Value,out var id) || id==0 || duplicateIds.Contains(id)));
        }
    }

    private sealed record OldCell(string Source,string Translation,string? Id);

    internal static bool ValidTranslation(string source,string result) =>
        Safe(result) && result.Trim()!=source.Trim() && !result.Contains("__RPT_",StringComparison.Ordinal) &&
        Tokens.Replace(result,"").Any(char.IsLetter) &&
        Tokens.Matches(source.Trim()).Select(m=>m.Value).SequenceEqual(
            Tokens.Matches(result.Trim()).Select(m=>m.Value));

    // Only plain positive game stats. Never write the leading plus to a new spreadsheet cell.
    private static readonly System.Text.RegularExpressions.Regex Bonus=new(
        @"\A(\+(?:[0-9]{1,6}|\{[a-zA-Z_][a-zA-Z_0-9]{0,39}\}) +)\p{L}(?:[\p{L}\p{M}\p{N} .,!?'’。！？、，]| \+[0-9]{1,6})*\z",
        System.Text.RegularExpressions.RegexOptions.NonBacktracking|System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string BonusPrefix(string value)=>value.Length<=16384 && value.StartsWith('+')
        ?Bonus.Match(value).Groups[1].Value:"";

    private static bool ValidBonus(string source,string result)
    {
        string prefix=BonusPrefix(source);
        if(prefix.Length==0 || !ValidTranslation(source[prefix.Length..],result))return false;
        static IEnumerable<string> Amounts(string text)=>System.Text.RegularExpressions.Regex.Matches(text,@"\+[0-9]+").Select(m=>m.Value);
        return Amounts(source[prefix.Length..]).SequenceEqual(Amounts(result));
    }

    // Reuse only literal messages with the same original CSV, key and bonus prefix.
    // No previous configuration or code is copied.
    private sealed class PriorTables
    {
        private readonly ZipArchive archive;
        private IReadOnlyDictionary<string,string>? bonusValues;
        private readonly Dictionary<string,ZipArchiveEntry> entries=new(StringComparer.OrdinalIgnoreCase);

        internal PriorTables(ZipArchive zip,IEnumerable<string> files)
        {
            archive=zip;
            var names=files.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            long total=0;
            foreach(var entry in zip.Entries)
            {
                if(!names.Contains(entry.FullName))continue;
                if(entry.Length is <=0 or >32*1024*1024 || (total+=entry.Length)>128*1024*1024 ||
                   !entries.TryAdd(entry.FullName,entry))
                    throw new InvalidDataException("Duplicate or oversized CSV in the previous ZIP.");
            }
            if(entries.Count==0)throw new InvalidDataException("Choose a ZIP with a matching CSV file name.");
        }

        internal Dictionary<string,OldCell>? Read(string name,Layout current,HyLanguage target,CancellationToken token)
        {
            if(!entries.TryGetValue(name,out var entry))return null;
            using var stream=entry.Open();
            var bytes=new byte[(int)entry.Length];
            for(int i=0;i<bytes.Length;i+=65536)
            {
                token.ThrowIfCancellationRequested();
                stream.ReadExactly(bytes.AsSpan(i,Math.Min(65536,bytes.Length-i)));
            }
            if(stream.ReadByte()!=-1)throw new InvalidDataException();
            string text=Utf8.GetString(bytes.AsSpan(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)?3:0));
            if(text.Contains('\0'))throw new InvalidDataException("Invalid previous CSV.");
            var rows=Parse(text,DetectSeparator(text),token);
            var width=rows[0].Fields.Length;
            var old=Identify(rows[0].Fields,current.Source,target);
            if(old.To>=width || current.Unity!=old.Unity || (current.Id>=0)!=(old.Id>=0))
                throw new InvalidDataException("Previous CSV has a different schema or language pair.");

            var ambiguous=new Ambiguity(rows,old,token);
            var result=new Dictionary<string,OldCell>(StringComparer.Ordinal);
            foreach(var row in rows.Skip(1))
            {
                token.ThrowIfCancellationRequested();
                var f=row.Fields;
                if(f.Length!=width)continue;
                var key=f[old.Key].Value;
                if(ambiguous.Contains(f))continue;
                string? rawId=old.Id>=0 ? f[old.Id].Value : null;
                string source=f[old.From].Value,value=f[old.To].Value;
                if(!old.Unity && value.Length==0 && BonusPrefix(source) is {Length:>0} prefix)
                {
                    bonusValues??=GodotCompiledCatalog.PreviousPo(archive,target.Code,token);
                    if(bonusValues.TryGetValue(key,out var textValue) && textValue.StartsWith(prefix,StringComparison.Ordinal)
                        && ValidBonus(source,textValue[prefix.Length..]))
                        result.Add(key,new(source,textValue[prefix.Length..],rawId));
                }
                else if(Prepare(source)!=null && ValidTranslation(source,value))
                    result.Add(key,new(source,value,rawId));
            }
            return result;
        }
    }
}
