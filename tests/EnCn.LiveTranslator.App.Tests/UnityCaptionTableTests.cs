using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class UnityCaptionTableTests
{
    private static List<CatalogEntry> Scan(string name,string data)
    {
        var items=new List<CatalogEntry>();
        GameTextCatalogScanner.ScanUnityTextAssetContent(name,Encoding.UTF8.GetBytes(data),"fixture",12,items,default);
        return items;
    }

    [Fact]
    public void ExtensionlessTablesKeepOnlyTheDisplayedCell()
    {
        var items=Scan("Interface","\uFEFFmemo,key,value,,,\r\nprivate,hidden,\"Welcome, \"\"friend\"\"\r\nCome inside.\",,,\r\n");
        var row=Assert.Single(items);
        Assert.Equal("Welcome, \"friend\"\nCome inside.",row.Text);
        Assert.Equal("PathID:12/m_Script/row:2/column:2",row.Node);
        Assert.Equal("Choose a route.",Assert.Single(Scan("Subtitles",",key,jpn(deletable),value\n,hidden,original,Choose a route.")).Text);
        Assert.Equal("All aboard!",Assert.Single(Scan("Subtitles.csv","key,value\ninternal,All aboard!")).Text);
    }

    [Fact]
    public void IgnoreMetadataAndMalformedRecognizedTables()
    {
        Assert.Empty(Scan("Info","key,value\nName,Internal\nAuthor,Not public\nLangVersion,2025"));
        Assert.Empty(Scan("Subtitles","key,value\nsecret,\"Incomplete line"));
        Assert.Empty(Scan("Interface","memo,key,value\nsecret,internal,Do not translate,wrong"));
        Assert.Contains(Scan("Other","key,value\nReal sentences, sometimes with commas."),x=>x.Text=="Real sentences, sometimes with commas.");
    }

    [Fact]
    public void ScriptTablesKeepLocalesAndDropVoiceAndDebugFields()
    {
        var rows=Scan("scene","group,,key,character,voice,debug,jpn,eng,key_old\n,,private,name,audio,Hidden,おはようございます,Good morning!,old");
        Assert.Equal(new[]{"おはようございます","Good morning!"},rows.Select(x=>x.Text));
        Assert.ThrowsAny<OperationCanceledException>(()=>CreatorCsv.ReadUnityDisplayTable("Interface","key,value\nk,Text",new CancellationToken(true),(_,_,_)=>{}));
    }
}
