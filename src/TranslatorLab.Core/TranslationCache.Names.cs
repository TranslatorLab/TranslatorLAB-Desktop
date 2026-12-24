using System.Globalization;
using System.Text;

namespace TranslatorLab.App;

// This index belongs to one game cache. Its durable rows use the separate
// "name" namespace in the same atomic snapshot as the bridge, never a UI key.
internal sealed partial class TranslationCache
{
    private readonly Dictionary<string, HashSet<string>> _characterNames = new(StringComparer.Ordinal);

    private static string? NameGroup(string key)
    {
        if (!key.Contains("\u001ename\u001e", StringComparison.Ordinal)) return null;
        var parts = key.Split('\u001e');
        if (parts.Length is not (4 or 5) || parts[2] != "name" || !SimpleLabel(parts[^1])) return null;
        // Fold spelling only. Never fold a source language layer (base64 is case sensitive).
        return key[..^parts[^1].Length] + parts[^1].ToUpperInvariant();
    }

    private void IndexName(string key, bool remove = false)
    {
        if (NameGroup(key) is not { } group) return;
        if (!_characterNames.TryGetValue(group, out var keys))
        {
            if (remove) return;
            _characterNames[group] = keys = new(StringComparer.Ordinal);
        }
        if (remove)
        {
            keys.Remove(key);
            if (keys.Count == 0) _characterNames.Remove(group);
        }
        else keys.Add(key);
    }

    private void RecallCharacter(string source, string target, string kind, string context, string text)
    {
        if (kind != "name") return;
        var key = Key(source, target, kind, context, text);
        if (NameGroup(key) is not { } group) return;
        CachedTranslation? match = null;
        lock (_gate)
        {
            if (_entries.ContainsKey(key) || !_characterNames.TryGetValue(group, out var keys)) return;
            foreach (var candidate in keys)
            {
                if (!_entries.TryGetValue(candidate, out var value) || !SimpleLabel(value)
                    || !IsSafeOwnedRenPyTranslation(candidate, value)) continue;
                if (match is { } prior && prior.Text != value) return;
                match = new(value, TranslationResultQuality.MachineDraft);
            }
        }
        // The game reads exact keys, so materialize an unambiguous alias on demand.
        if (match is { } found) Publish(source, target, kind, context, text, found.Text, found.Quality, false);
    }

    // Unlike name-box lookup, a conflict in *any* spelling prevents using a
    // name as a mandatory term in prose. Never scan unrelated games or languages.
    internal CachedTranslation? UniformName(string source, string target, string layer, string text)
    {
        var group = NameGroup(Key(source,target,"name",layer,text));
        if (group == null) return null;
        lock (_gate)
        {
            if (!_characterNames.TryGetValue(group,out var keys)) return null;
            CachedTranslation? found = null;
            foreach (var key in keys)
            {
                if (!_entries.TryGetValue(key,out var value) || !SimpleLabel(value)
                    || !IsSafeOwnedRenPyTranslation(key,value) || found is { } f && f.Text != value) return null;
                found = new(value,QualityForKey(key));
            }
            return found;
        }
    }

    internal static bool SimpleLabel(string text)
    {
        if (text.Length is 0 or > 96 || !text.Any(char.IsLetter)) return false;
        return text.EnumerateRunes().All(r => Rune.IsLetterOrDigit(r)
            || Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            || r.Value is ' ' or '-' or '\'' or '’' or '.' or '·' or '・' or 0x200c or 0x200d);
    }

    // Short labels sometimes acquire an entire previous turn. A length
    // difference alone is never evidence, especially across writing systems.
    internal static bool LeakedLine(string key, string value, TranslationResultQuality quality)
    {
        if (quality != TranslationResultQuality.MachineDraft || value.Length < 12
            || !key.Contains("\u001eui\u001e", StringComparison.Ordinal)
                && !key.Contains("\u001ename\u001e", StringComparison.Ordinal)) return false;
        var parts = key.Split('\u001e');
        if (parts.Length is not (4 or 5) || parts[2] is not ("name" or "ui")) return false;
        var label = parts[^1].Trim();
        if (!SimpleLabel(label) || label.Length > 40 || label.Count(c => c == ' ') > 3) return false;
        var split = value.IndexOfAny([':', '：', '\n', '﹕']);
        if (split < 0 && parts[2] == "name")
            return value.Length >= Math.Max(18, label.Length * 3)
                && value.IndexOfAny(['。','！','？','!','?','…','।','؟','۔','։','｡']) >= 0;
        if (split < 1 || !SimpleLabel(value[..split].Trim())) return false;
        var tail = value[(split + 1)..].Trim();
        return tail.Length >= Math.Max(10, label.Length * 2)
            && tail.IndexOfAny(['。','！','？','!','?','…','.', '।','؟','۔','։','｡']) >= 0
            && (parts[2] == "name" || tail.Length >= 16 && label.IndexOf(' ') < 0);
    }

    private static int QuarantineLeakedLines(CacheDocument document, string path,
        RenPyNativeTranslationStore? native, byte[]? original, byte[]? legacy)
    {
        var rejected = document.Entries.Where(p => LeakedLine(p.Key, p.Value,
            document.Qualities.GetValueOrDefault(p.Key, TranslationResultQuality.CodexFinal)))
            .Select(p => p.Key).ToArray();
        if (rejected.Length == 0) return 0;
        if (original != null) PreserveRepairJson(path, original, "label-repairs");
        if (legacy != null) PreserveRepairJson(path, legacy, "label-repairs");
        native?.PreserveBeforeLanguageRepair();
        foreach (var key in rejected)
        {
            document.Entries.Remove(key);
            document.Qualities.Remove(key);
        }
        document.Revision++;
        document.RequiresSave = true;
        return rejected.Length;
    }
}
