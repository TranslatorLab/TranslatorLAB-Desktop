using System.IO.Compression;
using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class ScreenCaptionDraftTests : IDisposable
{
    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("tl-ocr");
    public ScreenCaptionDraftTests()=>File.WriteAllText(Path.Combine(root.FullName,CreatorCaptions.Viewer),"local");
    public void Dispose()=>root.Delete(true);

    [Fact]
    public async Task EditedEntriesRoundTripAndExcludedTextIsAbsentFromEveryFile()
    {
        var draft=new ScreenCaptionDraft("Demo 1","en","zh-CN");
        draft.Observe("Open\nthe gate","开\n门");
        draft.Observe("Open the gate","duplicate");
        draft.Observe("Secret Company","secret-user");
        Assert.Equal(2,draft.Rows.Count);
        draft.Rows.First().Value="打开大门";
        draft.Rows.Last().Include=false;
        using var buffer=new MemoryStream();
        Assert.Equal(1,await draft.Write(buffer,root.FullName,default));
        buffer.Position=0;
        using var zip=new ZipArchive(buffer,ZipArchiveMode.Read);
        foreach(var e in zip.Entries)
        {
            using var input=new StreamReader(e.Open(),Encoding.UTF8);
            var contents=input.ReadToEnd();
            Assert.DoesNotContain("Secret Company",contents);
            Assert.DoesNotContain("secret-user",contents);
        }
        var next=new ScreenCaptionDraft("Demo 1","en","zh-CN");
        await next.Import(zip,default);
        Assert.Equal("打开大门",next.Lookup("Open the\ngate"));
        Assert.Null(next.Lookup("Secret Company"));
        Assert.True(next.Rows.Single().Reused);
        next.Observe("Open the gate","wrong");
        next.Observe("Leave this place","离开此地");
        Assert.Equal("打开大门",next.Lookup("Open the gate"));
        Assert.Equal(2,next.Rows.Count);
        await Assert.ThrowsAsync<InvalidDataException>(()=>new ScreenCaptionDraft("Other","en","zh-CN").Import(zip,default));
        await Assert.ThrowsAsync<InvalidDataException>(()=>new ScreenCaptionDraft("Demo 1","en","ja").Import(zip,default));
    }

    [Fact]
    public async Task NoDraftRowsFromWaitingFailureUnchangedOrOversizeSignals()
    {
        var draft=new ScreenCaptionDraft("Demo","en","zh-CN");
        draft.Observe("Wait","");
        draft.Observe("Failed","⚠ HY-MT2");
        draft.Observe("Alice","Alice");
        draft.Observe("Time\0stamp","无效");
        draft.Observe(new string('a',513),"过长");
        Assert.Empty(draft.Rows);
        using var output=new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(()=>draft.Write(output,root.FullName,default));
        Assert.Equal(0,output.Length);
    }

    [Fact]
    public async Task CancelCollisionAndGameDirectoryDoNotLeaveTemporaryFiles()
    {
        var draft=new ScreenCaptionDraft("Test","en","zh-CN");
        draft.Observe("Welcome","你好");
        var path=Path.Combine(root.FullName,"package.zip");
        await Assert.ThrowsAsync<IOException>(()=>draft.Save(path,root.FullName,root.FullName,default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>draft.Save(path,null,root.FullName,new CancellationToken(true)));
        Assert.Single(root.GetFiles());
        File.WriteAllText(path,"preserve");
        await Assert.ThrowsAsync<IOException>(()=>draft.Save(path,null,root.FullName,default));
        Assert.Equal("preserve",File.ReadAllText(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("user@example.com")]
    [InlineData("../test")]
    [InlineData("..")]
    public void RejectInvalidProjectNames(string name)=>Assert.False(ScreenCaptionDraft.ValidName(name));
}
