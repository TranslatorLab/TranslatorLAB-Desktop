using System.IO.Compression;
namespace EnCn.LiveTranslator.App.Tests;

public sealed class GodotBonusTests:IDisposable
{
    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("bonus");
    public void Dispose()=>root.Delete(true);
    private async Task<MemoryStream> Export(string rows,Func<string,string> model,int expected,ZipArchive? previous=null)
    {
        string file=Path.Combine(root.FullName,"message.csv");
        File.WriteAllText(file,rows);
        var data=new MemoryStream();
        int count=await CreatorCsv.ExportToStreamAsync(file,data,"en","zh-CN",
            (s,_)=>Task.FromResult(model(s)),default,null,previous);
        Assert.Equal(expected,count);
        data.Position=0;
        return data;
    }

    [Fact]
    public async Task BonusOnlyWritesPoAndRequiresExactSourceForReuse()
    {
        var source="keys,en\nA,+20 health and +2 speed.\nB,+{amount} gold.\n";
        using var data=await Export(source,s=>s.StartsWith("health")?"生命与 +2 速度。":"金币。",2);
        using var zip=new ZipArchive(data,ZipArchiveMode.Read);
        using var csv=new StreamReader(zip.GetEntry("message.csv")!.Open());
        Assert.Equal("keys,en,zh_CN\nA,+20 health and +2 speed.,\nB,+{amount} gold.,\n",csv.ReadToEnd());
        var po=GodotCompiledCatalog.PreviousPo(zip,"zh-CN",default);
        Assert.Equal("+20 生命与 +2 速度。",po["A"]);
        Assert.Equal("+{amount} 金币。",po["B"]);
        using var cached=await Export(source,_=>throw new Exception("cache miss"),2,zip);
        int calls=0;
        using var changed=await Export(source.Replace("+20","+25"),s=>{calls++;return "生命与 +2 速度。";},2,zip);
        Assert.Equal(1,calls);
        using var next=new ZipArchive(changed,ZipArchiveMode.Read);
        Assert.Equal("+25 生命与 +2 速度。",GodotCompiledCatalog.PreviousPo(next,"zh-CN",default)["A"]);
    }

    [Theory]
    [InlineData("+SUM(A1)")]
    [InlineData("+12 health=SUM(A1)")]
    [InlineData("+1+2")]
    [InlineData("+1 cmd|'abc'!A0")]
    [InlineData("+{bad()} health")]
    [InlineData("+12 health\n=foo")]
    [InlineData("+10 A1:B3")]
    public void FormulaLikeSourceNotRecognized(string source)=>Assert.Empty(CreatorCsv.BonusPrefix(source));

    [Theory]
    [InlineData("生命与 +3 速度")]
    [InlineData("生命和速度")]
    [InlineData("=SUM(A1) +2 speed")]
    public async Task RejectChangedAmountAndUnsafeResponse(string answer)
    {
        using var data=await Export("keys,en\nA,+20 health and +2 speed.\nOK,Hello\n",s=>s=="Hello"?"你好":answer,1);
        using var zip=new ZipArchive(data,ZipArchiveMode.Read);
        Assert.False(GodotCompiledCatalog.PreviousPo(zip,"zh-CN",default).ContainsKey("A"));
    }
}
