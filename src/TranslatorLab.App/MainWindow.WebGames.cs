using TranslatorLab.Adapters;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private CancellationTokenSource? _webStop;
    private Task? _webTask;
    private TranslationProgressSnapshot? _webProgress;
    private WebOfflineLease? _webLease;

    private bool IsLabelOnly(ProjectListFilter filter) => filter.LabelOnly &&
        (filter.Engine != ProjectEngine.Html || !filter.Select(_projects, _projectEngines).Any(p=>WebGameFiles.IsPage(p.ExecutablePath)));

    private async Task LaunchWebGameAsync(GameProject project, ProjectConnection? connection)
    {
        if (!CanUpdate || _webTask != null || _closingRequested) return;
        using var stop = new CancellationTokenSource();
        _webStop = _setupCancellation = stop;
        RefreshRemovalButtons();
        try
        {
            _webTask = RunWebGameAsync(project,connection,stop.Token);
            await _webTask;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_closingRequested && !_windowClosed) UpdateStatus(UiText("游戏项目操作失败：{0}",error.Message));
        }
        finally
        {
            _webStop = _setupCancellation = null;
            _webTask = null;
            _webProgress = null;
            if (!_closingRequested && !_windowClosed)
            {
                RefreshRemovalButtons();
                SetProjectIndicator(project.Id,ProjectIndicatorState.Stopped);
                SyncCommandBarSettings();
                UpdateShellSummary();
                UpdateTranslationProgress(null);
            }
        }
    }

    private async Task RunWebGameAsync(GameProject project,ProjectConnection? connection,CancellationToken token)
    {
        var options=ReadSettings();
        options.GameExecutable=project.ExecutablePath;
        options.UseHyTranslation();
        options.SessionAdapter=connection?.AdapterFor(project);
        var key=project.Id+"|"+options.SourceLanguage+"|"+options.TargetLanguage;
        SetProjectIndicator(project.Id,ProjectIndicatorState.Translating);
        SyncCommandBarSettings();
        var summary = UiText("网页游戏使用独立存档。请先保存进度再关闭窗口。按 Ctrl + Shift + L 切换译文。");
        var consent = UpdateDialog(UiText("网页游戏"),summary + "\n\n" + project.Title + " · " + (connection?.Name ?? "HY"),"启动游戏");
        using (token.Register(()=>DispatcherQueue.TryEnqueue(()=>consent.Hide())))
            if (await consent.ShowAsync() != Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary) return;
        token.ThrowIfCancellationRequested();
        await using var web = await Task.Run(()=>WebGameTranslation.Open(options,token),token);
        if(connection==null) await PrepareHyModelAsync(text=>SessionHintTextBlock.Text=text,token,HyModels.Read(HyRoot));
        token.ThrowIfCancellationRequested();
        void Progress()
        {
            if (_windowClosed || _closingRequested || token.IsCancellationRequested) return;
            _webProgress = new(web.Total,web.Completed,IsCatalogInitialized:true);
            _progressHistory.Remember(key,new(_webProgress),null);
            SessionHintTextBlock.Text=UiText("HTML 已读取 {0:N0} 条，已有译文 {1:N0} 条。",web.Total,web.Completed);
            UpdateTranslationProgress(null);
        }
        Progress();
        var window = new WebGameWindow(project.Title + " · TranslatorLAB · Ctrl + Shift + L");
        await window.RunAsync(project.ExecutablePath, web.Source.Tavern, web.Profile, web.Known,
            async (texts,ct) =>
            {
                try
                {
                    var results=await web.TranslateAsync(texts,ct).ConfigureAwait(false);
                    DispatcherQueue.TryEnqueue(Progress);
                    return results;
                }
                catch(Exception e) when(e is not OperationCanceledException)
                {
                    DispatcherQueue.TryEnqueue(()=>{ if(!token.IsCancellationRequested && !_closingRequested && !_windowClosed)
                        UpdateStatus(UiText("游戏项目操作失败：{0}",e.Message)); });
                    throw;
                }
            },token);
    }

    // Keep HTML pretranslation in the usual queue and reuse its pause, stop,
    // retry and project scope rules without starting any browser or game.
    private sealed class WebOfflineLease(MainWindow owner,GameProject project,WebGameTranslation web,bool reserved)
        : IOfflineProjectSession
    {
        private readonly CancellationTokenSource stop=new();
        private volatile bool paused;
        private Task? work;
        private volatile OfflineTranslationSnapshot snapshot=new(true,false,web.Total,web.Completed,web.Total-web.Completed,false);
        public OfflineTranslationSnapshot Progress => snapshot;
        public int CachedLines => web.Cached;
        public void SetPaused(bool value) => paused=value;
        public void Attach()
        {
            owner._webLease=this;
            owner.SyncCommandBarSettings();
            work=Task.Run(Run);
        }
        private async Task Run()
        {
            try
            {
                foreach(var batch in web.Source.Texts.Where(t=>!web.Known.ContainsKey(t)).Chunk(20))
                {
                    while(paused) await Task.Delay(120,stop.Token);
                    stop.Token.ThrowIfCancellationRequested();
                    await web.TranslateAsync(batch,stop.Token);
                    snapshot=snapshot with {CompletedLines=web.Completed,RemainingLines=web.Total-web.Completed,
                        ProgressVersion=snapshot.ProgressVersion+1};
                }
                snapshot=snapshot with {IsFinished=true};
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested)
            {snapshot=snapshot with {WasCancelled=true};}
            catch(Exception error)
            {
                snapshot=snapshot with {IsFinished=true,HasError=true,FaultStage=OfflineFaultStage.Translate,
                    Failure=new(snapshot.RemainingLines,0,[]) { ServiceError=owner._queueOnline?.Error }};
                owner.DispatcherQueue.TryEnqueue(()=>{
                    if (!owner._closingRequested && !owner._windowClosed)
                        owner.UpdateStatus(owner.UiText("游戏项目操作失败：{0}",error.Message));
                });
            }
        }
        public void Detach()
        {
            if (owner._webLease!=this) return;
            owner._webLease=null;
            owner._manuallyPaused=false;
            var key=project.Id+"|"+project.SourceLanguage+"|"+project.TargetLanguage;
            owner._progressHistory.Remember(key,new(new(web.Total,web.Completed,IsCatalogInitialized:true),snapshot.Failure,FaultStage:snapshot.FaultStage),owner._progressOwnerKey);
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                stop.Cancel();
                if(work!=null) await work.ConfigureAwait(false);
                await web.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                stop.Dispose();
                if (reserved) Interlocked.Decrement(ref owner._queueAcceleratorOwners);
            }
        }
    }
}
