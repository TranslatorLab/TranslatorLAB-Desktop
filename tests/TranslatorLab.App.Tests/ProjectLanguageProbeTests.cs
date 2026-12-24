using TranslatorLab.App;
using Selection = TranslatorLab.App.ProjectLanguageProbe.Selection;

namespace TranslatorLab.App.Tests;

public sealed class ProjectLanguageProbeTests
{
    private static readonly Selection First = new("A", @"C:\Example\A.exe", "auto", "zh-CN");

    [Fact]
    public void IndependentGameDefaultsToAutoAndExistingAndInheritedSourcesSurvive()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var projects = new List<GameProject>();
        var store = new GameProjectStore(Path.Combine(root, "projects.json"));
        var parent = store.GetOrAdd(projects, Path.Combine(root, "original.exe"), "ja", "zh-TW");
        var fresh = store.GetOrAdd(projects, Path.Combine(root, "new.exe"),
            ProjectLanguageProbe.NewSource(null), "zh-TW");
        var reopened = store.GetOrAdd(projects, parent.ExecutablePath, ProjectLanguageProbe.NewSource(null), "en");
        Assert.Equal("auto", fresh.SourceLanguage);
        Assert.Equal("zh-TW", fresh.TargetLanguage);
        Assert.Equal("ja", ProjectLanguageProbe.NewSource(parent));
        Assert.Equal("ja", reopened.SourceLanguage);
        Assert.Equal("zh-TW", reopened.TargetLanguage);
        Assert.Equal(2, projects.Count);
    }

    [Fact]
    public async Task SubmittedSnapshotUsesGameDirectoryAndOnlyDetectedTargetIsAdvertised()
    {
        var root = Directory.CreateTempSubdirectory("project-language-");
        try
        {
            var path = Path.Combine(root.FullName, "Sample.exe");
            File.WriteAllBytes(path, []);
            File.WriteAllText(Path.ChangeExtension(path, ".py"), "# RENPY_SEARCHPATH");
            root.CreateSubdirectory("renpy");
            var tl = root.CreateSubdirectory("game/tl/schinese");
            var script = Path.Combine(tl.FullName, "strings.rpy");
            File.WriteAllText(script, "translate schinese strings:\n    old \"Open settings\"\n    new \"打开设置\"\n");
            var probe = new ProjectLanguageProbe();
            var manual = First with { Executable = path, Source = "ja" };
            await probe.SelectAsync(manual);
            Assert.Equal("schinese", probe.Current?.TargetName);
            Assert.Contains("手动选择 · 日语", probe.Summary("zh-Hans"));
            Assert.Contains("逐项核对", probe.Summary("zh-Hans"));
            Assert.DoesNotContain("全部", probe.Summary("zh-Hans"));
            Assert.Contains("Each entry", probe.Summary("en"));
            Assert.Contains("逐項核對", probe.Summary("zh-Hant"));
            await probe.SelectAsync(manual with { Target = "ru" });
            Assert.Null(probe.Current?.TargetName);
            Assert.DoesNotContain("自带", probe.Summary("zh-Hans"));
            Assert.Single(root.EnumerateFiles("*", SearchOption.AllDirectories).Where(f => f.Extension == ".rpy"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("What are you doing here?", "We should go and see the station.", "en", "英语")]
    [InlineData("今日はいい天気ですね。", "これから駅まで歩きましょう。", "ja", "日语")]
    public async Task AutoBadgeReflectsActualBaseScriptWithoutChangingSelection(
        string first, string second, string code, string label)
    {
        var root = Directory.CreateTempSubdirectory("auto-badge-");
        try
        {
            var path = Path.Combine(root.FullName, "Sample.exe");
            File.WriteAllBytes(path, []);
            File.WriteAllText(Path.ChangeExtension(path, ".py"), "# RENPY_SEARCHPATH");
            root.CreateSubdirectory("renpy");
            var data = root.CreateSubdirectory("game");
            File.WriteAllText(Path.Combine(data.FullName, "script.rpy"),
                $"label start:\n    \"{first}\"\n    \"{second}\"\n    return\n");
            var probe = new ProjectLanguageProbe();
            await probe.SelectAsync(First with { Executable = path });
            Assert.Equal("auto", probe.Selected?.Source);
            Assert.Equal(code, probe.Current?.Source);
            Assert.Contains("AUTO · " + label, probe.Summary("zh-Hans"));
            Assert.False(probe.Failed);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task ChangingProjectCancelsEarlierReadAndLateResultCannotReplaceCurrentLanguage()
    {
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new ProjectLanguageProbe((key, token) =>
        {
            if (key.Id == "A")
            {
                started.TrySetResult(token);
                release.Wait(TimeSpan.FromSeconds(10));
                return new("en", "schinese");
            }
            return new("ja", null);
        });
        var delayed = probe.SelectAsync(First);
        var firstToken = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(delayed, probe.SelectAsync(First));
        Assert.True(probe.Checking);
        var second = First with { Id = "B", Executable = @"C:\Example\B.exe" };
        var next = probe.SelectAsync(second);
        release.Set();
        Assert.True(firstToken.IsCancellationRequested);
        await Task.WhenAll(delayed, next);
        Assert.Equal(second, probe.Selected);
        Assert.Equal("auto", probe.Selected?.Source);
        Assert.Contains("AUTO · 日语", probe.Summary("zh-Hans"));
        Assert.DoesNotContain("自带", probe.Summary("zh-Hans"));
        await probe.SelectAsync(null);
        Assert.Null(probe.Current);
        Assert.Null(probe.Summary("en"));
    }

    [Fact]
    public async Task RapidSelectionAndCloseDoNotLaunchObsoleteScans()
    {
        var scans = new List<Selection>();
        var probe = new ProjectLanguageProbe((key, _) =>
        {
            scans.Add(key);
            return new("en", null);
        });
        var first = probe.SelectAsync(First);
        var second = probe.SelectAsync(First with { Id = "B" });
        await probe.SelectAsync(null);
        await Task.WhenAll(first, second);
        Assert.Empty(scans);
        Assert.False(probe.Checking);
        Assert.Null(probe.Selected);
    }

    [Fact]
    public async Task CompletedChecksAreReusedOnlyForSameGamePathAndPair()
    {
        int count = 0;
        var probe = new ProjectLanguageProbe((_, _) =>
        {
            count++;
            return new("en", null);
        });
        await probe.SelectAsync(First);
        await probe.SelectAsync(First with { Id = "B" });
        await probe.SelectAsync(First);
        Assert.Equal(2, count);
        Assert.Equal("auto", probe.Selected?.Source);
        Assert.Contains("AUTO · English", probe.Summary("en"));
        await probe.SelectAsync(First with { Executable = @"C:\New\A.exe" });
        await probe.SelectAsync(First with { Executable = @"C:\New\A.exe", Source = "ja" });
        Assert.Contains("Manual · Japanese", probe.Summary("en"));
        await probe.SelectAsync(First with { Executable = @"C:\New\A.exe", Source = "ja", Target = "zh-TW" });
        Assert.Equal(5, count);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    public async Task ChineseBaseDoesNotImplyACompleteTargetLayer(string target)
    {
        var probe = new ProjectLanguageProbe((_, _) => new("auto", null, BaseLanguage: "zh"));
        await probe.SelectAsync(First with { Target = target });
        Assert.Contains("检测到中文原文", probe.Summary("zh-Hans"));
        Assert.DoesNotContain("自带", probe.Summary("zh-Hans"));
        Assert.DoesNotContain("已完成", probe.Summary("zh-Hans"));
    }

    [Fact]
    public async Task FailedInspectionDoesNotBlockSelectionOrPoisonLaterVisits()
    {
        int attempts = 0;
        var probe = new ProjectLanguageProbe((_, _) =>
            ++attempts == 1 ? throw new IOException() : new("auto", null));
        await probe.SelectAsync(First);
        Assert.True(probe.Failed);
        Assert.False(probe.Checking);
        await probe.SelectAsync(null);
        await probe.SelectAsync(First);
        Assert.False(probe.Failed);
        Assert.Contains("按文本识别", probe.Summary("zh-Hans"));
    }
}
