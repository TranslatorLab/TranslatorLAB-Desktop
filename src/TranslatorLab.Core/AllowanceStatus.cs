namespace TranslatorLab.Adapters;

// The UI owns this state. Analytics requests never call TranslateAsync or
// change the translation request counter. Throttle with a monotonic clock.
internal sealed class AllowanceStatus(OnlineAllowance? initial,int remaining)
{
    private int observed=remaining;
    private long lastAttempt=Environment.TickCount64;
    internal OnlineAllowance? Value { get; private set; }=initial;
    internal DateTimeOffset? AsOf { get; private set; }=initial==null?null:DateTimeOffset.Now;
    internal bool Stale { get; private set; }
    internal bool Busy { get; private set; }
    internal int Revision {get; private set;}

    internal bool ShouldRefresh(int left,long tick) =>
        !Busy && left!=observed && tick-lastAttempt>=60000;

    internal async Task RefreshAsync(int left,Func<CancellationToken,Task<OnlineAllowance?>> read,CancellationToken token)
    {
        if(Busy || token.IsCancellationRequested)return;
        Busy=true;
        Revision++;
        try
        {
            var value=await read(token);
            if(token.IsCancellationRequested)return;
            observed=left;
            lastAttempt=Environment.TickCount64;
            Stale=value==null;
            if(value==null)return;
            Value=value;
            AsOf=DateTimeOffset.Now;
        }
        catch(Exception) when(!token.IsCancellationRequested)
        {
            observed=left;
            lastAttempt=Environment.TickCount64;
            Stale=true;
        }
        catch(Exception) when(token.IsCancellationRequested) { }
        finally {Busy=false;Revision++;}
    }
}
