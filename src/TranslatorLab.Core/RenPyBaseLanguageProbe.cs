using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Inspect the original story only. Language names, translated UI and player
// history are not evidence of what language the author wrote the dialogue in.
internal static class RenPyBaseLanguageProbe
{
    private const int MaximumLines = 1024;
    private static readonly Regex Word = new(@"\p{L}+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly HashSet<string> English = new(StringComparer.OrdinalIgnoreCase)
    {
        "the","and","you","your","yours","we","she","they","them","their","him","his","her","our","my",
        "it","are","was","were","have","had","has","be","would","will","should","can","could","there",
        "this","that","these","those","what","where","when","why","who","how","which","but","with","for",
        "from","about","like","because","here","now","all","just","not","did","never","more","please",
        "want","need","know","think","going","really","hello","thanks","thank","come","back","home"
    };
    private static readonly HashSet<string> Russian = new(StringComparer.OrdinalIgnoreCase)
    {
        "ты","мы","это","мне","его","что","как","уже","здесь","всё","тебя","был","была","она","они",
        "привет","хорошо","спасибо","почему","когда","хочу","очень","сейчас","сегодня","меня","нет",
        "только","тебе","тоже","надо","давай","вот","можно","который","может","ничего","даже","будет"
    };

    internal static string Read(string gameDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(gameDirectory)) return "auto";
        var data=Path.GetFullPath(gameDirectory);
        var root=Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(data));
        if (string.IsNullOrEmpty(root)) return "auto";
        // Calling ScanRenPy directly with no language and no name sources
        // bypasses launch planning, TL selection, saves and runtime misses.
        var entries=new List<CatalogEntry>();
        new GameTextCatalogScanner(sourceLanguage:null).ScanRenPy(root,data,entries,token);
        var rows=new List<string>();
        string? last=null;
        bool usable=false;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Kind!="dialogue" || entry.Text.Length is <2 or >4096) continue;
            if (last!=entry.Source)
            {
                last=entry.Source;
                var path=last.Replace('\\','/');
                var file=Path.GetFileNameWithoutExtension(path);
                usable=!path.Contains("/common/",StringComparison.OrdinalIgnoreCase)
                    && file.ToLowerInvariant() is not ("common" or "screens" or "gui" or "options");
            }
            if (usable) rows.Add(entry.Text);
        }
        return Detect(rows,token);
    }

    internal static string Visible(string text)
    {
        if (text.AsSpan().IndexOfAny("[{<%\\")<0) return text;
        var masked=RenPyTextProtector.Protect(text,renPySyntax:true);
        if (masked.Tokens.Count>64) return "";
        var body=masked.Text;
        foreach (var key in masked.Tokens.Keys) body=body.Replace(key," ",StringComparison.Ordinal);
        return body.AsSpan().IndexOfAny("[{}]")<0 ? body : "";
    }

    internal static string Detect(IReadOnlyList<string> lines,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var enWords=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int sampled=0,en=0,ja=0,zh=0,ko=0,ru=0,ruSignals=0,zhSignals=0,kanaTotal=0;
        // Stratified positions avoid titles and a foreign-language prologue
        // deciding a long game's source language.
        int count=Math.Min(lines.Count,MaximumLines);
        for (int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            var raw=lines[(int)(((2L*i+1)*lines.Count)/(2L*count))];
            if (raw.Length is <2 or >4096) continue;
            var text=Visible(raw).Trim();
            if (text.Length<2 || !seen.Add(text)) continue;
            int latin=0,cyrillic=0,kana=0,hangul=0,han=0,letters=0,particles=0;
            foreach (var ch in text)
            {
                if (!char.IsLetter(ch)) continue;
                letters++;
                if (char.IsAsciiLetter(ch)) latin++;
                else if (ch is >= 'ぁ' and <= 'ゖ' or >= 'ァ' and <= 'ヺ' or >= 'ｦ' and <= 'ﾝ') kana++;
                else if (ch is >= '\u3400' and <= '\u9fff')
                {
                    han++;
                    if ("你们們吗嗎呢吧啊这這那她他我说說了的着麼么为什么為还還就没沒过過想会會让讓请請别別很谢謝".Contains(ch))
                        particles++;
                }
                else if (ch is >= '가' and <= '힣') hangul++;
                else if (ch is >= 'А' and <= 'я' or 'ё' or 'Ё') cyrillic++;
            }
            if (letters<3) continue;
            sampled++;
            if (kana>0 && kana+han>=3 && 2*(kana+han)>=letters)
            {
                ja++;
                kanaTotal+=kana;
            }
            else if (hangul>=2 && 2*hangul>=letters) ko++;
            else if (han>=3 && 2*han>=letters)
            {
                zh++;
                zhSignals+=Math.Min(3,particles);
            }
            else if (cyrillic>=3 && 2*cyrillic>=letters)
            {
                ru++;
                if (text.AsSpan().IndexOfAny("ыЫэЭёЁ")>=0 || Word.Matches(text).Any(x=>Russian.Contains(x.Value)))
                    ruSignals++;
            }
            else if (latin>=4 && latin*4>=letters*3)
            {
                int hits=0;
                foreach (Match word in Word.Matches(text))
                {
                    if (!English.Contains(word.Value)) continue;
                    enWords.Add(word.Value);
                    hits++;
                }
                if (hits>0) en++;
            }
        }
        if (sampled==0) return "auto";
        // Kana is positive evidence for Japanese. A few kanji-only lines
        // are not, by themselves, evidence for Chinese.
        if (ja*2>=sampled && kanaTotal>=3) return "ja";
        if (ko*2>sampled) return "ko";
        if (ru*2>sampled && ruSignals*6>=ru) return "ru";
        if (zh*2>sampled && ja*5<zh && zhSignals>=2 && zhSignals*4>=zh) return "zh";
        if (en*5>=sampled*2 && enWords.Count>=3 && (sampled==1 || en>=2)) return "en";
        return "auto";
    }
}
