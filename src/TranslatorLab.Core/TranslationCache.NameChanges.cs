namespace TranslatorLab.App;

internal sealed partial class TranslationCache
{
    internal readonly object NameCommitGate=new();
    internal NameLinks? LinkedNames { get; set; }

    internal string VerifiedQuestion(string key,NameLinks.Row row,string text)
    {
        if (row.Questions==null) return "";
        lock (_gate)
        {
            var review=_choiceReviews.GetValueOrDefault(ChoiceDigest(key));
            return row.Questions.FirstOrDefault(p=>ChoiceDigest(p+"\0"+text)==review)??"";
        }
    }

    internal sealed partial class CorrectionSession
    {
        internal NameLinks? Links { get; set; }
        private sealed record Change(string Key,string Value,string? Stamp,string? Review);

        // An edit is rare. Walk the snapshot once, including branch-specific
        // keys, but only allow exact catalog rows in this project's language.
        private List<Change> Follow(string key,string oldName,string newName,
            IEnumerable<KeyValuePair<string,string>> entries,Func<string,TranslationResultQuality> quality,
            Func<string,string?> review,CancellationToken token)
        {
            var edits=new List<Change>();
            if (!_renPy || Links is not {} links || !NameLinks.SafeLabel(oldName) || !NameLinks.SafeLabel(newName)) return edits;
            var owner=key.Split('\u001e');
            if (owner.Length is not (4 or 5) || owner[2]!="name" || owner[0]!=links.Language || owner[1]!=links.Target
                || (owner.Length==5 ? owner[3] : "")!=links.Layer || !links.Eligible(owner[^1])) return edits;
            var name=owner[^1];
            var prefix=links.Language+"\u001e"+links.Target+"\u001e";
            var candidates=new List<(string Key,string Source,string Value,NameLinks.Row Row,int Count)>();
            var overlapping=new HashSet<string>(StringComparer.Ordinal);
            foreach (var (id,translation) in entries)
            {
                token.ThrowIfCancellationRequested();
                if (id==key || !id.StartsWith(prefix,StringComparison.Ordinal)) continue;
                var p=id.Split('\u001e');
                if (p.Length is not (4 or 5) || p[2] is not ("name" or "ui" or "dialogue" or "menu")) continue;
                if (p[2]!="name" && !links.Rows.ContainsKey((p[2],p[^1]))) continue;
                var context=p.Length==5 ? p[3] : "";
                if (IdentityContext("name",context)!=links.Layer || p[2] is "name" or "ui" && context!=links.Layer) continue;
                if (p[2]=="name" && links.Eligible(p[^1]))
                {
                    if (string.Equals(p[^1],name,StringComparison.OrdinalIgnoreCase))
                    {
                        if (translation!=oldName || quality(id)!=TranslationResultQuality.MachineDraft) return [];
                        edits.Add(new(id,newName,null,null));
                    }
                    else if (translation==oldName || translation==newName) return [];
                    else if (translation.Contains(oldName,StringComparison.Ordinal)) overlapping.Add(translation);
                    continue;
                }
                if (!links.Rows.TryGetValue((p[2],p[^1]),out var row) || !row.Counts.TryGetValue(name,out int count)
                    || quality(id)!=TranslationResultQuality.MachineDraft) continue;
                candidates.Add((id,p[^1],translation,row,count));
            }
            foreach (var (id,source,value,row,count) in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (overlapping.Any(longer=>value.Contains(longer,StringComparison.Ordinal))
                    || NameLinks.Rewrite(source,value,name,count,oldName,newName) is not {} updated
                    || HasDefiniteDraftError(links.Language,links.Target,id.Split('\u001e')[2],source,updated)
                    || HasWrongLanguage(id,updated,TranslationResultQuality.MachineDraft)) continue;
                string? stamp=null, next=null;
                if (row.Questions!=null)
                {
                    var digest=ChoiceDigest(id);
                    var current=review(digest);
                    if (current!=null && row.Questions.FirstOrDefault(q=>ChoiceDigest(q+"\0"+value)==current) is {} previous)
                    {
                        stamp=digest;
                        next=ChoiceDigest(previous+"\0"+updated);
                    }
                }
                edits.Add(new(id,updated,stamp,next));
            }
            return edits;
        }
    }
}

internal sealed partial class TranslationProgressTracker
{
    internal void SetNameLinks(NameLinks links) => _corrections.Links=links;
}

internal sealed partial class TranslationCoordinator
{
    private void IndexNameLinks(IReadOnlyList<CatalogEntry> entries,CancellationToken token)
    {
        if (!CanReuseLocalRows || !_cache.UsesRenPySyntax || _speakerLabels.Count==0) return;
        var layer=NativeIdentityContext("name");
        var links=new NameLinks(_speakerLabels.Keys,_settings.SourceLanguage,_settings.TargetLanguage,layer);
        foreach (var row in entries)
        {
            token.ThrowIfCancellationRequested();
            if (row.Kind is "dialogue" or "menu") links.Add(row.Kind,row.Text,ChoiceHistory(row));
        }
        foreach (var label in _speakerUiStates) links.Add("name",label);
        foreach (var list in _speakerUiAliases.Values)
            foreach (var label in list) links.Add("ui",label);
        _progress.SetNameLinks(links);
        _cache.LinkedNames=links;
        bool changed=false;
        foreach (var ((kind,text),row) in links.Rows)
        {
            token.ThrowIfCancellationRequested();
            if (kind is not ("dialogue" or "menu")
                || !ChapterHit(kind,layer,text,out var hit) || hit.Quality!=TranslationResultQuality.MachineDraft) continue;
            var fixedText=links.RestoreEcho(kind,text,hit.Text,_cache);
            if (fixedText==hit.Text) continue;
            var key=TranslationCache.Key(links.Language,links.Target,kind,layer,text);
            var previous=_cache.VerifiedQuestion(key,row,hit.Text);
            changed|=_cache.Publish(links.Language,links.Target,kind,layer,text,fixedText,
                TranslationResultQuality.MachineDraft,true,previous).StateChanged;
        }
        if (changed) ScheduleCacheSave();
    }
}
