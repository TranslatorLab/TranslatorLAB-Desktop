using System.Text.RegularExpressions;
using TranslatorLab.Shared;

namespace TranslatorLab.App;

// A Ren'Py stat label can be scanned before interpolation ("Score: [points]")
// and observed only after interpolation ("Score: 42"). The bridge consumes
// numeric UI templates, with doubled literal braces for every style tag.
internal sealed record RuntimeUiCounter(string Source, string Variable, string Template)
{
    private static readonly Regex Style = new(
        @"\{(?:(?<open>[bius])|(?<open>size)=[+-]?[0-9]{1,3}|(?<open>alpha)=(?:0(?:\.[0-9]+)?|1(?:\.0+)?)|(?<open>color|outlinecolor)=#?(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})|/(?<close>[a-z]+))\}",
        RegexOptions.CultureInvariant);
    private static readonly Regex Counter = new(
        @"\A(?<label>[\p{L}][\p{L}\p{M} '’\-]{1,63})[:：] *\p{Sc}?[+-]?(?<slot>\[[A-Za-z_][A-Za-z_0-9]{0,63}\])%?\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex Metric = new(
        @"\A(?<amount>[$€£¥]?(?:[0-9]+(?:[.,][0-9]+)*|\{0\})) +(?<unit>likes?|comments?|tips?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex MetricTag = new(
        @"\{(?:font=[a-zA-Z0-9_ ./\-]+|size=[+-]?[0-9]{1,3}|color=#[0-9a-fA-F]{3,8}|[biu]|/(?:font|size|color|b|i|u))\}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Only replace the trailing unit of a complete counter. Keep the original
    // numeric slot, currency, escaped template braces and style bytes intact.
    internal static string? TranslateMetric(string text,string target)
    {
        if (target is not ("zh-CN" or "zh-TW") || text.Length is < 5 or > 1024
            || !(text.EndsWith("like",StringComparison.OrdinalIgnoreCase) || text.EndsWith("likes",StringComparison.OrdinalIgnoreCase)
                || text.EndsWith("comment",StringComparison.OrdinalIgnoreCase) || text.EndsWith("comments",StringComparison.OrdinalIgnoreCase)
                || text.EndsWith("tip",StringComparison.OrdinalIgnoreCase) || text.EndsWith("tips",StringComparison.OrdinalIgnoreCase))) return null;
        var plain=text.Contains("{0}",StringComparison.Ordinal)
            ? text.Replace("{{","{",StringComparison.Ordinal).Replace("}}","}",StringComparison.Ordinal) : text;
        var match=Metric.Match(MetricTag.Replace(plain,""));
        if (!match.Success) return null;
        string unit=match.Groups["unit"].Value;
        bool currency=char.GetUnicodeCategory(match.Groups["amount"].Value[0])==System.Globalization.UnicodeCategory.CurrencySymbol;
        string? label=unit.ToLowerInvariant() switch
        {
            "like" or "likes" when !currency => target=="zh-CN" ? "个赞" : "個讚",
            "comment" or "comments" when !currency => target=="zh-CN" ? "条评论" : "則留言",
            "tip" or "tips" when currency => target=="zh-CN" ? "打赏" : "打賞",
            _ => null
        };
        if (label==null) return null;
        string result=text[..^unit.Length]+label;
        return RenPyTextProtector.HasSameRenPyControls(text,result) ? result : null;
    }

    internal static RuntimeUiCounter? Create(string source)
    {
        if (source.Length > 512 || !source.Contains('[')) return null;
        var label = Counter.Match(Style.Replace(source, ""));
        if (!label.Success) return null;
        var slot = label.Groups["slot"].Value;
        if (!source.Contains(slot, StringComparison.Ordinal)
            || slot.Contains("name", StringComparison.OrdinalIgnoreCase)
            || label.Groups["label"].Value.EndsWith("name", StringComparison.OrdinalIgnoreCase)) return null;
        var styles = new Stack<string>();
        foreach (Match tag in Style.Matches(source))
        {
            if (tag.Groups["open"].Success) styles.Push(tag.Groups["open"].Value);
            else if (!styles.TryPop(out var open) || open != tag.Groups["close"].Value) return null;
        }
        return styles.Count == 0 && RuntimeTextTemplate.TryCreate(source.Replace(slot, "0"), out var template)
            ? new(source, slot, template) : null;
    }

    internal string? Bind(string translation)
    {
        if (translation.Length > 1024 || translation == Source
            || !RenPyTextProtector.HasSameRenPyControls(Source, translation, checkTemplateTags:true)
            || !RenPyTextProtector.Protect(Source, renPySyntax:true).Tokens.Values.SequenceEqual(
                RenPyTextProtector.Protect(translation, renPySyntax:true).Tokens.Values)) return null;
        var visible = Style.Replace(translation, "").Replace(Variable, "");
        if (!visible.Any(char.IsLetter) || visible.Any(char.IsAsciiDigit)
            || !RuntimeTextTemplate.TryCreate(translation.Replace(Variable, "0"), out var result)
            || !RuntimeTextTemplate.PreservesNumericTemplate(Template, result)
            || !RenPyTextProtector.HasSameRenPyControls(Template, result, checkTemplateTags:true)) return null;
        return result;
    }
}

// Only standalone labels in an identified English menu. Never rewrite
// words inside sentences, speaker names, shortcuts or script parameters.
internal static class EnglishMenuLabel
{
    internal static string? Resolve(string layer,string text,string target)
    {
        if (target is not ("zh-CN" or "zh-TW") || text.Length is <2 or >24) return null;
        bool tw=target=="zh-TW";
        var label=text.ToLowerInvariant() switch
        {
            "save" => tw ? "存檔" : "存档",
            "load" => tw ? "讀檔" : "读档",
            "quick save" => tw ? "快速存檔" : "快速存档",
            "quick load" => tw ? "快速讀檔" : "快速读档",
            "auto" => tw ? "自動" : "自动",
            "display" => tw ? "顯示" : "显示",
            "screen" => tw ? "螢幕" : "屏幕",
            "framerate" or "frame rate" => tw ? "影格率" : "帧率",
            "powersave" or "power save" => tw ? "省電模式" : "省电模式",
            "skip" => tw ? "跳過" : "跳过",
            "prefs" or "preferences" => tw ? "偏好設定" : "偏好设置",
            "yes" => "是",
            "no" => "否",
            "today" => "今天",
            "tomorrow" => "明天",
            "yesterday" => "昨天",
            "well-being" => "身心健康",
            "route" => tw ? "路線" : "路线",
            "routes" => tw ? "路線" : "路线",
            "two routes" => tw ? "兩條路線" : "两条路线",
            "three routes" => tw ? "三條路線" : "三条路线",
            _ => null
        };
        return label!=null && RenPyNativeLanguageContext.TryRead(layer,out var lang,out _)
            && RenPySourceLanguageLayer.LanguageAliases("en").Contains(lang) ? label : null;
    }
}

internal sealed partial class TranslationCoordinator
{
    // Per game, never across catalog versions. Different variables yielding
    // the same display shape are ambiguous even if only one has a translation.
    private Dictionary<string, RuntimeUiCounter?>? _runtimeUiCounters;

    private void IndexRuntimeUiTemplates(IReadOnlyList<CatalogEntry> entries, GameEngineKind engine, CancellationToken token)
    {
        _runtimeUiCounters = null;
        if (engine != GameEngineKind.RenPy || !_cache.UsesRenPySyntax) return;
        var counters = new Dictionary<string,RuntimeUiCounter?>(StringComparer.Ordinal);
        foreach (var row in entries)
        {
            token.ThrowIfCancellationRequested();
            if (row.Kind != "ui" || row.Text.Length > 1024 || row.Text.AsSpan().IndexOfAny(':','：') < 0
                || row.Source.EndsWith("runtime-misses.tsv", StringComparison.OrdinalIgnoreCase)) continue;
            var source = TextIdentity.Canonicalize(row.Text);
            if (row.Context != "compiled-chat" && RuntimeUiCounter.Create(source) is { } counter)
            {
                if (!counters.TryAdd(counter.Template, counter) && counters[counter.Template]?.Source != source)
                    counters[counter.Template] = null;
                continue;
            }
            // A literal number, a name or a calculated expression may render
            // to the same counter. They can veto a match, never supply one.
            int first = source.IndexOf('['), last = source.LastIndexOf(']');
            if (first >= 0 && last > first) source = source[..first] + "0" + source[(last+1)..];
            if (RuntimeTextTemplate.TryCreate(source, out var blocked)) counters[blocked] = null;
        }
        _runtimeUiCounters = counters;
    }

    // Save the actual key used by the existing bridge. Merely reporting a
    // virtual hit here would leave the running game without a display value.
    internal bool TryReuseRuntimeUi(string kind, string layer, string text, CancellationToken token,
        out CachedTranslation hit)
    {
        hit = default;
        if (kind != "ui" || !_cache.UsesRenPySyntax || ConfiguredResultQuality > TranslationResultQuality.MachineDraft
            || layer != NativeIdentityContext("ui") || text.Length > 1024) return false;
        var source = _settings.SourceLanguage;
        var target = _settings.TargetLanguage;
        string? bound=source is "auto" or "en"
            ? EnglishMenuLabel.Resolve(layer,text,target) ?? RuntimeUiCounter.TranslateMetric(text,target) : null;
        if (bound==null)
        {
            if (_runtimeUiCounters is not {Count:>0} counters || text.AsSpan().IndexOfAny(':','：') < 0) return false;
            var template = RuntimeTextSource.Normalize("ui", text);
            if (!counters.TryGetValue(template, out var counter) || counter == null) return false;
            if (!_cache.TryGetEntry(source, target, "ui", layer, counter.Source, out var original)
                || original.Quality < TranslationResultQuality.MachineDraft
                || (bound=counter.Bind(original.Text))==null) return false;
            if (text != template)
            {
                if (!RuntimeTextTemplate.TryApply(template, bound, text, out var rendered)) return false;
                bound = rendered;
            }
        }
        if (!_cache.CanPublishChapterLine(source, target, "ui", layer, text, bound)) return false;
        lock (_focusScheduleGate)
        {
            if (token.IsCancellationRequested || _shutdown.IsCancellationRequested
                || layer != NativeIdentityContext("ui")) return false;
            var update = _cache.Publish(source, target, "ui", layer, text, bound,
                TranslationResultQuality.MachineDraft, replaceEqualQuality:false);
            if (update.StateChanged) ScheduleCacheSave();
            return _cache.TryGetEntry(source, target, "ui", layer, text, out hit);
        }
    }
}
