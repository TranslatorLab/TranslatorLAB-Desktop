using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class UiPackTests
{
    [Fact]
    public void CoversTheModelAndResolvesSystemLocales()
    {
        var choices=UiPacks.Choices.Skip(1).ToArray();
        Assert.Equal(HyLanguageCatalog.Languages.Count,choices.Length);
        Assert.Equal(choices.Length,choices.Select(x=>x.Label).Distinct().Count());
        foreach(var lang in HyLanguageCatalog.Languages)
        {
            var code=UiStrings.ResolveLanguage("system",[lang.Code]);
            Assert.Equal(lang.Code switch {"zh-CN"=>"zh-Hans","zh-TW"=>"zh-Hant",_=>lang.Code},code);
            Assert.Equal(code,UiStrings.NormalizePreference(code));
            Assert.NotEmpty(System.Globalization.CultureInfo.GetCultureInfo(UiPacks.Culture(code)).Name);
        }
        Assert.Equal("tl",UiStrings.ResolveLanguage("system",["fil-PH"]));
        Assert.Equal("zh-Hant",UiStrings.ResolveLanguage("system",["zh-HK"]));
        Assert.Equal("ja",UiStrings.ResolveLanguage("system",["ja-JP"]));
        Assert.Equal("de",UiStrings.ResolveLanguage("system",["de-AT"]));
        Assert.Equal("en",UiStrings.ResolveLanguage("system",["xx-XX"]));
    }

    [Fact]
    public async Task RejectsBadIndexAndTraversal()
    {
        Assert.False(await UiPacks.Sync("../abc",default));
        var folder=Directory.CreateTempSubdirectory();
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(()=>UiPacks.Sync("ja",default,folder.FullName,
                (_,_,_)=>Task.FromResult("{}"u8.ToArray())));
            Assert.Empty(folder.GetFiles());
        }
        finally {folder.Delete();}
    }

    [Fact]
    public async Task CheckReviewedReleaseWhenAvailable()
    {
        var input=Environment.GetEnvironmentVariable("TRANSLATOR_TEST_PACKS");
        if(string.IsNullOrEmpty(input))return;
        var folder=Directory.CreateTempSubdirectory();
        try
        {
            foreach(var tag in UiPacks.Choices.Skip(4).Select(x=>x.Tag).Append("menus"))
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(40));
                Task<byte[]> Fetch(string name,string? version,CancellationToken ct)=>File.ReadAllBytesAsync(Path.Combine(input,name),ct);
                Assert.True(await UiPacks.Sync(tag,timeout.Token,folder.FullName,input=="online"?null:Fetch));
                Assert.True(UiPacks.Ready(tag));
                if(tag=="menus"){Assert.Equal("存档",UiPacks.Lookup(tag,"zh-CN/save"));continue;}
                Assert.NotNull(UiPacks.Lookup(tag,"Continue"));
                if(input!="online")
                {
                    Assert.False(await UiPacks.Sync(tag,default,folder.FullName,Fetch));
                    var bad=new DirectoryInfo(Path.Combine(folder.FullName,"bad"));
                    await Assert.ThrowsAsync<InvalidDataException>(()=>UiPacks.Sync(tag,default,bad.FullName,
                        (name,v,t)=>v==null?Fetch(name,v,t):Task.FromResult("altered"u8.ToArray())));
                    Assert.False(bad.Exists);
                }
            }
        }
        finally {folder.Delete(true);}
    }
}
