using System.Text;

namespace TranslatorLab.App;

// Only strong, non-overlapping spelling evidence can override the language
// name. A language folder, common Han characters or an old string are not votes.
internal static class RenPyLanguageVariant
{
    private static readonly UTF8Encoding Utf8 = new(false,true);
    private const string Simplified =
        "这们为还个吗过说会没爱时来对让听点头应该开别离话问认实给从间样请见长经觉谁么帮办学动简体译语读书写现门进东车马鸟风飞两边转关带亲儿师乐欢气许记难发变" +
        "当伤谢脸惊选择显项继续载储设键画调节游戏结终场种类数页钟钱购买卖财宝广产块线级处刚龙张无总诉确谊轻紧导险远复获准备协议兴顾饭传输脑坏错贵闭静随声岁尽";
    private const string Traditional =
        "這們為還個嗎過說會沒愛時來對讓聽點頭應該開別離話問認實給從間樣請見長經覺誰麼幫辦學動簡體譯語讀書寫現門進東車馬鳥風飛兩邊轉關帶親兒師樂歡氣許記難發變" +
        "當傷謝臉驚選擇顯項繼續載儲設鍵畫調節遊戲結終場種類數頁鐘錢購買賣財寶廣產塊線級處剛龍張無總訴確誼輕緊導險遠復獲準備協議興顧飯傳輸腦壞錯貴閉靜隨聲歲盡";

    internal static string? Detect(string gameDirectory,string name,CancellationToken token)
        =>Detect(gameDirectory,name,token,out _);

    internal static string? Detect(string gameDirectory,string name,CancellationToken token,out bool hasChinese)
    {
        hasChinese=false;
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name) || name.Length>128
            || name.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='_')
            || RenPyLanguageInventory.IsManagedPath(name) || !Directory.Exists(gameDirectory))
            return null;

        var scanner=new GameTextCatalogScanner();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var simple=new HashSet<char>();
        var traditional=new HashSet<char>();
        int cn=0,tw=0;
        bool found=false;
        void Observe(string text,bool includeVariant=true)
        {
            if (text.Length is 0 or >4096 || !text.Any(c=>c is >= '\u3400' and <= '\u9fff')) return;
            var visible=RenPyBaseLanguageProbe.Visible(text).Trim();
            if (!visible.Any(c=>c is >= '\u3400' and <= '\u9fff')
                || visible.Any(c=>c is >= 'ぁ' and <= 'ヿ' or >= '가' and <= '힣')) return;
            found=true;
            if (!includeVariant || visible.Length<2 || !seen.Add(visible)) return;
            int left=0,right=0;
            foreach (var ch in visible)
            {
                if (ch is < '\u3400' or > '\u9fff') continue;
                if (Simplified.Contains(ch)) {simple.Add(ch);left++;}
                else if (Traditional.Contains(ch)) {traditional.Add(ch);right++;}
            }
            // One long string or a repeated glyph cannot swamp the remaining sample.
            cn+=Math.Min(8,left);
            tw+=Math.Min(8,right);
        }

        try
        {
            // Prefer source over its compiled counterpart. Spread the sample
            // across files so a menu or a partial patch cannot decide alone.
            var files=RenPyBundledTarget.ReadFiles(gameDirectory,name,token).ToArray();
            int limit=Math.Min(48,files.Length);
            var preferred=Enumerable.Range(0,limit).Select(i=>(2*i+1)*files.Length/(2*limit)).ToArray();
            foreach (var index in preferred.Concat(Enumerable.Range(0,files.Length).Except(preferred)))
            {
                token.ThrowIfCancellationRequested();
                if (found && !preferred.Contains(index)) break;
                var (path,data)=files[index];
                try
                {
                    IReadOnlyList<string> rows;
                    if (path.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase))
                        rows=scanner.CompiledLanguageRows(data,path,name,token)
                            .Where(x=>(x.Kind is "dialogue" or "ui") && x.Original!=x.Text)
                            .Select(x=>x.Text).ToArray();
                    else rows=RenPyBundledTarget.ReadCandidateStrings(Utf8.GetString(data),name,token);
                    int count=Math.Min(rows.Count,128);
                    for (int j=0;j<count;j++)
                    {
                        token.ThrowIfCancellationRequested();
                        Observe(rows[(int)(((2L*j+1)*rows.Count)/(2L*count))]);
                    }
                    // A partial pack may have just one translated menu item.
                    // Check for its presence without giving it more votes.
                    for (int j=0;!found && rows.Count>count && j<rows.Count;j++)
                    {
                        token.ThrowIfCancellationRequested();
                        Observe(rows[j],includeVariant:false);
                    }
                }
                catch (Exception e) when (e is InvalidDataException or DecoderFallbackException or EndOfStreamException
                    or System.Text.RegularExpressions.RegexMatchTimeoutException) { }
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
        hasChinese=found;
        if (simple.Count>=3 && (tw==0 || cn>=8*tw && simple.Count>=5)) return "zh-CN";
        if (traditional.Count>=3 && (cn==0 || tw>=8*cn && traditional.Count>=5)) return "zh-TW";
        return null;
    }
}
