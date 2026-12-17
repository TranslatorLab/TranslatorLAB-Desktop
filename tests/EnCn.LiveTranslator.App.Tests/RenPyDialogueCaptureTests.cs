using System.Diagnostics;
using System.Text;
namespace EnCn.LiveTranslator.App.Tests;

public sealed class RenPyDialogueCaptureTests
{
    [Fact]
    public void OnlyOneExactOriginalCanAuthorizeItsReplicaAndNoGameFilesAreWritten()
    {
        var root=Directory.CreateTempSubdirectory("lt-dialogue");
        var previous=GameLibrary.IsolatedRoot.Value;
        try
        {
            GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"中文资料库");
            var project=root.CreateSubdirectory("original");
            var game=new GameInfo(GameEngineKind.RenPy,Path.Combine(project.FullName,"Game.exe"),
                project.FullName,project.FullName,"8");
            var start=new ProcessStartInfo{FileName="replica.exe"};
            var name=RenPyDialogueCapture.Variable;
            start.Environment[name]="stale";
            Assert.Throws<InvalidDataException>(()=>RenPyDialogueCapture.Arm(game with {Engine=GameEngineKind.Godot}));
            var path=RenPyDialogueCapture.Arm(game);
            Assert.True(GameLibrary.Inside(GameLibrary.Root,path));
            Assert.False(File.Exists(path));
            RenPyDialogueCapture.Configure(start,game with {ExecutablePath=game.ExecutablePath+".other"});
            Assert.False(start.Environment.ContainsKey(name));
            RenPyDialogueCapture.Configure(start,game);
            Assert.Equal(path,Encoding.UTF8.GetString(Convert.FromBase64String(start.Environment[name]!)));
            RenPyDialogueCapture.Configure(start,game);
            Assert.False(start.Environment.ContainsKey(name));
            path=RenPyDialogueCapture.Arm(game);
            File.WriteAllText(path,"preserve");
            RenPyDialogueCapture.Configure(start,game);
            Assert.False(start.Environment.ContainsKey(name));
            Assert.Equal("preserve",File.ReadAllText(path));
            Assert.Empty(project.EnumerateFileSystemInfos());
        }
        finally
        {
            GameLibrary.IsolatedRoot.Value=previous;
            root.Delete(true);
        }
    }
}
