namespace TranslatorLab.App;

// Some DLC packs store localized ASTs alongside the base scripts, outside
// tl/<language>. Classify by the engine's language and translation identifiers,
// independent of file names, script alphabet and archive enumeration order.
internal sealed class RenPyCatalogOverlay(RenPySourceLanguageLayer? layer)
{
    private readonly List<CatalogEntry> _embedded=[];
    private readonly List<RenPySourceString> _strings=[];
    private readonly Dictionary<(string File,string Node,string Text),(string Id,string? Alternate)?> _ids=[];
    internal bool HasLayer => layer!=null;
    internal string? Language => layer?.SourceLanguage;

    internal void IndexIds(string file,IReadOnlyList<RenPyCompiledDialogue.Visible> rows)
    {
        foreach (var r in rows)
        {
            if (r.Kind!="dialogue" || r.Language!=null || r.Line<=0 || r.TranslationId is not {Length:>0 and <=256} id)
                continue;
            var key=(file,"line:"+r.Line,Normalize(r.Text));
            if (!_ids.TryAdd(key,(id,r.Alternate)) && _ids[key]?.Id!=id) _ids[key]=null;
        }
    }

    internal void Collect(string file,IReadOnlyList<RenPyCompiledDialogue.Visible> rows,HashSet<string> structured)
    {
        foreach (var r in rows)
        {
            if (r.Language==null) continue;
            // Suppress both halves of old/new in the fallback literal reader.
            structured.Add(r.Text);
            if (r.Original!=null) structured.Add(r.Original);
            if (layer==null || r.Language!=layer.LanguageName || string.IsNullOrWhiteSpace(r.Text)
                || !RenPySourceLanguageLayer.IsCompatibleSourceText(r.Text,layer.SourceLanguage)) continue;
            if (r.Kind=="ui" && r.Original!=null) _strings.Add(new(r.Original,r.Text,file,r.Line));
            else if (r.Kind!="dialogue" || r.TranslationId is not {Length:>0 and <=256}) continue;
            _embedded.Add(new(r.Kind,r.Text,"translate:"+(r.TranslationId ?? "strings"),file,
                r.Line>0 ? "line:"+r.Line : $"pickle@0x{r.Offset:X}"));
        }
    }

    private static string Normalize(string text) => text.Replace("\r\n","\n",StringComparison.Ordinal).Replace('\r','\n').Trim();

    internal void Apply(List<CatalogEntry> originals,ICollection<CatalogEntry> output,CancellationToken token)
    {
        if (layer==null)
        {
            foreach (var row in originals) output.Add(row);
            return;
        }
        var selected=layer.CatalogEntries.Concat(_embedded).ToArray();
        var mapped=layer.Strings.Concat(_strings)
            .Where(s=>!string.IsNullOrWhiteSpace(s.Translation)
                && RenPySourceLanguageLayer.IsCompatibleSourceText(s.Translation,layer.SourceLanguage)
                && RenPyTextProtector.HasSameRenPyControls(s.Original,s.Translation))
            // Distinct keys differing by whitespace can carry unrelated
            // translations. Prefer the exact input key, as the engine does.
            .GroupBy(s=>s.Original,StringComparer.Ordinal)
            .Where(g=>!g.Select(s=>s.Translation).Distinct().Skip(1).Any())
            .ToDictionary(g=>g.Key,g=>g.First().Translation,StringComparer.Ordinal);
        var blocks=selected.Where(e=>e.Kind=="dialogue" && e.Context.StartsWith("translate:",StringComparison.Ordinal))
            .GroupBy(e=>e.Context["translate:".Length..],StringComparer.Ordinal)
            .Where(g=>!g.Select(e=>e.Source).Distinct().Skip(1).Any())
            .ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.Ordinal);
        var consumed=new HashSet<string>(StringComparer.Ordinal);
        var replaced=new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in originals)
        {
            token.ThrowIfCancellationRequested();
            if (row.Kind=="dialogue" && _ids.GetValueOrDefault((row.Source,row.Node,row.Text)) is { } ids
                && (blocks.TryGetValue(ids.Id,out var lines)
                    || ids.Alternate is { Length:>0 and <=256 } other && blocks.TryGetValue(other,out lines)))
            {
                // A single block may expand into multiple sentences. Retain
                // the base position, chapter and order for every sentence.
                consumed.Add(lines[0].Context);
                for (int i=0;i<lines.Length;i++)
                    output.Add(row with {Text=lines[i].Text,StorySequence=row.StorySequence+i});
            }
            else if (row.Kind is "menu" or "name" or "ui" && mapped.TryGetValue(row.Text,out var text))
            {
                output.Add(row with {Text=text});
                replaced.Add(text);
            }
            else if (layer.ShouldKeepBaseEntry(row)) output.Add(row);
        }
        foreach (var row in selected)
        {
            if (row.Kind=="dialogue" && consumed.Contains(row.Context)
                || row.Context=="translate:strings" && replaced.Contains(row.Text)) continue;
            output.Add(row);
        }
    }
}
