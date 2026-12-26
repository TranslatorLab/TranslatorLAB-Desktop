namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator
{
    private readonly Dictionary<string,HashSet<string>> _speakerStateDependents = new(StringComparer.OrdinalIgnoreCase);

    private SpeakerNamePolicy.State? DeclaredSpeakerState(string label)
    {
        if (SpeakerNamePolicy.ParseState(label,_settings.TargetLanguage) is not {} state
            || !_speakerLabels.ContainsKey(state.Owner)) return null;
        return state;
    }

    // Resolve the base through its own exact language layer. Never infer the
    // owner from a prefix or split the translated label to recover a name.
    private string? ComposeSpeakerState(string layer,SpeakerNamePolicy.State state)
    {
        var owner=_cache.UniformName(_settings.SourceLanguage,_settings.TargetLanguage,layer,state.Owner);
        if (owner is not {} match || match.Quality<TranslationResultQuality.MachineDraft
            || match.Text.Length>Math.Min(48,state.Owner.Length*3+4)
            || match.Quality==TranslationResultQuality.MachineDraft
                && SpeakerNamePolicy.IsUntranslated(state.Owner,match.Text,_settings.TargetLanguage)) return null;
        return match.Text+state.Suffix;
    }

    private bool TryReuseSpeakerState(string kind,string layer,string label,CancellationToken token,out CachedTranslation hit)
    {
        hit=default;
        if (kind!="name" || !CanReuseLocalRows || !_cache.UsesRenPySyntax
            || DeclaredSpeakerState(label) is not {} state) return false;
        lock (_focusScheduleGate)
        {
            if (token.IsCancellationRequested || _shutdown.IsCancellationRequested || layer!=NativeIdentityContext("name"))
                return false;
            var source=_settings.SourceLanguage;
            var target=_settings.TargetLanguage;
            var value=ComposeSpeakerState(layer,state);
            if (value==null) return false;
            if (_cache.TryGetEntry(source,target,"name",layer,label,out hit)
                && (hit.Quality>TranslationResultQuality.MachineDraft || hit.Text==value)) return true;
            var change=_cache.Publish(source,target,"name",layer,label,value,TranslationResultQuality.MachineDraft,true);
            if (change.StateChanged) ScheduleCacheSave();
            return _cache.TryGetEntry(source,target,"name",layer,label,out hit);
        }
    }

    // Cache notifications run after the write gate is released. Subscribe only
    // after indexing the catalog and use the current value, not a stale payload.
    private void OnSpeakerPublished(CacheTranslationPublication publication)
    {
        if (!publication.IsDisplayable || _shutdown.IsCancellationRequested
            || !publication.Key.Contains("\u001ename\u001e",StringComparison.Ordinal)) return;
        var parts=publication.Key.Split('\u001e');
        if (parts.Length is not (4 or 5) || parts[0]!=_settings.SourceLanguage
            || parts[1]!=_settings.TargetLanguage || parts[2]!="name") return;
        var layer=parts.Length==5 ? parts[3] : "";
        if (layer!=NativeIdentityContext("name")) return;
        var label=parts[^1];
        var token=_shutdown.Token;
        if (_speakerStateDependents.TryGetValue(label,out var states))
            foreach (var state in states) TryReuseSpeakerState("name",layer,state,token,out _);
        RefreshSpeakerUi([label],layer,token);
    }
}
