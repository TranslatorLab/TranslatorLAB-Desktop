using System.Text;
namespace EnCn.LiveTranslator.App;

/// <summary>Reject only clear script mismatches; this is not a semantic language detector.</summary>
internal static class TranslationTargetScript
{
    internal static bool IsPlausible(string output,string target,bool name=false)
    {
        if(name)return true;
        bool latin=false,han=false,kana=false,hangul=false,cyrillic=false,letters=false;
        foreach(var rune in output.EnumerateRunes())
        {
            var p=rune.Value;if(!Rune.IsLetter(rune))continue;letters=true;
            latin|=p is >=65 and <=90 or >=97 and <=122 or >=0xc0 and <=0x2af or >=0x1e00 and <=0x1eff;
            han|=p is >=0x3400 and <=0x9fff or >=0x20000 and <=0x323af;
            kana|=p is >=0x3040 and <=0x30ff or >=0xff66 and <=0xff9d;
            hangul|=p is >=0x1100 and <=0x11ff or >=0x3130 and <=0x318f or >=0xac00 and <=0xd7af;
            cyrillic|=p is >=0x400 and <=0x52f;
        }
        if(!letters)return true;
        var code=HyLanguageCatalog.Normalize(target);
        return code switch
        {
            "zh-CN" or "zh-TW" => han || !(hangul || cyrillic),
            "ja" => han || kana || !(hangul || cyrillic),
            "ko" => hangul || !(han || kana || cyrillic),
            "ru" or "uk" => cyrillic || !(han || kana || hangul),
            "en" or "de" or "fr" or "es" or "it" or "pt" or "pl" or "cs" or "nl" or "tr" or "vi" or "ms" or "id" or "tl" => latin || !(han || kana || hangul || cyrillic),
            _ => true,
        };
    }
}
