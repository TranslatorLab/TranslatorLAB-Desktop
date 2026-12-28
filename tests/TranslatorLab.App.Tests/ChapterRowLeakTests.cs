using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class ChapterRowLeakTests
{
    [Theory]
    [InlineData("回去吧。201 去营地 820 去山下")]
    [InlineData("回去吧。201 去营地 580 去山下")]
    [InlineData("跑吧。９７０？我们回去，５９２……")]
    [InlineData("有封信。488 下一行110去看看")]
    [InlineData("有封信。201│❶走吧。")]
    public void RequiresASequenceOrRowDivider(string translated)
    {
        const string original = "We should go back to the camp before daybreak.";
        Assert.True(TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",original,translated));
        Assert.True(TranslationCache.HasDefiniteDraftError("en","zh-TW","menu",original,translated));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","fr","dialogue",original,translated));
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","zh-CN","ui",original,translated));
    }

    [Theory]
    [InlineData("Rooms 201 and 820", "房间 201 和 820。")]
    [InlineData("Walking two hundred miles.", "步行201公里或820英里。")]
    [InlineData("Read the labels [V201] [V820]", "阅读[V201]和[V820]。")]
    [InlineData("Check the labels.", "阅读A201和B820。")]
    [InlineData("Check again.", "核对 2018 和 8200。")]
    [InlineData("Check the sign.", "核对 242 号路牌。")]
    [InlineData("Check the sign.", "花了$242。")]
    [InlineData("Check the sign.", "看看 123 的路牌。")]
    public void PreserveOrdinaryNumbersAndMarkers(string original,string value) =>
        Assert.False(ChapterRowLeak.IsLeak(original,value,2));

    [Theory]
    [InlineData("The door code is two four two.", "门禁密码是242。")]
    [InlineData("The door code is TWO\tFOUR  Two.", "门禁密码是２４２。")]
    [InlineData("The doors are marked two oh one and eight two zero.", "门牌是201和820。")]
    [InlineData("The two gates are two zero one and eight two oh.", "两扇门是２０１和8２0。")]
    [InlineData("Please enter zero oh two.", "００２？对，就是这个。")]
    [InlineData("Use two oh one, two oh two, two oh three and two oh four.", "用201、202、203和204。")]
    [InlineData("[hero] Try two four two.", "[hero]试试242。")]
    public void ExactSpokenTriplesDoNotSupplyWireEvidence(string original, string value)
    {
        Assert.False(ChapterRowLeak.Inspect(original, value, 2, out var ids));
        Assert.Equal(default, ids);
        Assert.False(TranslationCache.HasDefiniteDraftError("auto", "zh-CN", "dialogue", original, value));
        Assert.False(TranslationCache.HasDefiniteDraftError("en", "zh-TW", "menu", original, value));
    }

    [Theory]
    [InlineData("Use two oh one.", "门牌是201和820。")]
    [InlineData("Use eight two oh and two oh one.", "门牌是201和820。")]
    [InlineData("Use two oh one and eight two zero.", "门牌是201、820、820。")]
    [InlineData("Use two oh one and eight two zero.", "门牌是201、820、1234。")]
    [InlineData("Use two oh one and eight two zero.", "门牌是201、820、7。")]
    [InlineData("Use two four two and one two three.", "试试242。")]
    [InlineData("Use two four one.", "试试242。")]
    [InlineData("Use one two four two.", "试试242。")]
    [InlineData("Use two four two three.", "试试242。")]
    [InlineData("Use twotwo four two.", "试试242。")]
    [InlineData("Use two four twos.", "试试242。")]
    [InlineData("Use two [name] four two.", "试试242。")]
    [InlineData("Use two\nfour two.", "试试242。")]
    [InlineData("Use two four two.", "出发。242│往前走。")]
    [InlineData("Use two four two.", "出发。２４２ ｜往前走。")]
    public void WrongOrderAdditionalNumbersAndWireDividersStillLeak(string original, string value) =>
        Assert.True(ChapterRowLeak.IsLeak(original, value, 2));

    [Fact]
    public void VerifiedSpokenDigitsSurviveBothCacheChecksAndCannotCondemnANeighbor()
    {
        var root = Directory.CreateTempSubdirectory("spoken-wire-");
        try
        {
            var layer = RenPyNativeLanguageContext.Scope("", "");
            string[] lines = ["Try six two zero.", "The second code is two four two.",
                "Use two oh one and eight two zero.", "The figures are missing.", "Remember this."];
            string[] values = ["试试620。", "第二个密码是242。", "用201和820。", "原样保留。105", "不要忘记。"];
            var rows = lines.Select((s, i) => new CatalogEntry("dialogue", s, "label:front", "game/test.rpy", "line:" + (i + 1))).ToArray();
            string Key(int i) => TranslationCache.Key("auto", "zh-CN", "dialogue", layer, lines[i]);
            var entries = Enumerable.Range(0, lines.Length).ToDictionary(Key, i => values[i]);
            var qualities = Enumerable.Range(0, lines.Length).ToDictionary(Key, i => i == 3 ? 200 : 0);
            var raw = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, revision = 9, entries, qualities });
            var file = Path.Combine(root.FullName, "translations.json");
            File.WriteAllBytes(file, raw);
            var cache = new TranslationCache(file);
            Assert.Equal(0, cache.RejectedDraftErrorCount);
            Assert.Equal(0, cache.QuarantineShiftedDialogue(rows, "auto", "zh-CN", layer, default));
            for (int i = 0; i < lines.Length; i++)
            {
                Assert.True(cache.TryGet("auto", "zh-CN", "dialogue", layer, lines[i], out var text));
                Assert.Equal(values[i], text);
            }
            Assert.Equal(raw, File.ReadAllBytes(file));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("We should walk home before dark.", "天黑前我们应该走回去。)479", true, false, 3)]
    [InlineData("We should walk home before dark.", "天黑前我们应该走回去。)479", false, false, 1)]
    [InlineData("We should walk home before dark.", "天黑前我们应该走回去。)479", true, true, 2)]
    [InlineData("We should walk home before dark.", "(天黑前我们应该走回去。)479", true, false, 2)]
    [InlineData("We should walk home before dark.", "天黑前我们应该走回去。)4790", true, false, 2)]
    [InlineData("The number is written on the board.", "号码写在黑板上。)479", true, false, 2)]
    [InlineData("Take the road marked 479.", "走那条路。)479", true, false, 2)]
    [InlineData("Take the road marked by the sign.", "走那条路。)479号", true, false, 2)]
    public void StrayClosingParenthesisAndNumberRequireTwoIndependentNeighbors(
        string source, string value, bool both, bool manual, int count)
    {
        var root=Directory.CreateTempSubdirectory("row-tail-");
        try
        {
            var layer=RenPyNativeLanguageContext.Scope("","");
            string[] lines=["The merchants are here at last.",source,"The festival has already begun.","Remember the road."];
            string[] targets=["商人终于到了。)242",value,both ? "节日已经开始了。)483" : "节日已经开始了。"];
            var rows=lines.Select((text,i)=>new CatalogEntry("dialogue",text,"label:start","game/main.rpy","line:"+(i+1))).ToArray();
            string Key(int i)=>TranslationCache.Key("auto","zh-CN","dialogue",layer,lines[i]);
            var entries=Enumerable.Range(0,3).ToDictionary(Key,i=>targets[i]);
            var qualities=Enumerable.Range(0,3).ToDictionary(Key,i=>manual && i==1?200:0);
            var path=Path.Combine(root.FullName,"translations.json");
            var data=JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=11,entries,qualities});
            File.WriteAllBytes(path,data);
            var cache=new TranslationCache(path);
            Assert.Equal(count,cache.QuarantineShiftedDialogue(rows,"auto","zh-CN",layer,default));
            Assert.Equal(count!=3,cache.TryGet("auto","zh-CN","dialogue",layer,source,out _));
            Assert.Equal(data,File.ReadAllBytes(path));
        }
        finally {root.Delete(true);}
    }

    [Theory]
    [InlineData(619, 619, false, true)]
    [InlineData(379, 379, false, true)]
    [InlineData(619, 379, false, false)]
    [InlineData(619, 619, true, false)]
    public void SuffixEvidenceCannotMixAttemptsOrCountTheSameSourceTwice(
        int first, int last, bool repeat, bool expected)
    {
        string Tail(int i, int step) => $"请在天黑之前赶回来。){(i + 2) * step % 997 + 1:D3}";
        const string candidate = "Wait here until the gates reopen.";
        var lines = new (string Source, string Target)[]
        {
            ("We have a message for the king.", Tail(0,first)),
            ("The guard is still sleeping.", Tail(1,first)),
            (repeat ? "The guard is still sleeping." : "Everyone is waiting for you.", Tail(2,last)),
            (candidate, "在此等候城门重新开启。)777"),
            ("", "")
        };
        Assert.Equal(expected, ChapterRowLeak.NearbyWireTails(lines).Contains(candidate));
    }

    [Theory]
    [InlineData("(We should hurry back before sunset.)", "(我们应该在日落前赶回去。)777", 3, 4)]
    [InlineData("We should hurry back before sunset.", "我们应该在日落前赶回去。)777", 3, 4)]
    [InlineData("(We should hurry back before sunset.)", "(我们应该在日落前赶回去。)777", 2, 2)]
    [InlineData("We should hurry back before sunset.", "(我们应该在日落前赶回去。)777", 3, 3)]
    [InlineData("(We will use the room downstairs.)", "(我们用楼下的房间。)777", 3, 3)]
    [InlineData("(Try the route marked seven seven seven.)", "(试试这条路线。)777", 3, 3)]
    [InlineData("(Try the route marked 777.)", "(试试这条路线。)777", 3, 3)]
    [InlineData("(We should hurry back before sunset.)", "(我们应该在日落前赶回去。)777号", 3, 3)]
    [InlineData("(We should hurry back before sunset.)", "(我们应该在日落前赶回去。)777", 3, 3, true)]
    [InlineData("(We should hurry back before sunset.)", "(我们应该在日落前赶回去。)777", 3, 3, false, 70)]
    public void NearbyExactSuffixClusterIgnoresQuantityAndCuratedLines(
        string original, string translated, int exact, int expected, bool manual = false, int index = 6)
    {
        var root = Directory.CreateTempSubdirectory("cluster-id-");
        try
        {
            var layer = RenPyNativeLanguageContext.Scope("", "");
            var rows = Enumerable.Range(0, index + 2).Select(i => new CatalogEntry("dialogue",
                i == index ? original : $"(It is time to return to the castle, {(char)('A' + i)}.)",
                "label:front", "game/start.rpy", "line:" + (i+1))).ToArray();
            string Key(int i) => TranslationCache.Key("auto","zh-CN","dialogue",layer,rows[i].Text);
            var entries = Enumerable.Range(0, exact).ToDictionary(Key,
                i => $"(是时候回城堡了。){(i + 2) * 619 % 997 + 1:D3}");
            entries[Key(index)] = translated;
            var qualities = entries.Keys.ToDictionary(k => k, k => k == Key(index) && manual ? 200 : 0);
            var file = Path.Combine(root.FullName,"translations.json");
            var raw = JsonSerializer.SerializeToUtf8Bytes(new {version=5, revision=11, entries, qualities});
            File.WriteAllBytes(file, raw);
            var cache = new TranslationCache(file);
            Assert.Equal(expected, cache.QuarantineShiftedDialogue(rows,"auto","zh-CN",layer,default));
            Assert.Equal(expected == exact,cache.TryGet("auto","zh-CN","dialogue",layer,original,out _));
            Assert.Equal(raw, File.ReadAllBytes(file));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 0)]
    [InlineData(true, true, 0)]
    public void DetectsCrossRowContinuationOnlyInTheSameGroup(bool adjacent, bool manual,int expected)
    {
        Assert.True(ChapterRowLeak.IsLeak("I think we should go back.", "应该回去。242", 2));
        Assert.False(ChapterRowLeak.IsLeak("I think we should go back.", "回到房号242",2));
        Assert.False(ChapterRowLeak.Continues(620,242,30,50));
        Assert.True(ChapterRowLeak.Continues(620,242,2,50));
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var layer=RenPyNativeLanguageContext.Scope("","");
            var rows=Enumerable.Range(1,5).Select(i => new CatalogEntry("dialogue", new string((char)('A'+i),2)+" went home.",
                adjacent || i==1 ? "label:front" : "label:later", "game/test.rpy","line:"+i)).ToArray();
            string Key(int i)=>TranslationCache.Key("auto","zh-CN","dialogue",layer,rows[i].Text);
            // Ordinals 2 and 3 appear on the first line, then ordinal 4
            // on the second. The latter cannot be detected in isolation.
            Dictionary<string,string> entries=new() { [Key(0)]="回去。242 走吧。861 到了。", [Key(1)]="等一下。483 往前走。" };
            Dictionary<string,int> qualities=new() { [Key(0)]=0,[Key(1)]=manual?200:0 };
            var raw=JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=9,entries,qualities});
            var file=Path.Combine(root.FullName,"translations.json");
            File.WriteAllBytes(file,raw);
            var cache=new TranslationCache(file);
            Assert.Equal(1,cache.RejectedDraftErrorCount);
            Assert.Equal(expected,cache.QuarantineShiftedDialogue(rows,"auto","zh-CN",layer,default));
            Assert.Equal(expected==0,cache.TryGet("auto","zh-CN","dialogue",layer,rows[1].Text,out _));
            Assert.Equal(raw,File.ReadAllBytes(file));
        }
        finally { root.Delete(true); }
    }
    [Theory]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 0)]
    [InlineData(false, false, 0)]
    public async Task PositionalCheckIsRestrictedToSameChapterAndBacksUpOnlyDrafts(bool curated,bool adjacent,int count)
    {
        var root = Directory.CreateTempSubdirectory("row-anchor-");
        try
        {
            var layer=RenPyNativeLanguageContext.Scope("","");
            const string first="We should go back to the camp before daybreak.";
            CatalogEntry[] rows=[new("dialogue",first,"label:road","game/road.rpy","line:20"),
                new("menu","Go home",adjacent ? "label:road" : "label:home","game/road.rpy","line:22")];
            var key=TranslationCache.Key("auto","zh-CN","dialogue",layer,first);
            Dictionary<string,string> entries=new() { [key]="天亮之前应该回去。２４２（走吧！）" };
            Dictionary<string,int> qualities=new() { [key]=curated ? 200 : 0 };
            var data=JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=11,entries,qualities});
            var file=Path.Combine(root.FullName,"translations.json");
            File.WriteAllBytes(file,data);
            var cache=new TranslationCache(file);
            Assert.Equal(count,cache.QuarantineShiftedDialogue(rows,"auto","zh-CN",layer,default));
            Assert.Equal(data,File.ReadAllBytes(file));
            if (count>0) Assert.Equal(data,File.ReadAllBytes(Assert.Single(
                Directory.GetFiles(Path.Combine(root.FullName,"language-repairs")))));
            await cache.SavePendingAsync(default);
            Assert.Equal(count==0,new TranslationCache(file).TryGet("auto","zh-CN","dialogue",layer,first,out _));
        }
        finally { root.Delete(true); }
    }
}
