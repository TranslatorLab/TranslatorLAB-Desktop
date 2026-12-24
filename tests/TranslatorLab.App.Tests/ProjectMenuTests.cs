using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ProjectMenuTests
{
    private static GameProject Game(string id) => new()
    {
        Id = id, DisplayName = "Same title", ExecutablePath = Path.Combine(
            Path.GetTempPath(), "测试目录 (demo) & 100%", id, "Game.EXE")
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestTargetsClickedRowAfterReorderingAndRefresh(bool offline)
    {
        var projects = new List<GameProject> { Game("first"), Game("second") };
        var target = new ProjectMenuTarget(projects[1], projects);
        projects.Reverse();
        var fresh = projects[0] = projects[0] with { TargetLanguage = "ja" };
        var calls = 0;
        await target.RequestAsync(offline, (p, mode) => p == fresh && mode == offline,
            (p, mode) =>
            {
                Assert.Same(fresh, p);
                Assert.Equal(offline, mode);
                calls++;
                return Task.CompletedTask;
            });
        Assert.Equal(1, calls);
        Assert.Equal(Path.GetDirectoryName(fresh.ExecutablePath), target.Folder);
    }

    [Fact]
    public void Dlss5TargetsOnlyOneProjectAndRejectsDisabledOrFailedActions()
    {
        var projects = new List<GameProject> { Game("first"), Game("second") };
        var target = new ProjectMenuTarget(projects[1], projects);
        Assert.False(target.Current!.EnableDlss5);
        Assert.False(target.TrySetDlss5(true, _ => false, (_, _) => throw new InvalidOperationException()));
        Assert.False(target.TrySetDlss5(true, _ => true, (_, _) => false));
        Assert.False(target.Current!.EnableDlss5);
        Assert.True(target.TrySetDlss5(true, _ => true, (p, enabled) =>
        {
            projects[projects.IndexOf(p)] = p with { EnableDlss5 = enabled };
            return true;
        }));
        Assert.True(target.Current!.EnableDlss5);
        Assert.False(projects[0].EnableDlss5);
    }

    [Fact]
    public async Task RefusesStaleReboundOrBusyCommands()
    {
        var projects = new List<GameProject> { Game("old") };
        var target = new ProjectMenuTarget(projects[0], projects);
        static Task Unexpected(GameProject _, bool __) => throw new InvalidOperationException();
        await target.RequestAsync(false, (_, _) => false, Unexpected);
        projects[0] = Game("other") with { Id = "old" };
        Assert.Null(target.Folder);
        await target.RequestAsync(true, (_, _) => true, Unexpected);
        Assert.False(target.TrySetDlss5(true, _ => true, (_, _) => throw new InvalidOperationException()));
        projects.Clear();
        Assert.Null(target.Current);
        await target.RequestAsync(false, (_, _) => true, Unexpected);
    }

    [Theory]
    [InlineData("Game.exe")]
    [InlineData("relative/Game.exe")]
    [InlineData(@"C:\Demo\Game.cmd")]
    public void OnlyAnAbsoluteExecutableHasAnOpenableFolder(string path)
    {
        var project = Game("test") with { ExecutablePath = path };
        Assert.Null(new ProjectMenuTarget(project, [project]).Folder);
    }

    [Theory]
    [InlineData("启动游戏", "啟動遊戲", "Start game")]
    [InlineData("优先离线翻译", "優先離線翻譯", "Prioritize offline translation")]
    [InlineData("打开游戏目录", "開啟遊戲資料夾", "Open game folder")]
    [InlineData("为此游戏启用 DLSS5", "為此遊戲啟用 DLSS5", "Enable DLSS5 for this game")]
    public void CommandsUseApplicationLocalization(string source, string traditional, string english)
    {
        Assert.True(UiStrings.Contains(source));
        Assert.Equal(source, UiStrings.Translate(source, "zh-Hans"));
        Assert.Equal(traditional, UiStrings.Translate(source, "zh-Hant"));
        Assert.Equal(english, UiStrings.Translate(source, "en"));
        Assert.Equal(english, UiStrings.Translate(source, "unavailable"));
    }
}
