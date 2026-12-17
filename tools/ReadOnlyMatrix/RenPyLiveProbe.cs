using EnCn.LiveTranslator.App;

internal static class RenPyLiveProbe
{
    // Compare each evidence class independently. An unrelated script literal
    // must not mask a missing structured line. Do not log paths or raw text.
    internal static async Task<object> CompareProject(string root,CancellationToken token)
    {
        var scan=await CreatorRenPy.ScanProjectAsync(root,token);
        var keys=scan.Lines.Keys.Select(TextIdentity.Canonicalize).ToHashSet(StringComparer.Ordinal);
        var rows=new List<CatalogEntry>();
        new GameTextCatalogScanner().ScanRenPy(root,Path.Combine(root,"game"),rows,token);
        var gaps=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
        // Normalized equality is useful for live indexing. A native
        // string table may still require the exact pre-normalization key.
        var trimmed=scan.Lines.Keys.Where(x=>x.Length!=x.Trim().Length || x.Contains('\r'))
            .Select(x=>x.ReplaceLineEndings("\n").Trim()).ToHashSet(StringComparer.Ordinal);
        int boundaryOnly=0;
        var variants=new Dictionary<string,HashSet<string>>(StringComparer.Ordinal);
        int examined=0;
        foreach(var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var category=row.Context switch
            {
                "compiled-ast"=>"ast",
                "compiled-marked"=>"marked",
                _ when row.Source.EndsWith(".rpy",StringComparison.OrdinalIgnoreCase)=>"source",
                _=>null
            };
            if(category==null)continue;
            examined++;
            var key=TextIdentity.Canonicalize(row.Text);
            if(scan.Lines.ContainsKey(row.Text))continue;
            if(keys.Contains(key) && trimmed.Contains(row.Text)){boundaryOnly++;continue;}
            string label=category+"-"+row.Kind;
            if(keys.Contains(key))
            {
                if(!variants.TryGetValue(label,out var forms))variants[label]=forms=new(StringComparer.Ordinal);
                forms.Add(row.Text);
                continue;
            }
            if(!gaps.TryGetValue(label,out var set))gaps[label]=set=new(StringComparer.Ordinal);
            set.Add(key);
        }
        return new {creator=keys.Count,examined,missing=gaps.ToDictionary(item=>item.Key,item=>item.Value.Count),
            boundaryOnly,normalizedOnly=variants.ToDictionary(item=>item.Key,item=>item.Value.Count)};
    }

    // Exercise the production source + compiled archive scanner. No runtime
    // misses, user caches, ordinary documents, game execution or model calls.
    internal static object Verify(string root,CancellationToken token)
    {
        var rows=new List<CatalogEntry>();
        var scanner=new GameTextCatalogScanner();
        scanner.ScanRenPy(root,Path.Combine(root,"game"),rows,token);
        var marked=rows.Where(r=>r.Context=="compiled-marked").Select(r=>r.Text).ToHashSet(StringComparer.Ordinal);
        var typed=rows.Where(r=>r.Context=="compiled-ast").Distinct().ToList();
        var numbered=typed.Where(r=>r.Node.StartsWith("line:",StringComparison.Ordinal)).ToList();
        int matched=0,unresolved=0,wrong=0;
        int source=0,dialogue=0,menu=0,ui=0,archived=0,checkedAnchors=0;
        var bySource=new List<CatalogEntry>();
        foreach(var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if(!row.Source.EndsWith(".rpy",StringComparison.OrdinalIgnoreCase))continue;
            source++;
            if(row.Source.Contains('!'))archived++;
            if(row.Kind=="dialogue")dialogue++;
            else if(row.Kind=="menu")menu++;
            else if(row.Kind=="ui")ui++;
            else throw new InvalidDataException();
            if(!row.Node.StartsWith("line:") || !int.TryParse(row.Node.AsSpan(5),out var n) || n<1)
                throw new InvalidDataException();
            bySource.Add(row);
        }
        if(bySource.Count>0 || numbered.Count>0)
        {
            var index=new CatalogSourceBatchIndex(rows.Distinct());
            foreach(var row in numbered)
            {
                token.ThrowIfCancellationRequested();
                var relative=row.Source[(row.Source.LastIndexOf('!')+1)..^1];
                string anchor=relative+":"+row.Node[5..]+(row.Kind=="menu"?"#menu:0":"#say");
                if(!index.TryResolveAnchor(row.Kind,row.Text,anchor,out var result)){unresolved++;continue;}
                var actual=result.Batch.Entries[result.Ordinal];
                if(actual.Node==row.Node && actual.Text==TextIdentity.Canonicalize(row.Text) &&
                    actual.Kind==row.Kind && actual.Source==row.Source)matched++;
                else wrong++;
            }
            foreach(var row in bySource)
            {
                token.ThrowIfCancellationRequested();
                var relative=row.Source[(row.Source.LastIndexOf('!')+1)..];
                string anchor=relative+":"+row.Node[5..]+(row.Kind=="menu"?"#menu:0":"#say");
                if(index.TryResolveAnchor(row.Kind,row.Text,anchor,out var result) &&
                   result.Batch.Entries[result.Ordinal].Node==row.Node &&
                   result.Batch.Entries[result.Ordinal].Text==TextIdentity.Canonicalize(row.Text) &&
                   result.Batch.Entries[result.Ordinal].Kind==row.Kind &&
                   result.Batch.Entries[result.Ordinal].Source==row.Source)
                    checkedAnchors++;
            }
        }
        var compiled=new{count=typed.Count,lines=numbered.Count,matched,unresolved,wrong,
            single=typed.Count(r=>r.Text.All(char.IsAsciiLetter)),choices=typed.Count(r=>r.Kind=="menu")};
        return new{compiled,total=rows.Count,marked=marked.Count,source,dialogue,menu,ui,archived,sampled=bySource.Count,checkedAnchors,skipped=scanner.SkippedItemCount};
    }
}
