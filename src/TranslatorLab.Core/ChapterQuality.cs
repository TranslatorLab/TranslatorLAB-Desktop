using System.Text.RegularExpressions;

namespace TranslatorLab.App;

/// <summary>Local review of newly generated drafts. Never rewrites an existing cache entry.</summary>
internal static class ChapterQuality
{
    private static Regex Rule(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static readonly Regex NamedSpeaker = Rule(
        @"(?:^|[.!?] +)(\[[a-z_][a-z_0-9]{0,39}\]) said\b");
    private static readonly Regex EchoedSpeaker = Rule(
        @"(?:^|[。！？.!?] *)(\[[a-z_][a-z_0-9]{0,39}\])( +[她他])[说說]");

    // Only a newly generated Ren'Py line can reach this helper. An explicit
    // "[speaker] said" has one subject. Keep any pronoun after the verb.
    internal static string ReviewSpeaker(string source, string value, string targetLanguage)
    {
        if (targetLanguage is not ("zh-CN" or "zh-TW") || source.Length > 1200 || value.Length > 2400
            || !source.Contains("] said",StringComparison.OrdinalIgnoreCase)
            || !(value.Contains(" 她",StringComparison.Ordinal) || value.Contains(" 他",StringComparison.Ordinal)))
            return value;
        var speaker = NamedSpeaker.Match(source);
        var echo = EchoedSpeaker.Match(value);
        if (!speaker.Success || !echo.Success || speaker.Groups[1].Value != echo.Groups[1].Value
            || speaker.NextMatch().Success || echo.NextMatch().Success) return value;
        var name = speaker.Groups[1].Value;
        if (source.IndexOf(name,StringComparison.Ordinal) != source.LastIndexOf(name,StringComparison.Ordinal)
            || value.IndexOf(name,StringComparison.Ordinal) != value.LastIndexOf(name,StringComparison.Ordinal)) return value;
        return value.Remove(echo.Groups[2].Index,echo.Groups[2].Length);
    }

    // Restrict amount substitutions to a single explicit currency on both sides.
    // Leave ranges, multiple numbers, exchange rates, scaled amounts and markup alone.
    private const string Decimal = @"[0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)?";
    private static readonly Regex Number = Rule(Decimal);
    private static readonly Regex SourceDollars = Rule(@"(?:^|[\s(])\$\s*(" + Decimal + @")(?:$|[!?)，。]|[.,](?:\s|$)|\s+(?:in|for|to|on|of|and|a|per|as|from|at|tip|bill|fine|fee|today|now|each)\b)");
    private static readonly Regex TargetDollars = Rule(@"(?:\$\s*(" + Decimal + @")|(" + Decimal + @")\s*(?:美元|美金))");
    private static readonly Regex Scale = Rule(@"(?:million|billion|trillion|thousand|[千万萬億亿百]|[0-9][kmb]\b|[+\-−~%:/]|[¥￥€£])");
    private static readonly Regex Forget = Rule(@"\bforget (?:that )?(?:this|that|it|this incident|any of this) ever happened\b");
    private static readonly Regex Reversed = Rule(@"忘[记記掉了]?(?:这件事|這件事|这事|這事|这一切|這一切|它)?(?:从未|從未|从来没|從來沒|从来没有|從來沒有)[发發]生[过過]?");
    private static readonly Regex OwedTip = Rule(@"^(?:(?:i )?guess |looks like )?(we|i|you|they) owe (her|him|them|me|you|us) (?:that|a|the) tip[.!]*$");
    private static readonly Regex WrongTip = Rule(@"(?:感[谢謝]|[谢謝][谢謝]|多[谢謝])(?:她|他|他们|他們|我|你|我们|我們)[给給]的(?:那[笔筆])?小[费費]");
    private static readonly Regex GetsTip = Rule(@"\byou (?:get|receive|earn) a (?:nice,? |big,? |juicy |generous )*tip\b");
    private static readonly Regex WrongReceiver = Rule(@"你(?:就)?(?:得|要|必[须須])(?:[给給]|得到)(?:一[笔筆])?(?:丰厚|豐厚|可[观觀])的?(?:奉送|小[费費])");
    private static readonly Regex Juicy = Rule(@"\bjuicy tip\b");
    private static readonly Regex Literal = Rule(@"(?:又大又|又大又很|大而)?多汁的(小[费費])");
    private static readonly Regex DoubleShift = Rule(@"\bwork(?:ed|ing)? (?:a )?double shifts?\b");
    // "I'm done with you" and "I'm not done with you" have opposite intent.
    // Only replace an exact polarity reversal; preserve surrounding punctuation.
    private static readonly Regex DoneWith = Rule(@"^i(?:['’]m| am) done with you[.!…]*$");
    private static readonly Regex NotDone = Rule(@"^我(?:和|跟)你(?:[还還])?[没沒]完([。.!！…]*)$");
    private static readonly Regex Ambiguous = Rule(@"\b(?:never|not|no|unless|pretend|imagine|nobody|nothing|don't|doesn't|won't)\b");

    internal static string Review(string source, string translated, string targetLanguage)
    {
        if (targetLanguage is not ("zh-CN" or "zh-TW") || string.IsNullOrWhiteSpace(translated)
            || string.IsNullOrWhiteSpace(source) || source.Length > 1200 || translated.Length > 2400
            || source.AsSpan().IndexOfAny("[]{}<>\\%\r\n") >= 0 || translated.AsSpan().IndexOfAny("[]{}<>\\%\r\n") >= 0)
            return translated;
        bool tw = targetLanguage == "zh-TW";
        string text = translated;
        if (DoneWith.IsMatch(source.Trim()) && NotDone.IsMatch(text))
            return NotDone.Replace(text, tw ? "就到這裡吧$1" : "就到这里吧$1");
        if (source.Contains('$') && !Scale.IsMatch(source) && !Scale.IsMatch(text)
            && Number.Count(source) == 1 && Number.Count(text) == 1 && source.Count(c => c == '$') == 1
            && SourceDollars.IsMatch(source) && TargetDollars.IsMatch(text))
        {
            var amount = Number.Match(source);
            var other = Number.Match(text);
            if (amount.Value.Replace(",", "") != other.Value.Replace(",", ""))
                text = text[..other.Index] + amount.Value + text[(other.Index + other.Length)..];
        }
        if (source.Contains("ever happened", StringComparison.OrdinalIgnoreCase) && Forget.IsMatch(source)
            && !Ambiguous.IsMatch(source) && Reversed.Count(text) == 1)
            text = Reversed.Replace(text, tw ? "忘掉這件事" : "忘掉这件事");
        if (source.Contains("double shift", StringComparison.OrdinalIgnoreCase) && DoubleShift.IsMatch(source))
            text = text.Replace("加倍工作", tw ? "連上兩班" : "连上两班", StringComparison.Ordinal);
        if (!source.Contains("tip", StringComparison.OrdinalIgnoreCase)) return text;
        if (Juicy.IsMatch(source))
            text = Literal.Replace(text, tw ? "豐厚的$1" : "丰厚的$1");
        if (GetsTip.IsMatch(source) && !Ambiguous.IsMatch(source) && WrongReceiver.Count(text) == 1)
            text = WrongReceiver.Replace(text, tw ? "你就能拿到豐厚的小費" : "你就能拿到丰厚的小费");
        if (WrongTip.IsMatch(text) && OwedTip.Match(source.Trim()) is { Success: true } match)
        {
            string Pronoun(string value) => value.ToLowerInvariant() switch
            {
                "i" or "me" => "我", "we" or "us" => tw ? "我們" : "我们",
                "her" => "她", "him" => "他", "you" => "你", _ => tw ? "他們" : "他们"
            };
            var guess = match.Index == match.Groups[1].Index ? "" : tw ? "看來" : "看来";
            var pay = tw ? "得給" : "得给";
            var tip = tw ? "小費" : "小费";
            var ending = source.TrimEnd().EndsWith('!') ? "！" : "。";
            text = $"{guess}{Pronoun(match.Groups[1].Value)}{pay}{Pronoun(match.Groups[2].Value)}{tip}{ending}";
        }
        return text;
    }
}
