using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using TranslatorLab.Adapters;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorRenPyProjectTests : IDisposable, ITextAdapter
{
    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("creator-project-");
    private readonly string project, game, script, output, fonts;
    private readonly List<string> sent=[];
    public CreatorRenPyProjectTests()
    {
        project=root.CreateSubdirectory("work").FullName;
        game=root.CreateSubdirectory("work/game").FullName;
        script=Path.Combine(game,"script.rpy");
        output=Path.Combine(root.FullName,"result.zip");
        fonts=root.CreateSubdirectory("fonts").FullName;
        File.WriteAllText(Path.Combine(fonts,"NotoSansCJKsc-Regular.otf"),"OTTO-synthetic-font-fixture");
        File.WriteAllText(Path.Combine(fonts,"OFL.txt"),"SIL OPEN FONT LICENSE\nSynthetic test license fixture, not a real font distribution.\n");
    }
    public void Dispose()=>root.Delete(true);
    public Task<string> TranslateAsync(string text,string from,string to,CancellationToken token)
    {
        sent.Add(text);
        return Task.FromResult("译文"+sent.Count);
    }
    private Task<int> Run(CancellationToken token=default)
    {
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"Library");
        return CreatorExport.RunAsync(CreatorFormat.RenPyProject,project,output,
            new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},"test",new ApiTranslationProvider(this),null,token,fonts);
    }
    [Fact]
    public async Task DirectSourceIncludesDialogueChoiceAndScreenButNeverPythonOrSaves()
    {
        const string content="""
            define e = Character("Private")
            init -2 python:
                value = (
                    "Private token"
                )
            label start:
                $ token = "hidden"
                e happy "Welcome!"
                "Amy" "Good morning."
                'Good morning.'
                menu:
                    "Leave" if ready:
                        return
            screen controls():
                textbutton _("Options") action ShowMenu("Private menu")
                text "Preferences" style "private_style"
                id "window"
                style_prefix "navigation"
                variant "small"
                textbutton "Deutsch" action Language("german")
            style button:
                font "special.ttf"
            testcase intro:
                click "Invisible test step"
            testsuite global:
                before testcase:
                    assert "internal assertion"
            """;
        File.WriteAllText(script,content);
        foreach(var dir in new[]{"tl/old","saves","cache"})
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(game,dir)).FullName,"skip.rpy"),"\"private\"");
        string[] Files()=>Directory.GetFiles(project,"*",SearchOption.AllDirectories).Order().ToArray();
        var files=Files();
        Assert.Equal(5,await Run());
        Assert.Equal(new[]{"Welcome!","Good morning.","Leave","Options","Preferences"},sent);
        Assert.Equal(files,Files());
        Assert.Equal(content,File.ReadAllText(script));
        using var zip=ZipFile.OpenRead(output);
        string Read(string name)
        {
            using var reader=new StreamReader(zip.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }
        Assert.Contains("ctrl_shift_K_l",Read("game/zz_translatorlab_switch.rpy"));
        Assert.Contains("Leave",Read("TranslatorLAB-report.txt"));
        Assert.Contains("译文",Read("game/tl/live_translator_schinese/live_translator/strings.rpy"));
        Assert.DoesNotContain(zip.Entries,e=>e.Name=="script.rpy");
        var sums=Read("SHA256SUMS.txt");
        foreach(var entry in zip.Entries.Where(e=>e.Name!="SHA256SUMS.txt"))
        {
            using var stream=entry.Open();
            Assert.Contains(Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()+"  "+entry.FullName,sums);
        }
    }
    [Fact]
    public async Task NoExecutableOrArchiveFallback()
    {
        File.WriteAllText(Path.Combine(game,"archive.rpa"),"not a script");
        File.WriteAllText(script,"init python:\n    \"never\"\n");
        await Assert.ThrowsAsync<InvalidDataException>(()=>Run());
        Assert.Empty(sent);
        Assert.False(File.Exists(output));
    }
    [Fact]
    public async Task CancelLeavesNoPackage()
    {
        File.WriteAllText(script,"\"Welcome!\"");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Run(new CancellationToken(true)));
        Assert.Empty(sent);
        Assert.False(File.Exists(output));
    }
}
