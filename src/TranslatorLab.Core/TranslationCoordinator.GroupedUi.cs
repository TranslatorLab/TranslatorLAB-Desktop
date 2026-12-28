using System.Globalization;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator
{
    // The grouped worker consumes the display role, never raw expressions
    // or neighbouring source code. Each request row keeps one original ID.
    private OfflineUiPlan PrepareGroupedUi(ChapterLine[] lines, bool choice=false)
    {
        var direct = new Dictionary<string,string>(StringComparer.Ordinal);
        var counters = new List<(int Row, Func<IReadOnlyList<string>, string?> Join)>();
        var texts = new List<string>();
        var contexts = new List<GameTranslationContext>();
        var slots = new List<(int Position, int Index, LocationCodes? Location, string Visible, string Prefix, string Suffix)>();
        for (int i = 0; i < lines.Length; i++)
        {
            var row = lines[i];
            var masked = row.Masked;
            if (!choice && row.Entry.Kind=="ui" && row.Protected.RpgMakerSyntax && row.Markers.Count==0
                && _cache.IsRpgDisplay(_settings.SourceLanguage,_settings.TargetLanguage,row.Source)
                && RpgStatLabel(row.Source, _settings.TargetLanguage) is { } stat)
            {
                direct[i.ToString(CultureInfo.InvariantCulture)]=stat;
                continue;
            }
            if (masked.Length is 0 or >8000 || OfflineTranslationProvider.BadControl(masked)
                || row.Protected.RenPySyntax && !RenPyTextProtector.HasSameRenPyControls(row.Source, row.Source))
                continue;
            if (!choice && row.Entry.Kind == "ui" && row.Protected.RenPySyntax
                && row.Names is not { Count: > 0 } && RenPyUiCounters.IsLayout(row.Source)
                && CommonGameUiTranslations.English(_settings.SourceLanguage)
                && NativeSourceLanguageHint is "" or "en"
                && HyLanguageCatalog.Normalize(_settings.TargetLanguage) is "zh-CN" or "zh-TW")
            {
                counters.Add((i, RenPyUiCounters.Plan(row.Source, row.Protected, label =>
                {
                    texts.Add(label);
                    contexts.Add(new(Kind:CatalogSchedule.Role(row.Entry)));
                }, texts.Count, HyLanguageCatalog.Normalize(_settings.TargetLanguage) == "zh-TW")));
                continue;
            }
            var (start,end) = UiStyleBody(row);
            masked = masked[start..end];
            if (masked.Length is 0 or >1000) continue;
            var visible = ChapterTag.Replace(masked, " ");
            if (row.Entry.Kind=="menu" && row.Names is { Count: >0 } && !visible.Any(char.IsLetter))
            {
                int index=0;
                direct[i.ToString(CultureInfo.InvariantCulture)]=ChapterTag.Replace(row.Masked,_=>row.Markers[index++].Token);
                continue;
            }
            // A variable, wait, style, punctuation or line break on its own
            // has no language to generate. Never send a partial expression.
            if (!visible.Any(char.IsLetter) || visible.AsSpan().IndexOfAny("[]{}") >= 0
                || visible.Contains(row.Protected.PlaceholderPrefix, StringComparison.Ordinal)
                || NativeLine(visible)) continue;

            var location = LocationCodes.Create(masked, _settings.SourceLanguage);
            var input = location?.Masked ?? masked;
            if (input.Length > 1000) continue;
            var kind = choice ? "choice" : CatalogSchedule.Role(row.Entry);
            texts.Add(input);
            contexts.Add(new(Kind:kind,Previous:choice ? ChoiceHistory(row.Entry) : "",
                Terms:kind=="ui" && _cache.IsRpgDisplay(_settings.SourceLanguage,_settings.TargetLanguage,row.Source)
                    ? "rpgm-display-label" : ""));
            slots.Add((texts.Count - 1, i, location, visible, row.Masked[..start], row.Masked[end..]));
        }

        IReadOnlyDictionary<string,string> Restore(IReadOnlyList<string> values)
        {
            if (values.Count != texts.Count)
                throw new InvalidDataException("界面译文数量与请求不符，本批未回填。");
            var result = new Dictionary<string,string>(direct,StringComparer.Ordinal);
            foreach (var (i,index,location,source,prefix,suffix) in slots)
            {
                var value = values[i];
                if (string.IsNullOrWhiteSpace(value) || value.Length > 8000 || OfflineTranslationProvider.BadControl(value))
                    continue;
                if (location != null)
                {
                    if (location.Restore(value) is not {} labeled) continue;
                    value = labeled;
                }
                value = prefix + value + suffix;
                if (value.Length > 8000) continue;
                var row = lines[index];
                var visible = ChapterTag.Replace(value, " ");
                if (!visible.Any(char.IsLetter) || visible.AsSpan().IndexOfAny("[]{}") >= 0
                    || visible.Contains(row.Protected.PlaceholderPrefix, StringComparison.Ordinal)
                    || !UiReserved.Matches(source).Select(m => m.Value).SequenceEqual(UiReserved.Matches(visible).Select(m => m.Value))
                    || !TranslationTargetScript.IsPlausible(visible, _settings.TargetLanguage, row.Entry.Kind == "name"))
                    continue;
                int pos = 0;
                bool valid = true;
                var restored = ChapterTag.Replace(value, match =>
                {
                    if (pos >= row.Markers.Count || row.Markers[pos].Id != match.Value)
                    {
                        valid = false;
                        return "";
                    }
                    return row.Markers[pos++].Token;
                });
                if (valid && pos == row.Markers.Count)
                    result.Add(index.ToString(CultureInfo.InvariantCulture), restored);
            }
            foreach (var (index, join) in counters)
                if (join(values) is { } value)
                    result.Add(index.ToString(CultureInfo.InvariantCulture), value);
            return result;
        }
        return new(new(texts, "", contexts), Restore);
    }

    // Compact database state names encode an engine parameter, a modifier
    // and sometimes a tier. Preserve the tier instead of interpreting M as
    // gender or MAT as the unrelated physical defense attribute.
    internal static string? RpgStatLabel(string text, string language)
    {
        if (language is not ("zh-CN" or "zh-TW") || text.Length>48) return null;
        var match=Regex.Match(text,@"\A(ATK|DEF|MAT|MDF|AGI|LUK|M\.Attack|M\.Defense)(?: *(Up|Down)(?: *\((Small|Medium|Large|S|M|L)\))?)?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        bool tw=language=="zh-TW";
        var stat=match.Groups[1].Value.ToUpperInvariant() switch
        {
            "ATK"=>tw ? "攻擊" : "攻击", "DEF"=>tw ? "防禦" : "防御",
            "MAT" or "M.ATTACK"=>tw ? "魔法攻擊" : "魔法攻击",
            "MDF" or "M.DEFENSE"=>tw ? "魔法防禦" : "魔法防御",
            "AGI"=>"敏捷", _=>tw ? "幸運" : "幸运"
        };
        if (!match.Groups[2].Success) return stat;
        var action=match.Groups[2].Value.Equals("up",StringComparison.OrdinalIgnoreCase) ? "提升" : "降低";
        var tier=match.Groups[3].Value.ToUpperInvariant() switch
        {
            "SMALL" or "S"=>"小", "MEDIUM" or "M"=>"中", "LARGE" or "L"=>"大", _=>""
        };
        return stat+action+(tier.Length>0 ? "（"+tier+"）" : "");
    }

    // Remove only literal, balanced Ren'Py styles that wrap the entire
    // item. Keep variable IDs and every internal marker at its own position.
    // Matching the first and final tag names alone would also strip two
    // independent styled phrases with unstyled words in between.
    private static (int Start,int End) UiStyleBody(ChapterLine row)
    {
        int length = row.Masked.Length;
        var tags = row.Markers;
        if (!row.Protected.RenPySyntax || tags.Count < 2
            || !row.Masked.StartsWith(tags[0].Id, StringComparison.Ordinal)
            || !row.Masked.EndsWith(tags[^1].Id, StringComparison.Ordinal)) return (0,length);
        var stack = new Stack<(int Index,string Name)>();
        var pairs = new Dictionary<int,int>();
        for (int i=0; i<tags.Count; i++)
        {
            if (!row.Protected.Tokens.TryGetValue(tags[i].Token, out var token)
                || !token.StartsWith('{')) continue;
            var opening = UiStyle.Match(token);
            if (opening.Success) stack.Push((i,opening.Groups["name"].Value));
            else if (stack.TryPop(out var previous) && token == "{/" + previous.Name + "}")
                pairs.Add(previous.Index,i);
            else return (0,length);
        }
        if (stack.Count != 0) return (0,length);
        int left=0, right=length;
        for (int i=0; pairs.TryGetValue(i,out var closing) && closing==tags.Count-1-i; i++)
        {
            var body=row.Masked.AsSpan(left,right-left);
            if (!body.StartsWith(tags[i].Id,StringComparison.Ordinal)
                || !body.EndsWith(tags[closing].Id,StringComparison.Ordinal)) break;
            left += tags[i].Id.Length;
            right -= tags[closing].Id.Length;
        }
        return (left,right);
    }

    private static readonly Regex UiStyle = new(
        @"\A\{(?:(?<name>[bius])|(?<name>size)=[+-]?[0-9]{1,3}|(?<name>color)=#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8}))\}\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex UiReserved = new(
        @"__RPT_|ZXV[A-Z]|QX[0-9]+|(?<![A-Za-z0-9])[VＶ][0-9０-９]{3,7}(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
