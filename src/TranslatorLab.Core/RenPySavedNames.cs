using System.IO.Compression;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Supplied only by a local offline translation session. Generic catalog readers,
// exports, compatibility scans and API translation never open player data.
internal sealed record RenPyNameSources(string? ReplicaData, string? RoamingRenPy)
{
    internal static RenPyNameSources? ForSession(bool offline, bool local, string replica)
    {
        if (!offline || !local) return null;
        var appData=Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return new(replica,string.IsNullOrEmpty(appData) ? null : Path.Combine(appData,"RenPy"));
    }

    // Ren'Py can use the same roaming directory across multiple versions.
    // Prefer the game's own slots (including its managed replica) per field.
    // Only use unanimous fallback values for fields absent in local slots.
    internal void Visit(string game, string? saveDirectory, IReadOnlySet<string> keys,
        Action<IReadOnlyDictionary<string,string>> accept, CancellationToken token)
    {
        if (keys.Count is 0 or >8192) return;
        var local=new HashSet<string>(StringComparer.Ordinal);
        var visited=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var data in new[]{ReplicaData,game})
        {
            if (string.IsNullOrWhiteSpace(data) || !Path.IsPathFullyQualified(data)) continue;
            var folder=Path.Combine(data,"saves");
            if (!visited.Add(folder)) continue;
            foreach (var snapshot in Snapshots(folder,keys,token))
            {
                local.UnionWith(snapshot.Keys);
                accept(snapshot);
            }
        }
        if (local.Count==keys.Count || !ValidDirectory(saveDirectory) ||
            RoamingRenPy==null || !Path.IsPathFullyQualified(RoamingRenPy)) return;
        string shared=Path.Combine(RoamingRenPy,saveDirectory!);
        if (!visited.Add(shared)) return;
        var missing=keys.Except(local,StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var agreed=new Dictionary<string,string?>(StringComparer.Ordinal);
        var copies=Snapshots(shared,missing,token);
        foreach (var snapshot in copies)
            foreach (var (key,value) in snapshot)
                if (!agreed.TryAdd(key,value) && agreed[key]!=value) agreed[key]=null;
        foreach (var snapshot in copies)
        {
            foreach (var key in snapshot.Keys.ToArray())
                if (agreed[key]==null) snapshot.Remove(key);
            if (snapshot.Count>0) accept(snapshot);
        }
    }

    internal static bool ValidDirectory(string? value) =>
        value is {Length: >=2 and <=128} && value.Trim()==value &&
        !value.Contains("..",StringComparison.Ordinal) && !value.EndsWith('.') &&
        value[0]!='.' && value.All(c=>char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ' ');

    private static bool Ordinary(FileSystemInfo item) => item.Exists &&
        (item.Attributes & FileAttributes.ReparsePoint)==0;
    private static bool OptionalDataError(Exception e) =>
        e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static List<Dictionary<string,string>> Snapshots(string folder,IReadOnlySet<string> keys,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result=new List<Dictionary<string,string>>();
        try
        {
            var dir=new DirectoryInfo(folder);
            for (var ancestor=dir;ancestor!=null;ancestor=ancestor.Parent)
                if (!Ordinary(ancestor)) return result;
            bool profile=keys.Any(k=>k.StartsWith("persistent.",StringComparison.Ordinal));
            bool slots=keys.Any(k=>!k.StartsWith("persistent.",StringComparison.Ordinal));
            // Keep all I/O local, bounded and read-only. A concurrently written
            // or truncated slot is optional and must not interrupt a game queue.
            var files=dir.EnumerateFiles().Take(4096).Where(f=>Ordinary(f) &&
                (profile && f.Name=="persistent" || slots && f.Extension.Equals(".save",StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(f=>f.Name=="persistent").ThenByDescending(f=>f.LastWriteTimeUtc)
                .ThenBy(f=>f.Name,StringComparer.Ordinal).Take(32);
            int budget=64*1024*1024;
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (budget<=0) break;
                try
                {
                    if (file.Length is <=0 or > 32*1024*1024) continue;
                    var stamp=file.LastWriteTimeUtc;
                    var length=file.Length;
                    bool persistent=file.Name=="persistent";
                    var raw=Read(file.FullName,persistent,ref budget,token);
                    file.Refresh();
                    if (raw==null || !Ordinary(file) || file.Length!=length || file.LastWriteTimeUtc!=stamp) continue;
                    var values=RenPySaveNameReader.Read(raw,keys,persistent,token);
                    if (values.Count>0) result.Add(values);
                }
                catch(Exception e) when (OptionalDataError(e)) { }
            }
        }
        catch(Exception e) when (OptionalDataError(e)) { }
        return result;
    }

    private static byte[]? Read(string path,bool persistent,ref int budget,CancellationToken token)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        int limit=Math.Min(RenPySaveNameReader.MaximumBytes,budget);
        if (persistent)
        {
            using var payload=new ZLibStream(file,CompressionMode.Decompress);
            using var output=new MemoryStream();
            var block=new byte[32768];
            while(true)
            {
                token.ThrowIfCancellationRequested();
                int n=payload.Read(block);
                if (n==0) return output.ToArray();
                budget-=n;
                if (output.Length+n>limit) return null;
                output.Write(block,0,n);
            }
        }
        using var archive=new ZipArchive(file,ZipArchiveMode.Read);
        if (archive.Entries.Count is 0 or >128) return null;
        var logs=archive.Entries.Where(e=>e.FullName=="log").Take(2).ToArray();
        if (logs.Length!=1 || logs[0].Length<=0 || logs[0].Length>limit) return null;
        int size=(int)logs[0].Length;
        budget-=size;
        var bytes=new byte[size];
        using var log=logs[0].Open();
        int start=0;
        while (start<size)
        {
            token.ThrowIfCancellationRequested();
            int n=log.Read(bytes,start,Math.Min(size-start,32768));
            if (n==0) return null;
            start+=n;
        }
        return log.ReadByte()==-1 ? bytes : null;
    }
}

internal static partial class RenPySourceReader
{
    private static readonly Regex SaveSetting=CreatorRenPy.Pattern(@"(?:(?:define|default) +)?config\.save_directory *= *""""");

    internal sealed partial class CharacterDefinitions
    {
        private string? _saveDirectory;
        private bool _ambiguousDirectory;

        internal void SaveDirectory(string? value,string source)
        {
            string file=source[(source.LastIndexOf('!')+1)..].TrimStart('/').Replace('\\','/');
            if (file.StartsWith("game/",StringComparison.OrdinalIgnoreCase)) file=file[5..];
            if (!file.Equals("options.rpy",StringComparison.OrdinalIgnoreCase) &&
                !file.Equals("options.rpyc",StringComparison.OrdinalIgnoreCase)) return;
            if (!RenPyNameSources.ValidDirectory(value) || _saveDirectory!=null && _saveDirectory!=value)
                _ambiguousDirectory=true;
            else _saveDirectory=value;
        }

        private readonly Dictionary<string,string?> _actorReferences = new(StringComparer.Ordinal);

        internal void ResolveSavedNames(RenPyNameSources sources, string game,
            Action<string,string,string> publish, CancellationToken token)
        {
            if (_displayTemplates.Count==0) return;
            // A declared Character("[player]") may itself be interpolated as
            // [actor]. Resolve only that direct, unambiguous display alias.
            string SavedField(Match slot)
            {
                var key=Key(slot.Groups["key"].Value);
                return _actorReferences.TryGetValue(key,out var field) && field!=null &&
                    !field.Contains('(') && !_candidates.ContainsKey(key) && _links.TryGetValue(key,out var aliases) &&
                    aliases.Count==1 && aliases[0]==field ? field : key;
            }
            var keys=new HashSet<string>(StringComparer.Ordinal);
            var templates=new Dictionary<string,List<(Hint Use,Match[] Slots)>>(StringComparer.Ordinal);
            foreach (var use in _displayTemplates.Values)
            {
                token.ThrowIfCancellationRequested();
                var slots=SpeakerSlot.Matches(use.Value).Cast<Match>().ToArray();
                if (slots.Any(s=>s.Value.Contains('('))) continue;
                foreach (var slot in slots) keys.Add(SavedField(slot));
                string first=SavedField(slots[0]);
                if (!templates.TryGetValue(first,out var list)) templates.Add(first,list=[]);
                list.Add((use,slots));
            }
            var emitted=new HashSet<string>(StringComparer.Ordinal);
            // Resolve pairs only within one snapshot. Never join values from
            // different routes or use saved labels as replacements in prose.
            sources.Visit(game,_ambiguousDirectory ? null : _saveDirectory,keys,values=>
            {
                foreach (var key in values.Keys)
                {
                    token.ThrowIfCancellationRequested();
                    if (!templates.TryGetValue(key,out var uses)) continue;
                    foreach (var (use,slots) in uses)
                    {
                        if (emitted.Count>=4096) return;
                        if (slots.Any(s=>!values.TryGetValue(SavedField(s),out var value) ||
                            !UsefulName(value.Trim()))) continue;
                        string label=SpeakerSlot.Replace(use.Value,s=>
                        {
                            string value=values[SavedField(s)].Trim();
                            return s.Groups["flag"].Value=="!c" ? char.ToUpperInvariant(value[0])+value[1..] : value;
                        });
                        if (!UsefulName(label)) continue;
                        foreach (var s in slots)
                        {
                            string value=values[SavedField(s)].Trim();
                            if (emitted.Add(value)) publish(value,use.Source,use.Node);
                        }
                        if (emitted.Add(label)) publish(label,use.Source,use.Node);
                    }
                }
            },token);
        }
    }
}
