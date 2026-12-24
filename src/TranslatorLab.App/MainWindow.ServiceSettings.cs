using System.Diagnostics;
using Microsoft.UI.Xaml;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private CancellationTokenSource? _setupCancellation;

    private void SequentialTranslationClicked(object sender, RoutedEventArgs args)
    {
        if (!_ready || _previewMode || _closingRequested) return;
        var enabled = SequentialTranslationCheckBox.IsChecked == true;
        _runtime?.SetSequentialTranslation(enabled);
        if (_queuedSession is { OwnerStopping: false } queue && queue.Runtime != _runtime)
            queue.Runtime.SetSequentialTranslation(enabled);
        SaveSettings();
    }

    private async void TestHyModelClicked(object sender, RoutedEventArgs args)
    {
        if (_previewMode)
        { ServiceSetupStatusTextBlock.Text = UiText("界面预览 · 不加载模型或提交翻译。"); return; }
        if(_hyState==HyState.Downloading)
        {
            (_setupCancellation??_startupCancellation)?.Cancel();
            return;
        }
        if (_uiState != RuntimeUiState.Idle || _closingRequested || _setupCancellation is not null) return;
        var selected=Candidate;
        _inspectHy?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _setupCancellation = cancellation;
        UpdateTranslationEngineUi();
        UpdateShellSummary();
        try
        {
            ServiceSetupStatusTextBlock.Text="";
            var settings = ReadSettings();
            _settingsStore.Save(settings);
            HyChoice? trial=null;
            if(selected!=null)
            {
                ServiceSetupStatusTextBlock.Text=UiText("正在校验 HY 模型…");
                trial=await HyModels.IdentifyAsync(HyRoot,selected,cancellation.Token);
            }
            else await PrepareHyModelAsync(_=>{},cancellation.Token,null);
            OfflineTranslationProvider.ValidateSettings(settings,trial:trial,testing:true);
            ServiceSetupStatusTextBlock.Text = UiText("正在加载 HY 模型并检测翻译…");
            await using var provider = new OfflineTranslationProvider(trial:trial,testing:true);
            var clock = Stopwatch.StartNew();
            var result = await provider.TranslateAsync([new("hy-check", "dialogue", "How are you?")],
                settings, null, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if(string.IsNullOrWhiteSpace(result["hy-check"]))throw new System.IO.InvalidDataException();
            if(selected!=_activeHy || trial!=null || System.IO.File.Exists(System.IO.Path.Combine(HyRoot,"models/selected-hy.json")))
                HyModels.Save(HyRoot,trial);
            _activeHy=selected;
            _hyState=HyState.Ready;
            if (!_closingRequested && !_windowClosed)
                ServiceSetupStatusTextBlock.Text = UiText("HY 模型可用 · {0} · {1:N1} 秒 · {2}",
                    provider.DeviceDescription, clock.Elapsed.TotalSeconds, result["hy-check"]);
        }
        catch (OperationCanceledException)
        { if (!_closingRequested && !_windowClosed) ServiceSetupStatusTextBlock.Text = _hyState==HyState.Paused?"":UiText("已取消模型检测。"); }
        catch (Exception exception)
        { if (!_closingRequested && !_windowClosed) ServiceSetupStatusTextBlock.Text = UiText("HY 模型检测失败：{0}", UiText(exception.Message)); }
        finally
        {
            _setupCancellation = null;
            if (!_windowClosed) { UpdateTranslationEngineUi(); UpdateShellSummary(); if(_hyState==HyState.Paused || _hyState==HyState.Checking || selected!=_activeHy)InspectHyModel(); }
        }
    }

    private void CancelSetupClicked(object sender, RoutedEventArgs args) => _setupCancellation?.Cancel();
}
