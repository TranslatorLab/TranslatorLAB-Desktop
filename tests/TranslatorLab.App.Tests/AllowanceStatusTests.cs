using TranslatorLab.Adapters;

namespace TranslatorLab.App.Tests;

public sealed class AllowanceStatusTests
{
    private static readonly OnlineAllowance Initial=new("5h · 90%",[new("5h",90)]);

    [Fact]
    public async Task OnlyAnActualDebitArmsAutomaticRefresh()
    {
        var status=new AllowanceStatus(Initial,19);
        Assert.False(status.ShouldRefresh(19,Environment.TickCount64+70000));
        Assert.False(status.ShouldRefresh(18,Environment.TickCount64));
        Assert.True(status.ShouldRefresh(18,Environment.TickCount64+70000));
        var next=new OnlineAllowance("5h · 87%",[new("5h",87)]);
        await status.RefreshAsync(18,_=>Task.FromResult<OnlineAllowance?>(next),default);
        Assert.Same(next,status.Value);
        Assert.False(status.Stale);
        Assert.False(status.ShouldRefresh(18,Environment.TickCount64+70000));
        Assert.True(status.ShouldRefresh(17,Environment.TickCount64+70000));
    }

    [Fact]
    public async Task AFailedReadPreservesTheLastKnownAmountAndItsTime()
    {
        var status=new AllowanceStatus(Initial,20);
        var measured=status.AsOf;
        await status.RefreshAsync(18,_=>throw new IOException("fixture"),default);
        Assert.Same(Initial,status.Value);
        Assert.Equal(measured,status.AsOf);
        Assert.True(status.Stale);
        Assert.False(status.Busy);
        Assert.False(status.ShouldRefresh(18,Environment.TickCount64+70000));
        await status.RefreshAsync(18,_=>Task.FromResult<OnlineAllowance?>(null),default);
        Assert.True(status.Stale);
        Assert.Equal(measured,status.AsOf);
    }

    [Fact]
    public async Task AnOverlappingOrSupersededReadCannotReplaceUsage()
    {
        var status=new AllowanceStatus(Initial,20);
        using var cancel=new CancellationTokenSource();
        var result=new TaskCompletionSource<OnlineAllowance?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending=status.RefreshAsync(17,_=>result.Task,cancel.Token);
        Assert.True(status.Busy);
        var calls=0;
        await status.RefreshAsync(17,_=>{calls++;return result.Task;},default);
        Assert.Equal(0,calls);
        cancel.Cancel();
        result.SetResult(new("7d · 0%",[new("7d",0)]));
        await pending;
        Assert.Same(Initial,status.Value);
        Assert.False(status.Busy);
        Assert.False(status.Stale);
    }

    [Fact]
    public async Task UnknownEndpointsNeverReceiveAnAccountRequest()
    {
        var adapter=new ChatAdapter("https://example.invalid","fixture","",10);
        var project=new GameProject{Id="test",ExecutablePath="Demo.exe"};
        var custom=new ProjectConnection(project,"custom","demo","fixture",10,adapter);
        Assert.False(custom.SupportsUsage);
        Assert.Null(await custom.ReadUsageAsync(default));
        var mismatch=new ProjectConnection(project,"deepseek","demo","fixture",10,adapter);
        Assert.Null(await mismatch.ReadUsageAsync(default));
        Assert.Equal(10,mismatch.Remaining);
    }
}
