namespace TranslatorLab.App.Tests;

public sealed class IdleUpdateScheduleTests
{
    private static TimeSpan At(int seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void IdleAppFindsLaterReleaseWithoutRepeatingComponentChecks()
    {
        var schedule = new IdleUpdateSchedule();
        Assert.Equal(At(10), IdleUpdateSchedule.ActivityPoll);
        Assert.True(schedule.Poll(At(3), true, true)?.RefreshComponents);
        Assert.Null(schedule.Poll(At(122), true, true));
        Assert.False(schedule.Poll(At(123), true, true)?.RefreshComponents);
        Assert.False(schedule.Poll(At(243), true, true)?.RefreshComponents);
        Assert.True(schedule.Poll(At(3603), true, true)?.RefreshComponents);
    }

    [Fact]
    public void BusyStartupAndLongTranslationDoNotConsumeChecks()
    {
        var schedule = new IdleUpdateSchedule();
        Assert.Null(schedule.Poll(At(3), true, false));
        Assert.Null(schedule.Poll(At(123), true, false));
        Assert.True(schedule.Poll(At(133), true, true)?.RefreshComponents);
        Assert.Null(schedule.Poll(At(140), true, false));
        Assert.Null(schedule.Poll(At(150), true, true));
        Assert.False(schedule.Poll(At(163), true, true)?.RefreshComponents);
        Assert.Null(schedule.Poll(At(500), true, false));
        Assert.False(schedule.Poll(At(510), true, true)?.RefreshComponents);
        Assert.Null(schedule.Poll(At(520), true, true));
    }

    [Fact]
    public void DisabledChecksAndOptInNeverBypassBusyState()
    {
        var schedule = new IdleUpdateSchedule();
        Assert.Null(schedule.Poll(At(3), false, true));
        Assert.NotNull(schedule.Poll(At(13), true, true));
        schedule.Request(justEnabledInstall:true);
        Assert.Null(schedule.Poll(At(23), true, false));
        schedule.Request(); // Network recovered while busy.
        Assert.True(schedule.Poll(At(33), true, true)?.ReconsiderSeen);
        Assert.False(schedule.Poll(At(153), true, true)?.ReconsiderSeen);
        schedule.Request(justEnabledInstall:true);
        Assert.Null(schedule.Poll(At(163), false, true));
        Assert.False(schedule.Poll(At(173), true, true)?.ReconsiderSeen);
    }

    [Theory]
    [InlineData(true, true, true, false, false, false, true)]
    [InlineData(false, true, true, false, true, false, false)]
    [InlineData(true, false, true, false, true, false, false)]
    [InlineData(true, true, false, false, true, false, false)]
    [InlineData(true, true, true, true, false, false, false)]
    [InlineData(true, true, true, true, true, false, true)]
    [InlineData(true, true, true, true, true, true, false)]
    [InlineData(true, true, true, false, true, true, false)]
    public void InstallationRespectsSettingsDismissalAndRollback(bool checks, bool install, bool idle, bool seen,
        bool reconsider, bool rollback, bool expected) =>
        Assert.Equal(expected, IdleUpdateSchedule.AllowsAutomaticInstall(checks, install, idle, seen, reconsider, rollback));
}
