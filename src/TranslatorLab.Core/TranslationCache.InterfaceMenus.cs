namespace TranslatorLab.App;

internal sealed partial class TranslationCache
{
    // Ren'Py textbuttons are scanned as menu but drawn as ordinary Text.
    // Persist the exact, scoped keys only. A copied translation would become
    // stale after a correction, and could shadow an independent UI record.
    private readonly HashSet<string> _interfaceMenus = new(StringComparer.Ordinal);

    private static bool IsInterfaceMenuKey(string key)
    {
        var parts = key.Split('\u001e');
        return parts is [_, _, "menu", _] || parts is [_, _, "menu", var context, _]
            && RenPyNativeLanguageContext.TryRead(context, out _, out var original) && original.Length==0;
    }

    internal bool IndexInterfaceMenus(string source, string target, string layer, IEnumerable<string> buttons)
    {
        var current = buttons.Where(text => text.Length>0 && !text.Contains('\u001e'))
            .Select(text => Key(source,target,"menu",layer,text)).ToHashSet(StringComparer.Ordinal);
        var prefix = Key(source,target,"menu",layer,"");
        lock (_gate)
        {
            var removed = _interfaceMenus.RemoveWhere(key => key.StartsWith(prefix,StringComparison.Ordinal)
                && (layer.Length!=0 || key.Split('\u001e').Length==4) && !current.Contains(key));
            int prior = _interfaceMenus.Count;
            _interfaceMenus.UnionWith(current);
            if (removed==0 && _interfaceMenus.Count==prior) return false;
            _contentRevision++;
            _mutationVersion++;
            return true;
        }
    }

    // A runtime UI observation must use its menu owner's progress identity,
    // or a missing, fictitious second row can remain pending indefinitely.
    internal bool IsInterfaceMenuAlias(string source, string target, string context, string text, out string layer)
    {
        layer = IdentityContext("name",context);
        lock (_gate)
        {
            return _interfaceMenus.Contains(Key(source,target,"menu",layer,text))
                && !_entries.ContainsKey(Key(source,target,"ui",layer,text))
                && (context==layer || !_entries.ContainsKey(Key(source,target,"ui",context,text)));
        }
    }

    // Caller holds _gate. Independent UI keys and shared system translations
    // are resolved first. Never use a choice or a key from a different layer.
    private string InterfaceMenuFallback(string source, string target, string context, string text, string key)
    {
        var layer = IdentityContext("name",context);
        var menu = Key(source,target,"menu",layer,text);
        if (!_interfaceMenus.Contains(menu)) return key;
        var ui = context==layer ? key : Key(source,target,"ui",layer,text);
        if (ui!=key && _entries.ContainsKey(key)) return key;
        if (!_entries.TryGetValue(ui,out var prior)) return menu;
        // Only an explicit machine echo may yield to the button. A human
        // correction can intentionally keep the source spelling.
        if (_qualities.TryGetValue(ui,out var quality) && quality==TranslationResultQuality.MachineDraft
            && target is "zh-CN" or "zh-TW"
            && _entries.TryGetValue(menu,out var translated)
            && translated.Any(c => c is >= '\u3400' and <= '\u9fff')
            && prior.Replace(" ","")==TextIdentity.Canonicalize(text).Replace(" ","")
            && IsSafeOwnedRenPyTranslation(menu,translated))
            return menu;
        return ui;
    }
}
