using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.IO;
using System.Net.Http;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private CancellationTokenSource? _dlss5InstallCancellation;
    private Task? _dlss5InstallTask;
    private int _dlss5InstallPercent;
    private string? _dlss5InstallError;

    private bool Dlss5NeedsInstall => !_dlss5Checking && !_dlss5RuntimePresent
        && _dlss5Capability is { IsSupported: false, ReasonCode: "runtime_missing" };

    private bool CanInstallDlss5 => _ready && !_previewMode && Dlss5NeedsInstall
        && CanUpdate && _uiState == RuntimeUiState.Idle && !_preparingHy;

    private void Dlss5SettingsClicked(object sender, RoutedEventArgs args)
    {
        _settingsReturnFocus = sender as Control;
        OpenSettingsOverlay("DLSS5 画面增强");
        RefreshDlss5Ui();
        TryQueueUi(() =>
        {
            if (SettingsOverlay.Visibility != Visibility.Visible) return;
            if (Dlss5NeedsInstall && Dlss5InstallButton.IsEnabled)
                Dlss5InstallButton.Focus(FocusState.Programmatic);
            else if (EnableDlss5CheckBox.IsEnabled)
                EnableDlss5CheckBox.Focus(FocusState.Programmatic);
            Dlss5SettingsPanel.StartBringIntoView(new BringIntoViewOptions
                { AnimationDesired = true, VerticalAlignmentRatio = 0 });
        });
    }

    private void RefreshDlss5Installer()
    {
        Dlss5InstallPanel.Visibility = Dlss5NeedsInstall ? Visibility.Visible : Visibility.Collapsed;
        if (!Dlss5NeedsInstall) return;
        var installing = _dlss5InstallCancellation is not null;
        var cancelling = _dlss5InstallCancellation?.IsCancellationRequested == true;
        Dlss5InstallButton.IsEnabled = installing ? !cancelling && _dlss5InstallPercent < 100 : CanInstallDlss5;
        Dlss5InstallButton.Content = UiText(cancelling ? "正在取消…" : installing ? "取消安装"
            : _dlss5InstallError is null ? "安装 DLSS5" : "重试安装 DLSS5");
        Dlss5InstallProgress.Visibility = installing ? Visibility.Visible : Visibility.Collapsed;
        Dlss5InstallProgress.Value = _dlss5InstallPercent;
    }

    private string Dlss5InstallStatus()
    {
        if (_dlss5InstallCancellation is null)
            return UiText(_uiState != RuntimeUiState.Idle ? "停止翻译后即可安装 DLSS5。"
                : _dlss5InstallError ?? "无需安装 DLSS5 也能正常翻译。");
        if (_dlss5InstallCancellation.IsCancellationRequested) return UiText("正在取消…");
        return UiText(_dlss5InstallPercent switch
        {
            < 80 => "正在下载组件 · 总进度 {0:P0}",
            < 85 => "正在校验组件 · 总进度 {0:P0}",
            _ => "正在安装组件 · 总进度 {0:P0}",
        }, _dlss5InstallPercent / 100.0);
    }

    private async void Dlss5InstallClicked(object sender, RoutedEventArgs args)
    {
        if (_dlss5InstallCancellation is { } active)
        {
            active.Cancel();
            RefreshDlss5Ui();
            return;
        }
        if (!CanInstallDlss5) return;
        _dlss5InstallTask = InstallDlss5Async();
        try { await _dlss5InstallTask; }
        finally { _dlss5InstallTask = null; }
    }

    private async Task InstallDlss5Async()
    {
        using var stop = new CancellationTokenSource();
        _setupCancellation = _dlss5InstallCancellation = stop;
        _dlss5InstallError = null;
        _dlss5InstallPercent = 0;
        try
        {
            UpdateTranslationEngineUi();
            UpdateShellSummary();
            var progress = new Progress<int>(value =>
            {
                if (_windowClosed || _closingRequested || _dlss5InstallCancellation != stop
                    || stop.IsCancellationRequested || _dlss5Checking || value <= _dlss5InstallPercent) return;
                _dlss5InstallPercent = Math.Clamp(value, 0, 100);
                RefreshDlss5Installer();
                Dlss5StatusTextBlock.Text = Dlss5InstallStatus();
            });
            await Task.Run(() => Dlss5Installer.InstallAsync(progress, stop.Token), stop.Token);
            // File installation and an actual GPU render are separate results.
            // Keep the saved enable/disable preference intact in both cases.
            await CheckDlss5CapabilityAsync();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            _dlss5InstallError = "已取消安装 DLSS5。";
        }
        catch (Exception error)
        {
            _dlss5InstallError = error switch
            {
                HttpRequestException or TimeoutException or OperationCanceledException =>
                    "无法从 GitHub 下载 DLSS5。请检查网络后重试。",
                InvalidDataException => "DLSS5 文件校验失败。请重新下载。",
                InvalidOperationException => "检测到不完整的 DLSS5 目录，已保留原文件。请先备份并移走 resources/dlss5/runtime 文件夹，再重试。",
                _ => "DLSS5 安装失败。请检查磁盘空间和目录写入权限后重试。",
            };
        }
        finally
        {
            if (_setupCancellation == stop) _setupCancellation = null;
            _dlss5InstallCancellation = null;
            if (!_windowClosed && !_closingRequested)
            {
                UpdateTranslationEngineUi();
                UpdateShellSummary();
            }
        }
    }
}
