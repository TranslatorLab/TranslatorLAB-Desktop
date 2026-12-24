using System.Diagnostics;
using static TranslatorLab.App.RecoveryInstall;

namespace TranslatorLab.App.Tests;

public sealed class UpdaterFileTests : IDisposable
{
    private const string Viewer="resources/caption-viewer/TranslatorLab.Captions.exe";
    private readonly string _root=Directory.CreateTempSubdirectory("tlab-update-lock-").FullName;
    private readonly string _work;
    private int _next;

    public UpdaterFileTests() => _work=Directory.CreateDirectory(Path.Combine(_root,".update-test")).FullName;
    public void Dispose() => Directory.Delete(_root,true);

    private string Target(string name) => Path.Combine(_root,name);
    private string Stage(ActionRow row) => Path.Combine(_work,row.Stage);
    private ActionRow Change(string name,string? before="previous",string? after="updated")
    {
        var target=Target(name);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var stage=Path.Combine(_work,_next++ + ".new");
        if(before!=null)File.WriteAllText(target,before);
        if(after!=null)File.WriteAllText(stage,after);
        return new(name,Existing(target),Existing(stage),Path.GetFileName(stage));
    }

    [Theory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.None)]
    public async Task BriefLockOnReadOrReplacementWaitsAndKeepsOriginalBackup(FileShare sharing)
    {
        if(!OperatingSystem.IsWindows())return;
        var row=Change(Viewer);
        using var locked=File.Open(Target(Viewer),FileMode.Open,FileAccess.Read,sharing);
        var install=Task.Run(()=>CommitFiles(_root,_work,[row]));
        await Task.Delay(250);
        var waiting=!install.IsCompleted;
        locked.Dispose();
        await install;
        Assert.True(waiting);
        Assert.Equal("updated",File.ReadAllText(Target(Viewer)));
        Assert.Equal("previous",File.ReadAllText(Stage(row)+".bak"));
        Assert.False(File.Exists(Stage(row)));
    }

    [Fact]
    public void PersistentViewerLockNamesFileAndRollsBackAllEarlierChanges()
    {
        if(!OperatingSystem.IsWindows())return;
        var earlier=Enumerable.Range(0,12).Select(i=>Change($"app/{i}.dll")).ToArray();
        var create=Change("app/added",before:null);
        var remove=Change("app/retired",after:null);
        var viewer=Change(Viewer);
        using var locked=File.Open(Target(Viewer),FileMode.Open,FileAccess.Read,FileShare.Read);
        bool started=false,rolledBack=false;
        var watch=Stopwatch.StartNew();
        var error=Assert.Throws<IOException>(()=>CommitFiles(_root,_work,[..earlier,create,remove,viewer],
            ()=>started=true,()=>rolledBack=true));
        Assert.Contains(Viewer,error.Message);
        Assert.Contains("字幕查看器",error.Message);
        Assert.InRange(watch.ElapsedMilliseconds,1000,30000);
        Assert.False(started);
        Assert.True(rolledBack);
        Assert.All(earlier,row=>Assert.Equal(row.Before,Existing(Target(row.Name))));
        Assert.False(File.Exists(Target(create.Name)));
        Assert.Equal(remove.Before,Existing(Target(remove.Name)));
        Assert.Equal(viewer.Before,Existing(Target(Viewer)));
        Assert.Equal(viewer.After,Existing(Stage(viewer)));
        Assert.False(File.Exists(Stage(viewer)+".bak"));
    }

    [Theory]
    [InlineData("target")]
    [InlineData("stage")]
    [InlineData("backup")]
    public async Task NoReplacementWhenInputsChangedDuringWait(string changed)
    {
        if(!OperatingSystem.IsWindows())return;
        var row=Change(Viewer);
        using var locked=File.Open(Target(Viewer),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        var install=Task.Run(()=>CommitFiles(_root,_work,[row]));
        await Task.Delay(220);
        if(changed=="target")locked.Write("external"u8);
        else File.WriteAllText(Stage(row)+(changed=="backup"?".bak":""),"external");
        locked.Dispose();
        var error=await Assert.ThrowsAsync<IOException>(()=>install);
        Assert.Contains("Concurrent change",error.Message);
        Assert.Equal(changed=="target"?"external":"previous",File.ReadAllText(Target(Viewer)));
        Assert.Equal(changed=="stage"?"external":"updated",File.ReadAllText(Stage(row)));
        Assert.Equal(changed=="backup",File.Exists(Stage(row)+".bak"));
    }

    [Fact]
    public async Task HealthFailureWaitsForTemporaryReaderBeforeRestoring()
    {
        if(!OperatingSystem.IsWindows())return;
        var row=Change(Viewer);
        var opened=new TaskCompletionSource<FileStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var install=Task.Run(()=>CommitFiles(_root,_work,[row],()=>
        {
            opened.SetResult(File.Open(Target(Viewer),FileMode.Open,FileAccess.Read,FileShare.Read));
            throw new IOException("health");
        }));
        using var locked=await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(220);
        locked.Dispose();
        var error=await Assert.ThrowsAsync<IOException>(()=>install);
        Assert.Equal("health",error.Message);
        Assert.Equal(row.Before,Existing(Target(Viewer)));
    }

    [Fact]
    public void ConflictDuringRollbackLeavesBackupAndDoesNotClearJournal()
    {
        var row=Change(Viewer);
        var cleaned=false;
        var error=Assert.Throws<AggregateException>(()=>CommitFiles(_root,_work,[row],()=>
        {
            File.WriteAllText(Target(Viewer),"external");
            throw new IOException("health");
        },()=>cleaned=true));
        Assert.Contains(Viewer,error.Message);
        Assert.False(cleaned);
        Assert.Equal("external",File.ReadAllText(Target(Viewer)));
        Assert.Equal(row.Before,Existing(Stage(row)+".bak"));
    }
}
