using EnCn.LiveTranslator.App;
namespace EnCn.LiveTranslator.App.Tests;
public sealed class MemberNewsTests
{
    [Fact]
    public void LegacySettingsDefaultToChecksAndChoiceIsRemembered()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var path=Path.Combine(dir.FullName,"settings.json");
            File.WriteAllText(path,"{\"uiLanguage\":\"system\"}");
            var store=new AppSettingsStore(path);
            var old=store.Load();
            Assert.True(old.AutoCheckUpdates);
            Assert.False(old.UiLanguageConfirmed);
            old.UiLanguage="zh-Hans";old.UiLanguageConfirmed=true;old.AutoCheckUpdates=false;
            store.Save(old);
            var next=store.Load();
            Assert.True(next.UiLanguageConfirmed);
            Assert.Equal("zh-Hans",next.UiLanguage);
            Assert.False(next.AutoCheckUpdates);
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public void UsesDateAndNumericVersionAndLanguageFallback()
    {
        var b=new ReleaseBulletin("sample",1,2,"1.4.10","old",new());
        Assert.Equal("old",b.Recent().Single().Lines("zh-Hans")[0]);
        b=b with {History=[new("1.4.9","2026-12-17",new(){["en"]=["9"]}),
            new("1.4.10","2026-12-17",new(){["zh-Hans"]=["新版本"],["en"]=["new"]})]};
        Assert.Equal("新版本",b.Recent().First().Lines("zh-Hans")[0]);
        Assert.Equal("new",b.Recent().First().Lines("ja")[0]);
    }
}
