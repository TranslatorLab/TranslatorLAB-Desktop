namespace EnCn.LiveTranslator.App.Tests;

public sealed class SessionCommandPresentationTests
{
    private static SessionCommandPresentation Commands(bool idle = false, bool starting = false,
        bool stopping = false, bool offlineOnly = false, bool offlineEnabled = false,
        bool attaching = false, bool sameProject = true, bool offlineStartup = false,
        bool hasProject = true, bool blocked = false) => SessionCommandPresentation.Create(
            hasProject, idle, starting, stopping, offlineOnly, offlineEnabled, attaching,
            sameProject, offlineStartup, blocked);

    [Fact]
    public void IdleProjectCanStartLiveOrOfflineButHasNoStopAction()
    {
        var controls = Commands(idle: true);
        Assert.True(controls.LaunchVisible && controls.LaunchEnabled && controls.OfflineEnabled);
        Assert.False(controls.StopVisible);
        Assert.Equal("离线翻译", controls.OfflineLabel);
    }

    [Theory]
    [InlineData(true, "暂停离线")]
    [InlineData(false, "离线翻译")]
    public void OwnedOfflineSessionKeepsLiveLaunchAndWholeSessionStop(bool enabled, string label)
    {
        var controls = Commands(offlineOnly: true, offlineEnabled: enabled);
        Assert.True(controls.LaunchVisible && controls.LaunchEnabled && controls.StopVisible && controls.OfflineEnabled);
        Assert.Equal(label, controls.OfflineLabel);
    }

    [Fact]
    public void SelectingAnotherProjectDoesNotLaunchIntoTheOwnedOfflineSession()
    {
        var controls = Commands(offlineOnly: true, offlineEnabled: true, sameProject: false);
        Assert.True(controls.LaunchVisible && controls.StopVisible);
        Assert.False(controls.LaunchEnabled || controls.OfflineEnabled);
    }

    [Fact]
    public void LiveSessionUsesExistingStopAndCanToggleWholeProjectWork()
    {
        var controls = Commands(offlineEnabled: true);
        Assert.False(controls.LaunchVisible || controls.LaunchEnabled);
        Assert.True(controls.StopVisible && controls.OfflineEnabled);
    }

    [Fact]
    public void OfflineStartupOwnsItsCancelButton()
    {
        var controls = Commands(starting: true, offlineStartup: true);
        Assert.True(controls.OfflineEnabled);
        Assert.False(controls.LaunchEnabled || controls.StopVisible);
        Assert.Equal("取消离线启动", controls.OfflineLabel);
    }

    [Fact]
    public void AttachmentPreventsDuplicateStartsAndBackgroundToggleWhileStopRemains()
    {
        var controls = Commands(offlineOnly: true, offlineEnabled: true, attaching: true);
        Assert.False(controls.LaunchEnabled || controls.OfflineEnabled);
        Assert.True(controls.StopVisible);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    public void ShutdownSetupOrNoProjectDisablesNewActions(bool stopping, bool blocked, bool noProject)
    {
        var controls = Commands(idle: !stopping, stopping: stopping, blocked: blocked, hasProject: !noProject);
        Assert.False(controls.LaunchEnabled || controls.OfflineEnabled);
    }

    [Theory]
    [InlineData("离线翻译")]
    [InlineData("暂停离线")]
    [InlineData("取消离线启动")]
    [InlineData("离线扫描中")]
    [InlineData("离线翻译中")]
    [InlineData("离线已暂停")]
    [InlineData("当前游戏优先")]
    [InlineData("后台连续翻译")]
    [InlineData("当前位置续译")]
    public void NewCommandAndPhaseLabelsHaveBothUiTranslations(string text)
    {
        Assert.True(UiStrings.Contains(text));
        Assert.NotEqual(text, UiStrings.Translate(text, "en"));
        Assert.NotEqual(text, UiStrings.Translate(text, "zh-Hant"));
    }

    [Fact]
    public void OfflineProgressExplainsScanPauseAndLivePriorityWithoutClaimingPausedLiveWork()
    {
        Assert.Equal("离线扫描中", new OfflineProgressPresentation(true, true, false, 10, true).Phase);
        Assert.Equal("离线已暂停", new OfflineProgressPresentation(false, false, false, 10, true).Phase);
        Assert.Equal("离线已暂停", new OfflineProgressPresentation(false, true, false, 10, true).Phase);
        Assert.Null(new OfflineProgressPresentation(false, false, false, 10, false).Phase);
        Assert.Equal("当前游戏优先", new OfflineProgressPresentation(true, false, true, 10, false).Phase);
        Assert.Equal("当前位置续译", new OfflineProgressPresentation(true, false, false, 10, false).Phase);
        Assert.Equal("后台连续翻译", new OfflineProgressPresentation(true, false, false, 10, true).Phase);
    }
}
