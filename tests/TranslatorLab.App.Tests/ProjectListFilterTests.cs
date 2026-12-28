using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ProjectListFilterTests
{
    private static GameProject Project(string id, string title, int days = 0) => new()
    {
        Id = id, DisplayName = title, ExecutablePath = Path.Combine("Folder-" + id, "Player.exe"),
        LastOpened = DateTimeOffset.UnixEpoch.AddDays(days)
    };

    private static readonly GameProject[] Projects =
    [
        Project("first", "Long name", 2), Project("second", "Long name", 1),
        Project("third", "Other", 3), Project("missing", "Short"), Project("pending", "Aa")
    ];

    private static Dictionary<string, ProjectEngine> Categories() => new()
    {
        ["first"] = ProjectEngine.RpgMaker, ["second"] = ProjectEngine.RenPy,
        ["third"] = ProjectEngine.RpgMaker, ["missing"] = ProjectEngine.Unknown
    };

    [Fact]
    public void EngineAndSearchIntersectWithoutMovingProjectsOrChangingIdentity()
    {
        var engines = Categories();
        var filter = new ProjectListFilter(ProjectEngine.RpgMaker, " LONG ");
        Assert.True(filter.Scoped);
        Assert.Same(Projects[0], Assert.Single(filter.Select(Projects, engines)));
        Assert.Same(Projects[2], Assert.Single((filter with { Search = "folder-THIRD" }).Select(Projects, engines)));
        Assert.Empty((filter with { Engine = ProjectEngine.Godot }).Select(Projects, engines));
        Assert.Empty((filter with { Search = "absent" }).Select(Projects, engines));
    }

    [Fact]
    public void UnknownDoesNotIncludePendingAndResetRestoresAllInRecentOrder()
    {
        var engines = Categories();
        var filter = new ProjectListFilter(ProjectEngine.Unknown, "");
        Assert.Same(Projects[3], Assert.Single(filter.Select(Projects, engines)));
        filter = new(null, "  ");
        Assert.False(filter.Scoped);
        Assert.Equal(new[] { "third", "first", "second", "pending", "missing" },
            filter.Select(Projects, engines).Select(p => p.Id));
        Assert.True((filter with { Search = "title" }).Scoped);
    }

    [Fact]
    public void DisplayOnlyFamiliesAreNotOfferedAsOfflineEngines()
    {
        Assert.True(new ProjectListFilter(ProjectEngine.Unreal, "").LabelOnly);
        Assert.True(new ProjectListFilter(ProjectEngine.Html, "").LabelOnly);
        Assert.False(new ProjectListFilter(ProjectEngine.RpgMaker, "").LabelOnly);
    }

    private sealed class Session(bool fail) : IOfflineProjectSession
    {
        public int CachedLines => 0;
        public OfflineTranslationSnapshot Progress => new(true, false, 1, fail ? 0 : 1, fail ? 1 : 0, false)
            { IsFinished = true, HasError = fail, FailedLines = fail ? 1 : 0 };
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task FilteredQueueKeepsOriginalIdsOnPromotionRetryAndFilterChange()
    {
        var engines = Categories();
        var filter = new ProjectListFilter(ProjectEngine.RpgMaker, "");
        var snapshot = filter.Select(Projects, engines);
        var queue = new OfflineProjectQueue { RestrictToInitialProjects = true };
        var opened = new List<string>();
        var denied = new List<bool>();
        bool promoted = false;
        await queue.RunAsync(snapshot, (project, _) =>
        {
            opened.Add(project.Id);
            return Task.FromResult<IOfflineProjectSession>(new Session(opened.Count == 1));
        }, (project, retry, _, _) =>
        {
            filter = new(ProjectEngine.RenPy, "");
            engines["second"] = ProjectEngine.RpgMaker;
            denied.Add(!queue.Prioritize(Projects[1]));
            if (!retry && project.Id == "third") promoted = queue.Prioritize(Projects[0]);
        }, _ => { }, default);
        Assert.True(promoted);
        Assert.All(denied, value => Assert.True(value));
        Assert.Equal(new[] { "third", "first", "third" }, opened);
    }

    [Theory]
    [InlineData("全部引擎", "全部引擎", "All engines")]
    [InlineData("未知", "未知", "Unknown")]
    [InlineData("按游戏引擎筛选", "依遊戲引擎篩選", "Filter by game engine")]
    [InlineData("离线翻译 {0} · {1}", "離線翻譯 {0} · {1}", "Translate {0} offline · {1}")]
    public void FilterLabelsAreLocalized(string key, string traditional, string english)
    {
        Assert.Equal(traditional, UiStrings.Translate(key, "zh-Hant"));
        Assert.Equal(english, UiStrings.Translate(key, "en"));
    }
}
