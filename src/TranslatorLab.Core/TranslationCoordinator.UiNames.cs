using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator
{
    // This is a reverse index of source labels only. Always consult the active
    // project's current name cache, including spelling conflicts and corrections.
    private readonly Dictionary<string,HashSet<string>> _speakerUiAliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _speakerUiStates = new(StringComparer.Ordinal);
    private static readonly Regex SpeakerUiStyle = new(
        @"\A\{(?:(?<tag>[bius])|(?<tag>size)=[+-]?[0-9]{1,3}|(?<tag>color)=#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8}))\}(?<body>.+)\{/\k<tag>\}\z",
        RegexOptions.CultureInvariant);

    // A short sight/hearing caption is a grammatical template, not an
    // arbitrary sentence. Never substitute a bare UI word inside other prose.
    private static readonly Regex ViewLabel = new(
        @"\A(?:(?<lead>[A-Za-z '’-]{2,64}|\?{1,4})(?<sep> [·—] ))?what (?<name>[A-Za-z '’-]{2,64}) (?<verb>sees|hears|thinks|knows|says)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly record struct UiLabel(string Name,string Before,string After,string? Lead=null);

    private UiLabel? UiBinding(string text)
    {
        if (UiSpeaker(text,out int offset) is {} exact)
            return new(exact,text[..offset],text[(offset+exact.Length)..]);
        if (_speakerLabels.Count==0 || text.Length is < 6 or > 156
            || !SpeakerNamePolicy.ChineseTarget(_settings.SourceLanguage,_settings.TargetLanguage)) return null;
        bool tw=_settings.TargetLanguage=="zh-TW";
        if (text.StartsWith("what ",StringComparison.OrdinalIgnoreCase)
            || text.Contains(" · ",StringComparison.Ordinal) || text.Contains(" — ",StringComparison.Ordinal))
        {
            var match=ViewLabel.Match(text);
            if (!match.Success || UiSpeaker(match.Groups["name"].Value,out _) is not {} subject) return null;
            var lead=match.Groups["lead"].Value;
            var person=lead.Length!=0 && lead[0]!='?';
            if (person && UiSpeaker(lead,out _)==null) return null;
            var suffix=match.Groups["verb"].Value.ToLowerInvariant() switch
            {
                "sees" => tw ? "所見" : "所见",
                "hears" => tw ? "所聽到的" : "所听到的",
                "knows" => "所知",
                "says" => tw ? "所說的話" : "所说的话",
                _ => "所想"
            };
            return new(subject,(person ? "" : lead)+match.Groups["sep"].Value,suffix,person ? lead : null);
        }
        int pos=text.IndexOf(", ",StringComparison.Ordinal);
        if (pos>0
            && text[(pos+2)..].ToLowerInvariant() is "asleep" or "awake"
            && UiSpeaker(text[..pos],out _) is {} owner)
            return new(owner,"",text.EndsWith("asleep",StringComparison.OrdinalIgnoreCase) ? "，熟睡" : "，清醒");
        return null;
    }

    private Dictionary<string,string>? ChoiceNameTerms(IReadOnlyList<CatalogEntry> batch)
    {
        if (_speakerLabels.Count==0 || !_cache.UsesRenPySyntax || !CanReuseLocalRows) return null;
        // Strip English possessives only in the lookup, never in the payload.
        var captions=batch.Where(CatalogChoice.IsChoice)
            .Select(row=>row with { Text=Regex.Replace(row.Text,@"(?<=[A-Za-z])['’]s\b","") }).ToArray();
        if (captions.Length==0 || ResolveChapterSpeakers(captions) is not {} terms) return null;
        foreach (var name in terms.Keys.ToArray())
            if (UiSpeaker(name,out _)==null) terms.Remove(name);
        return terms.Count>0 ? terms : null;
    }

    private string? UiSpeaker(string text, out int offset)
    {
        offset = 0;
        if (text.Length is <2 or >256 || _speakerLabels.Count==0) return null;
        while (text.StartsWith('{'))
        {
            var match=SpeakerUiStyle.Match(text);
            if (!match.Success) return null;
            var body=match.Groups["body"];
            offset+=body.Index;
            text=body.Value;
        }
        if (_speakerUiStates.Contains(text)) return text;
        return _speakerLabels.TryGetValue(text,out var declaration)
            && GameNameTerminology.IsUnambiguousLabel(declaration.Text)
            && EnglishMenuLabel.Resolve(NativeIdentityContext("ui"),text,_settings.TargetLanguage)==null
            ? text : null;
    }

    private void IndexSpeakerUi(IReadOnlyList<CatalogEntry> entries)
    {
        if (_speakerLabels.Count==0 || !_cache.UsesRenPySyntax) return;
        // A state is reusable only if the full label is independently
        // present in the cast or name box, and its owner is a known name.
        foreach (var row in entries)
        {
            if (row.Kind!="name" || row.Text.Length>100 || row.Context is not ("character" or "character-display")
                && !row.Source.EndsWith("runtime-misses.tsv",StringComparison.OrdinalIgnoreCase)) continue;
            var label=TextIdentity.Canonicalize(row.Text);
            var comma=label.IndexOf(", ",StringComparison.Ordinal);
            var owner=comma>0 && label[(comma+2)..].ToLowerInvariant() is "whispering" or "shouting" or "thinking" or "asleep" or "awake"
                ? label[..comma] : SpeakerNamePolicy.ThoughtOwner(label);
            if (owner!=null && !owner.Contains(',') && UiSpeaker(owner,out _)!=null) _speakerUiStates.Add(label);
        }
        foreach (var row in entries)
        {
            if (row.Kind!="ui") continue;
            var source=TextIdentity.Canonicalize(row.Text);
            if (UiBinding(source) is not {} binding) continue;
            void Register(string name)
            {
                if (!_speakerUiAliases.TryGetValue(name,out var labels))
                    _speakerUiAliases[name]=labels=new(StringComparer.Ordinal);
                labels.Add(source);
            }
            Register(binding.Name);
            if (binding.Lead!=null) Register(binding.Lead);
        }
        // Old UI echoes would otherwise count as complete and the bridge
        // would never ask for the corrected spelling.
        RefreshSpeakerUi(_speakerUiAliases.Keys,NativeIdentityContext("ui"),_shutdown.Token);
    }

    private void RefreshSpeakerUi(IEnumerable<string> names,string layer,CancellationToken token)
    {
        if (_speakerUiAliases.Count==0) return;
        foreach (var name in names)
            if (_speakerUiAliases.TryGetValue(name,out var labels))
                foreach (var text in labels) TryReuseUiName("ui",layer,text,token,out _);
    }

    private bool TryReuseUiName(string kind,string layer,string text,CancellationToken token,out CachedTranslation hit)
    {
        hit=default;
        if (kind!="ui" || !_cache.UsesRenPySyntax || !CanReuseLocalRows
            || layer!=NativeIdentityContext("ui") || layer!=NativeIdentityContext("name")
            || UiBinding(text) is not {} binding) return false;
        var source=_settings.SourceLanguage;
        var target=_settings.TargetLanguage;
        lock (_focusScheduleGate)
        {
            if (token.IsCancellationRequested || _shutdown.IsCancellationRequested || layer!=NativeIdentityContext("ui"))
                return false;
            string? Lookup(string name)
            {
                bool state=_speakerUiStates.Contains(name);
                CachedTranslation? candidate=state
                    ? _cache.TryGetEntry(source,target,"name",layer,name,out var exact) ? exact : null
                    : _cache.UniformName(source,target,layer,name);
                if (candidate is not {} match || match.Quality<TranslationResultQuality.MachineDraft
                    || match.Text.Length>Math.Min(32,name.Length*2)
                    || !match.Text.Any(c=>c is >= '\u3400' and <= '\u9fff')
                    || !match.Text.All(c=>c is >= '\u3400' and <= '\u9fff' or '·' or '・'
                        || state && c is '，' or ',' or ' ')) return null;
                return match.Text;
            }
            if (Lookup(binding.Name) is not {} body) return false;
            var lead=binding.Lead==null ? "" : Lookup(binding.Lead);
            if (lead==null) return false;
            var value=lead+binding.Before+body+binding.After;
            // A curated UI label may deliberately differ from a speaker.
            if (_cache.TryGetEntry(source,target,"ui",layer,text,out hit)
                && (hit.Quality>TranslationResultQuality.MachineDraft || hit.Text==value)) return true;
            if (!_cache.CanPublishChapterLine(source,target,"ui",layer,text,value)) return false;
            var change=_cache.Publish(source,target,"ui",layer,text,value,TranslationResultQuality.MachineDraft,true);
            if (change.StateChanged) ScheduleCacheSave();
            return _cache.TryGetEntry(source,target,"ui",layer,text,out hit);
        }
    }
}