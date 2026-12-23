using TranslatorLab.App;
namespace TranslatorLab.App.Tests;

public sealed class HyModelsTests:IDisposable
{
    readonly string root=Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public async Task PriorDefaultAndUnverifiedCustomCopyDoNotMasqueradeAsHy3()
    {
        var old=Path.Combine(root,"models","hy-mt2","Hy-MT2-1.8B-Q4_K_M.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        File.WriteAllText(old,"GGUFprevious");
        Directory.CreateDirectory(HyModels.Folder(root));
        var manual=HyModels.FileFor(root,HyModelDownload.FileName);
        File.WriteAllText(manual,"GGUFdifferent");
        Assert.Null(await HyModelDownload.VerifiedPathAsync(root,default));
        Assert.Equal(HyState.Missing,(await HyModels.InspectAsync(root,null,default)).State);
        var choice=await HyModels.IdentifyAsync(root,HyModelDownload.FileName,default);
        HyModels.Save(root,choice);
        Assert.Equal(HyState.Ready,(await HyModels.InspectAsync(root,HyModels.Read(root),default)).State);
        Assert.Equal("GGUFprevious",File.ReadAllText(old));
        Assert.Equal("GGUFdifferent",File.ReadAllText(manual));
        Assert.False(File.Exists(Path.Combine(root,HyModelDownload.Relative)));
    }

    [Fact]
    public async Task Hy2SettingsUpgradeDoesNotOverrideExplicitWeightsOrDevice()
    {
        Directory.CreateDirectory(HyModels.Folder(root));
        File.WriteAllText(HyModels.FileFor(root,"test.gguf"),"GGUFmanual");
        var selected=await HyModels.IdentifyAsync(root,"test.gguf",default);
        HyModels.Save(root,selected);
        var file=Path.Combine(root,"settings.json");
        File.WriteAllText(file,"""{"settingsVersion":10,"offlineTranslationModel":"hy-mt2","offlineTranslationDevice":"cpu","sourceLanguage":"ja","targetLanguage":"en"}""");
        var settings=new AppSettingsStore(file).Load();
        Assert.Equal("hy-mt3",settings.OfflineTranslationModel);
        Assert.Equal("cpu",settings.OfflineTranslationDevice);
        Assert.Equal("ja",settings.SourceLanguage);
        Assert.Equal("en",settings.TargetLanguage);
        Assert.Equal(selected,HyModels.Read(root));
        Assert.Contains("hy-mt2",File.ReadAllText(file));
    }

    [Fact]
    public void DefaultCatalogUsesOfficialPinnedHy3AndRecognizesLegacyAdapter()
    {
        Assert.Equal("models/hy-mt3/Hy-MT3-1.8B-Q4_K_M.gguf",HyModelDownload.Relative);
        Assert.Equal(1348432160L,HyModelDownload.Bytes);
        Assert.Equal("bae6e591103654ff43ef0de7d1492f6e6df1f955505f6bb2cc52e86fc399a942",HyModelDownload.Sha);
        Assert.Equal("https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/02969629feae5b30a9c084179517a5de188f8862/Hy-MT3-1.8B-Q4_K_M.gguf",HyModelDownload.Url);
        var model=new CatalogModel("hy-mt3",1,"hy-mt3-gguf-v1","Tencent","Apache-2.0",["multilingual"],
            HyModelDownload.Bytes,HyModelDownload.Sha,[HyModelDownload.Url]);
        model.Validate();
        Assert.True(model.IsDefault);
        Assert.Null(model.Name);
        var legacy=model with {Adapter="hy-mt2-gguf-v1",Sha256=new string('a',64)};
        legacy.Validate();
        Assert.False(legacy.IsDefault);
    }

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
