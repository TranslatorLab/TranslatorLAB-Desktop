using EnCn.LiveTranslator.App;
namespace EnCn.LiveTranslator.App.Tests;

public sealed class HyModelsTests:IDisposable
{
    readonly string root=Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public async Task InspectionIsOfflineAndSeparatesMissingPausedAndBroken()
    {
        var file=Path.Combine(root,HyModelDownload.Relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Assert.Equal(HyState.Missing,(await HyModels.InspectAsync(root,null,default)).State);
        File.WriteAllBytes(file+".part",[1,2,3]);
        Assert.Equal((HyState.Paused,3L),await HyModels.InspectAsync(root,null,default));
        File.Move(file+".part",file);
        Assert.Equal(HyState.Invalid,(await HyModels.InspectAsync(root,null,default)).State);
    }

    [Fact]
    public async Task ManualChoiceIsBoundToContentAndRollbackPreservesWeights()
    {
        Directory.CreateDirectory(HyModels.Folder(root));
        var file=HyModels.FileFor(root,"new model.gguf");
        File.WriteAllText(file,"GGUFfixture");
        File.WriteAllText(file+".part","tmp");
        Assert.Equal("new model.gguf",Assert.Single(HyModels.List(root)));
        var choice=await HyModels.IdentifyAsync(root,"new model.gguf",default);
        HyModels.Save(root,choice);
        Assert.Equal(choice,HyModels.Read(root));
        await HyModels.VerifyAsync(root,choice,default);
        File.WriteAllText(file,"GGUFchanged");
        await Assert.ThrowsAsync<InvalidDataException>(()=>HyModels.VerifyAsync(root,choice,default));
        File.WriteAllText(file,"invalid");
        await Assert.ThrowsAsync<InvalidDataException>(()=>HyModels.IdentifyAsync(root,choice.Name,default));
        Assert.Equal(choice,HyModels.Read(root));
        HyModels.Save(root,null);
        Assert.Null(HyModels.Read(root));
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData("../outside.gguf")]
    [InlineData("file.gguf.part")]
    [InlineData("C:\\model.gguf")]
    [InlineData("other:alt.gguf")]
    public void RejectsUnsafeNames(string name)=>Assert.Throws<InvalidDataException>(()=>HyModels.FileFor(root,name));
    public void Dispose()=>Directory.Delete(root,true);
}
