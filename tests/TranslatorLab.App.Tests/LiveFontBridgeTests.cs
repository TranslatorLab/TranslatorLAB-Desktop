namespace TranslatorLab.App.Tests;

public sealed class LiveFontBridgeTests
{
    [Fact]
    public void LiveBridgeHasAnIndependentResolverWithoutExportedMenuOrTranslation()
    {
        var script = RenPyLanguageSupport.LiveFontScript();
        Assert.StartsWith("init -899 python in _lt_live_fonts:", script);
        Assert.Contains("def prepare_font_inventory(", script);
        Assert.Contains("def install_font_resolver(", script);
        Assert.Contains("def native_font_enabled(", script);
        Assert.Contains("fonts/live_translator/NotoSansCJKsc-Regular.otf", script);
        Assert.Contains("fonts/live_translator/NotoSans-Regular.ttf", script);
        Assert.DoesNotContain("def apply_gui_font(", script);
        Assert.DoesNotContain("install_native_controls", script);
        Assert.DoesNotContain("init 910", script);
    }

    [Theory]
    [InlineData("zh-Hant","msjh.ttc")]
    [InlineData("zh-TW","msjh.ttc")]
    [InlineData("zh-CN","msyh.ttc")]
    [InlineData("ja","YuGothR.ttc")]
    public void TargetSelectsRegionalFaceEvenOnOtherWindowsLocales(string language, string first)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "msjh.ttc", "msyh.ttc", "YuGothR.ttc" })
                File.WriteAllBytes(Path.Combine(dir.FullName, name), []);
            Assert.Equal(first, WindowsFontResolver.Resolve(language, dir.FullName)[0].FileName);
        }
        finally { dir.Delete(true); }
    }
}
