using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;

namespace TranslatorLab.App;

internal sealed class GameGlossary
{
    private static readonly ConditionalWeakTable<GlossaryFeed.Pack,GameGlossary> Tables=new();
    private readonly Dictionary<string,GlossaryFeed.Term> _forms=new(StringComparer.OrdinalIgnoreCase);
    private readonly Regex? _matcher;
    private GameGlossary(GlossaryFeed.Pack pack)
    {
        foreach(var (key,row) in pack.Text)
            foreach(var form in row.Aliases.Append(key)) _forms.TryAdd(form,row);
        if(_forms.Count!=0)
            _matcher=new Regex(@"(?<![\w'-])(?:"+string.Join("|",_forms.Keys.OrderByDescending(x=>x.Length).Select(Regex.Escape))+@")(?![\w'+-])",
                RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    }
    private static GameGlossary For(string target)=>Tables.GetValue(GlossaryFeed.Current(target),p=>new(p));
    private static bool English(string source,string target,string text)=>
        (source=="en" || source=="auto" && !text.Any(c=>c>127 && char.IsLetter(c))) && target!="en";

    internal static string Hint(string source,string target,string text,string existing)
    {
        if(!English(source,target,text) || text.IndexOfAny("[]{}<>".ToCharArray())>=0)return existing;
        var table=For(target);
        if(table._matcher==null)return existing;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(Match match in table._matcher.Matches(text))
        {
            if(!seen.Add(match.Value))continue;
            var addition=$"{match.Value} = {table._forms[match.Value].Translation};";
            if(existing.Length+addition.Length+1<=GameTranslationContext.TermCharacters)
                existing=existing.Length==0?addition:existing+" "+addition;
        }
        return existing;
    }

    // Repair only whole labels or single-term content toggles. Never substitute in free prose.
    private static readonly Regex Toggle=new(@"\A(?:(?:do you want to|would you like to) )?(?:enable|disable) (.+?) content[?]?\z",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex Prefix=new(@"\A(?:\{(?:size|color|font)=[^{}\r\n]{1,80}\}|\{[ibu]\})*");
    // These are UI stat annotations on an action, not dialogue. Require an
    // unambiguous owner and direction. Never replace a number, tag or variable.
    private static readonly Regex StatSuffix = new(
        @"\s*\((?:(?<verb>lower|decrease|raise|increase) )?(?<owner>table|client|customer)(?:'s)? happiness(?: (?<change>lose|loss|down|decreases?|up|raise|increases?))?\)(?<tail>(?:\{/[\w]+\})*)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex TranslatedStat = new(
        @"\s*[(（][\p{L} '’]{1,60}[)）](?<tail>(?:\{/[\w]+\})*)\z", RegexOptions.NonBacktracking);

    private static string CorrectChoiceStat(string target,string text,string value)
    {
        var stat = StatSuffix.Match(text);
        if (!stat.Success || stat.Index == 0 || stat.Groups["verb"].Success == stat.Groups["change"].Success)
            return value;
        var output = TranslatedStat.Match(value);
        if (!output.Success || output.Index == 0 || output.Groups["tail"].Value != stat.Groups["tail"].Value)
            return value;
        var table = stat.Groups["owner"].Value.Equals("table",StringComparison.OrdinalIgnoreCase);
        var direction = (stat.Groups["verb"].Value + stat.Groups["change"].Value).ToLowerInvariant();
        var label = target == "zh-TW" ? (table ? "該桌客人滿意度" : "顧客滿意度")
                                       : (table ? "该桌客人满意度" : "顾客满意度");
        var change = direction is "up" or "raise" or "increase" or "increases" ? "上升" : "下降";
        return value[..output.Index] + "（" + label + change + "）" + output.Groups["tail"].Value;
    }

    internal static string Correct(string source,string target,string kind,string text,string value)
    {
        if(kind is not ("dialogue" or "menu" or "ui" or "choice") || text.Length>256 || value.Length>256 ||
            !English(source,target,text))return value;
        if (kind is "menu" or "choice" && target is "zh-CN" or "zh-TW"
            && text.Contains("happiness",StringComparison.OrdinalIgnoreCase) && text.Contains('('))
            value = CorrectChoiceStat(target,text,value);
        var forms=For(target)._forms;
        if(forms.Count==0)return value;
        var prefix=Prefix.Match(text).Value;
        if(!value.StartsWith(prefix,StringComparison.Ordinal))return value;
        var original=text[prefix.Length..].Trim();
        var translated=value[prefix.Length..].Trim();
        var toggle=Toggle.Match(original);
        if(!forms.TryGetValue(toggle.Success?toggle.Groups[1].Value:original,out var row))return value;
        foreach(var wrong in row.Avoid)
        {
            if(!toggle.Success && translated==wrong ||
                toggle.Success && target=="zh-CN" && Regex.IsMatch(translated,
                    @"\A(?:你|您)?(?:想要|想|要|希望|是否)?(?:启用|开启|打开|禁用|关闭)"+Regex.Escape(wrong)+@"(?:内容|情节|场景)(?:吗|么)?[?？。]?\z"))
                return prefix+value[prefix.Length..].Replace(wrong,row.Translation,StringComparison.Ordinal);
        }
        return value;
    }
}

internal sealed partial class TranslationCache
{
    // Called before the cache is shared with any engine or worker.
    internal int RepairGlossary(string source,string target,CancellationToken token)
    {
        var pair=source+'\u001e'+target+'\u001e';
        int count=0;
        foreach(var (key,old) in _entries)
        {
            token.ThrowIfCancellationRequested();
            if(!key.StartsWith(pair,StringComparison.Ordinal) || QualityForKey(key)!=TranslationResultQuality.MachineDraft)continue;
            var parts=key.Split('\u001e');
            if(parts.Length is not (4 or 5))continue;
            var revised=GameGlossary.Correct(source,target,parts[2],parts[^1],old);
            if(old==revised)continue;
            if(count==0)
            {
                try { PreserveRepairJson(Path,File.ReadAllBytes(Path),"glossary-repairs"); }
                catch(IOException) { return 0; }
                catch(UnauthorizedAccessException) { return 0; }
            }
            _entries[key]=revised;
            _mutationVersion++;
            _contentRevision++;
            count++;
        }
        return count;
    }
}
