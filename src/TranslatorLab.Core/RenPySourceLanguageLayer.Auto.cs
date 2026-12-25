using System.Text;

namespace TranslatorLab.App;

internal sealed partial class RenPySourceLanguageLayer
{
    internal RenPySourceLanguageLayer TextOnlyForExport()
    {
        var result=new RenPySourceLanguageLayer(LanguageName,SourceLanguage,[]) { Strings=Strings,CatalogEntries=CatalogEntries };
        result._originalLocations.UnionWith(_originalLocations);
        result._originalTexts.UnionWith(_originalTexts);
        return result;
    }

    // The exporter still requires a fully reconstructible layer. Live and
    // offline AUTO only need text. No pickle node is converted to source code.
    internal static RenPySourceLanguageLayer? ReadForAuto(string root,string code,string name,CancellationToken token)
    {
        if (!LanguageAliases(code).Contains(name) || RenPyLanguageInventory.IsManagedPath(name)) return null;
        var folder = Path.Combine(root,"tl",name);
        if (Directory.Exists(folder) && (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(Path.Combine(root,"tl")).HasFlag(FileAttributes.ReparsePoint))) return null;
        string Normalize(string path)
        {
            path=path.Replace('\\','/');
            return path.StartsWith("game/",StringComparison.OrdinalIgnoreCase) ? path[5..] : path;
        }
        bool Include(string path)
        {
            var p=Normalize(path);
            return p.StartsWith("tl/"+name+"/",StringComparison.OrdinalIgnoreCase)
                && !IsManaged(p) && (p.EndsWith(".rpy",StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase));
        }
        static bool IsManaged(string p) => RenPyLanguageInventory.IsManagedPath(p);
        var files=new Dictionary<string,(byte[] Data,string File)>(StringComparer.OrdinalIgnoreCase);
        long size=0;
        void Add(string path,byte[] data,string file)
        {
            path=Normalize(path);
            ValidateRelativePath(path);
            if(files.TryGetValue(path,out var old)) size-=old.Data.Length;
            size+=data.Length;
            if(size>MaximumLayerBytes || data.Length>MaximumFileBytes) throw Error("来源语言层过大",file);
            files[path]=(data,file);
        }
        foreach (var archive in Directory.EnumerateFiles(root,"*.rpa").Order(StringComparer.Ordinal))
            foreach (var (path,data) in GameTextCatalogScanner.ReadRenPySourceArchiveFiles(archive,Include,token,true))
                if(data != null) Add(path,data,"game/"+Path.GetFileName(archive)+"!"+path);
        if(Directory.Exists(folder))
            foreach (var path in GameTextCatalogScanner.EnumerateFiles(folder,token))
            {
                var relative=Path.GetRelativePath(root,path).Replace('\\','/');
                if(!Include(relative) || new FileInfo(path).Length>MaximumFileBytes) continue;
                Add(relative,File.ReadAllBytes(path),"game/"+relative);
            }

        var scanner=new GameTextCatalogScanner();
        var layer=new RenPySourceLanguageLayer(name,code,[]);
        var rows=new List<CatalogEntry>();
        var strings=new List<RenPySourceString>();
        var blocks=new List<RenPySourceDialogueBlock>();
        foreach (var (path,(bytes,file)) in files.OrderBy(f=>f.Key,StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if(path.EndsWith(".rpy",StringComparison.OrdinalIgnoreCase))
                {
                    var body=Decode(bytes,file);
                    if(body.StartsWith("# TranslatorLAB",StringComparison.Ordinal)) continue;
                    var single=new RenPySourceLanguageLayer(name,code,[new(path,body,file)]);
                    single.Parse(token,catalogOnly:true);
                    rows.AddRange(single.CatalogEntries);
                    strings.AddRange(single.Strings);
                    blocks.AddRange(single.DialogueBlocks);
                    layer._originalLocations.UnionWith(single._originalLocations);
                    layer._originalTexts.UnionWith(single._originalTexts);
                    continue;
                }
                if(files.ContainsKey(path[..^1])) continue;
                foreach(var r in scanner.CompiledLanguageRows(bytes,file,name,token))
                {
                    if (r.Kind=="ui" ? r.Original==null : r.Kind!="dialogue" || string.IsNullOrEmpty(r.TranslationId)) continue;
                    if(string.IsNullOrWhiteSpace(r.Text) || !IsCompatibleSourceText(r.Text,code)) continue;
                    if(r.Original is { } old)
                    {
                        strings.Add(new(old,r.Text,file,r.Line));
                        layer._originalTexts.Add(old);
                    }
                    rows.Add(new(r.Kind,r.Text,"translate:"+(r.TranslationId ?? (r.Kind=="ui"?"strings":"compiled")),
                        file,r.Line>0 ? "line:"+r.Line : $"pickle@0x{r.Offset:X}"));
                }
            }
            catch(Exception e) when(e is InvalidDataException or EndOfStreamException or DecoderFallbackException)
            {
                // Ignore unsupported files without indexing their code as dialogue.
            }
        }
        var dialogue=rows.Where(r=>r.Kind=="dialogue").Select(r=>r.Text).ToArray();
        var evidence=dialogue.Length>0 ? dialogue : strings.Where(s=>s.Translation!=s.Original).Select(s=>s.Translation).ToArray();
        if (evidence.Length==0 || dialogue.Length==0 && !evidence.Any(t=>t.Length>=16 || t.Any(c=>c is >= '\u3040' and <= '\u30ff')))
            return null;
        var detected=RenPyBaseLanguageProbe.Detect(evidence,token);
        if(detected!=code && (detected!="auto" || !evidence.Any(s=> code=="en" ? s.Count(char.IsAsciiLetter)>=5 :
            s.Any(c=>c is >= '\u3040' and <= '\u30ff')))) return null;
        layer.CatalogEntries=rows;
        layer.Strings=strings.GroupBy(s=>s.Original,StringComparer.Ordinal)
            .Where(g=>g.Select(s=>s.Translation).Distinct().Take(2).Count()==1).Select(g=>g.First()).ToArray();
        layer.DialogueBlocks=blocks.GroupBy(b=>b.Identifier,StringComparer.Ordinal)
            .Where(g=>g.Count()==1).Select(g=>g.First()).ToArray();
        return layer;
    }
}
