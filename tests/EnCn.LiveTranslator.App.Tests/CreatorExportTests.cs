using System.IO.Compression;
using TranslatorLab.Adapters;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorExportTests : IDisposable, ITextAdapter
{
    private readonly DirectoryInfo dir=Directory.CreateTempSubdirectory();
    private readonly string input, output;
    private int calls;
    private bool fail;
    public CreatorExportTests()
    {
        input=Path.Combine(dir.CreateSubdirectory("data").FullName,"game.csv");
        output=Path.Combine(dir.FullName,"out.zip");
        File.WriteAllText(input,"keys,en,zh_CN\nGREET,Welcome,\nLEAVE,Goodbye,\n");
    }
    public void Dispose()=>dir.Delete(true);
    public Task<string> TranslateAsync(string text,string from,string to,CancellationToken token)
    {
        if (++calls==2 && fail) throw new InvalidOperationException("API limit");
        return Task.FromResult(text=="Welcome"?"欢迎":"再见");
    }
    private Task<int> Run(string model="demo",string? zip=null)
    {
        GameLibrary.IsolatedRoot.Value=Path.Combine(dir.FullName,"Library");
        return CreatorExport.RunAsync(CreatorFormat.Csv,input,zip??output,new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},
            model,new ApiTranslationProvider(this),null,default);
    }
    [Fact]
    public async Task ResumeAfterApiFailure()
    {
        fail=true;
        await Assert.ThrowsAsync<TranslationProviderException>(()=>Run());
        Assert.Empty(dir.GetFiles("*.zip"));
        Assert.Equal(2,await Run());
        Assert.Equal(3,calls);
        using(var zip=ZipFile.OpenRead(output))
        using(var reader=new StreamReader(zip.GetEntry("game.csv")!.Open()))
            Assert.Contains("欢迎",reader.ReadToEnd());
        File.Delete(output);
        Assert.Equal(2,await Run("different"));
        Assert.Equal(5,calls);
    }
    [Fact]
    public async Task RejectExistingOrProjectDestinationBeforeRequests()
    {
        File.WriteAllText(output,"keep");
        await Assert.ThrowsAsync<IOException>(()=>Run());
        await Assert.ThrowsAsync<IOException>(()=>Run(zip:input+".zip"));
        Assert.Equal("keep",File.ReadAllText(output));
        Assert.Equal(0,calls);
    }
}
