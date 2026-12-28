using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class DisplayWebAddressTests
{
    private const string Url = "https://example.org/read/21?tag=Map%20A&k=5#red";

    [Theory]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(false,false)]
    public void PlainAddressIsOneOpaqueSlotButTheMessageIsVisible(bool rpg, bool renpy)
    {
        const string source = "Details: \"" + Url + "\". See https://example.com/News.";
        var p = RenPyTextProtector.Protect(source, rpg, renpy);
        Assert.Equal(new[] { Url, "https://example.com/News" }, p.Tokens.Values);
        Assert.Equal(source, RenPyTextProtector.Restore(p.Text, p));
        Assert.Equal("详情：\"" + Url + "\"。参见https://example.com/News。",
            RenPyTextProtector.Restore(p.Text.Replace("Details: ", "详情：").Replace(". See ", "。参见").TrimEnd('.')+"。", p));
        Assert.Null(RenPyTextProtector.Restore(p.Text.Replace(p.Tokens.Keys.First(), ""), p));
        Assert.Null(RenPyTextProtector.Restore(p.Text + p.Tokens.Keys.Last(), p));
    }

    [Fact]
    public void AddressEndsBeforeControlAndSurroundingParenthesis()
    {
        const string link = "HTTP://example.org/path_(title)";
        var p = RenPyTextProtector.Protect(@"See \C[4](" + link + @")\C[0]\.", true);
        Assert.Equal(new[] { @"\C[4]", link, @"\C[0]", @"\." }, p.Tokens.Values);
        var q = RenPyTextProtector.Protect("Go {a=" + Url + "}now{/a} or http://example.org/[page] %s", renPySyntax:true);
        Assert.Equal(new[] { "{a=" + Url + "}", "{/a}", "http://example.org/", "[page]", "%s" }, q.Tokens.Values);
        Assert.Equal("转到 {a=" + Url + "}此处{/a} 或 http://example.org/[page] %s",
            RenPyTextProtector.Restore(q.Text.Replace("Go", "转到").Replace("now","此处").Replace(" or "," 或 "), q));
    }

    [Theory]
    [InlineData("http://")]
    [InlineData("HTTPS://?")]
    [InlineData("RPG://map")]
    [InlineData("Choose your nickname")]
    public void PlainTextDoesNotBecomeASlot(string source) =>
        Assert.Empty(RenPyTextProtector.Protect(source).Tokens);

    [Theory]
    [InlineData("地址变了 https://example.org/read/22?tag=Map%20A&k=5#red")]
    [InlineData("链接丢了")]
    [InlineData("多出一个链接 " + Url + " " + Url)]
    [InlineData("链接变了 https://example.org/read/21?tag=Map%20A&k=5#Red")]
    public void ChangedMachineAddressesAreRejected(string value)
    {
        Assert.True(TranslationCache.HasDefiniteDraftError("auto","zh-CN","ui","Read " + Url + ".",value));
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","zh-CN","ui","Read " + Url + ".","请看" + Url + "。"));
    }

    [Theory]
    [InlineData("See https://example.org for details","example.org",false)]
    [InlineData("See https://example.org for details","different.org",true)]
    [InlineData("See https://example.org/site for details","example.org",true)]
    [InlineData("See https://example.org?x=1 for details","example.org",true)]
    [InlineData("See https://example.org or https://example.org","example.org",true)]
    [InlineData("See https://example.org for details","example.org.evil",true)]
    [InlineData("See https://example.org for details","https://example.org/info",true)]
    public void KeepOnlyTheExistingDisplayConventionForBareHostLabels(string text,string target,bool rejected)
    {
        Assert.Equal(rejected,TranslationCache.HasDefiniteDraftError("auto","zh-CN","ui",text,target));
        Assert.True(TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",text,target));
    }

    [Fact]
    public async Task BadAddressInADraftIsBackedUpOnceAndHumanEditIsKept()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName,"translations.json");
            const string source = "Read " + Url;
            const string bad = "查看 " + "https://example.org/read/11";
            var mk = TranslationCache.Key("auto","zh-CN","ui",source);
            var hk = TranslationCache.Key("auto","zh-CN","ui","Manual " + Url);
            var raw = JsonSerializer.SerializeToUtf8Bytes(new {
                version=5,revision=3,rpgMakerTextSyntaxVersion=2,
                entries=new Dictionary<string,string> { [mk]=bad, [hk]=bad },
                qualities=new Dictionary<string,int> { [mk]=0, [hk]=100 }
            });
            File.WriteAllBytes(path,raw);
            var cache = new TranslationCache(path,repairRpgMakerText:true);
            Assert.Equal(1,cache.RejectedDraftErrorCount);
            Assert.Contains(Directory.GetFiles(Path.Combine(dir.FullName,"language-repairs")),
                name=>File.ReadAllBytes(name).SequenceEqual(raw));
            Assert.False(cache.Publish("auto","zh-CN","ui","",source,bad,TranslationResultQuality.MachineDraft,true).CandidateAccepted);
            Assert.True(cache.TryGet("auto","zh-CN","ui","","Manual " + Url,out var human));
            Assert.Equal(bad,human);
            await cache.SavePendingAsync(default);
            var reread = new TranslationCache(path,repairRpgMakerText:true);
            Assert.Equal(0,reread.RejectedDraftErrorCount);
            Assert.False(reread.TryGet("auto","zh-CN","ui","",source,out _));
        }
        finally { dir.Delete(recursive:true); }
    }
}
