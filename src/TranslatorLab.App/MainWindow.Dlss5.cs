using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TranslatorLab.App;

public partial class MainWindow
{
    // The saved preference is independent of the availability-gated checkbox.
    // A missing runtime or an unfinished probe must never persist a false choice.
    private bool _dlss5Preference;
    private bool _dlss5HardwareAccelerationPreference = true;
    private bool _dlss5Checking = true;
    private bool _applyingDlss5Ui;
    private bool _dlss5ProbeStarted;
    private Dlss5Capability? _dlss5Capability;
    private bool _dlss5RuntimePresent;
    private CancellationTokenSource? _dlss5CheckCancellation;
    private long _dlss5CheckGeneration;

    private void InitializeDlss5Support()
    {
        RefreshDlss5Ui();
        // Native previews inject only in-memory capability states. They never
        // resolve, launch or inspect the installed runtime or GPU.
        if (_previewMode) return;
        _ = CheckDlss5CapabilityAsync();
    }

    private async Task CheckDlss5CapabilityAsync()
    {
        if (_previewMode || _windowClosed || _closingRequested) return;
        CancelDlss5CapabilityCheck();
        var cancellation = new CancellationTokenSource();
        var generation = ++_dlss5CheckGeneration;
        _dlss5CheckCancellation = cancellation;
        _dlss5Checking = true;
        _dlss5Capability = null;
        _dlss5ProbeStarted = true;
        RefreshDlss5Ui();
        try
        {
            Dlss5Capability capability;
            bool installed = false;
            try
            {
                // Even the synchronous prefix of a component/GPU check runs off
                // the XAML thread. The UI continuation still belongs to this window.
                (capability, installed) = await Task.Run(async () =>
                {
                    var result = await Dlss5RuntimeSupport.Shared.CheckAsync(cancellation.Token);
                    return (result, result.IsSupported || Dlss5Installer.IsInstalled);
                }, cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                capability = new Dlss5Capability(false, "DLSS 5 运行支持检查未完成。");
            }

            ApplyDlss5CapabilityResult(generation, capability, cancellation.IsCancellationRequested, installed);
        }
        finally
        {
            if (ReferenceEquals(_dlss5CheckCancellation, cancellation))
                _dlss5CheckCancellation = null;
            cancellation.Dispose();
        }
    }

    private bool ApplyDlss5CapabilityResult(long generation, Dlss5Capability capability, bool cancelled,
        bool installed = false)
    {
        if (cancelled || _windowClosed || _closingRequested || generation != _dlss5CheckGeneration)
            return false;
        _dlss5Capability = capability;
        _dlss5RuntimePresent = installed;
        _dlss5Checking = false;
        RefreshDlss5Ui();
        return true;
    }

    private void CancelDlss5CapabilityCheck()
    {
        ++_dlss5CheckGeneration;
        var cancellation = _dlss5CheckCancellation;
        _dlss5CheckCancellation = null;
        cancellation?.Cancel();
    }

    private bool CanEditDlss5Preference => _ready && !_dlss5Checking
        && _dlss5Capability is { IsSupported: true }
        && _uiState == RuntimeUiState.Idle && !_closingRequested && !_windowClosed
        && _setupCancellation is null;

    private bool CanSetProjectDlss5(GameProject project) => _ready && !_previewMode && !_closingRequested
        && !_windowClosed && !_projectStoreBlocked && _gameProjectStore != null && !_removingProject
        && _projects.Any(p => p.Id == project.Id);

    private bool TrySetProjectDlss5(GameProject project, bool enabled)
    {
        if (!CanSetProjectDlss5(project)) return false;
        int index = _projects.FindIndex(p => p.Id == project.Id);
        var previous = _projects[index];
        if (previous.EnableDlss5 == enabled) return true;
        // Save before updating the selection, so a failed write never changes
        // the next launch. Do not reorder the list on a context-menu action.
        var updated = previous with { EnableDlss5 = enabled };
        var wasDirty = _projectsDirty;
        _projects[index] = updated;
        _projectsDirty = true;
        if (!TrySaveProjects())
        {
            _projects[index] = previous;
            _projectsDirty = wasDirty;
            return false;
        }
        GetProjectViewItem(updated);
        if (_selectedProject?.Id == project.Id)
        {
            _selectedProject = updated;
            _dlss5Preference = enabled;
            RefreshDlss5Ui();
        }
        return true;
    }

    private void Dlss5PreferenceChanged(object sender, RoutedEventArgs args)
    {
        if (!_componentsReady || _applyingDlss5Ui) return;
        if (!CanEditDlss5Preference)
        {
            RefreshDlss5Ui();
            return;
        }

        if (_selectedProject is not { } project
            || !TrySetProjectDlss5(project,EnableDlss5CheckBox.IsChecked == true)) RefreshDlss5Ui();
    }

    private void RefreshDlss5Ui()
    {
        if (!_componentsReady || _windowClosed) return;
        var supported = !_dlss5Checking && _dlss5Capability is { IsSupported: true };
        _applyingDlss5Ui = true;
        try
        {
            EnableDlss5CheckBox.IsEnabled = CanEditDlss5Preference && _selectedProject != null;
            EnableDlss5CheckBox.IsChecked = supported && _dlss5Preference;
            Dlss5HardwareAccelerationCheckBox.IsEnabled = CanEditDlss5Preference && _dlss5Preference;
            Dlss5HardwareAccelerationCheckBox.IsChecked = supported && _dlss5HardwareAccelerationPreference;
        }
        finally { _applyingDlss5Ui = false; }

        RefreshDlss5Installer();
        var detail = !_dlss5Checking && !supported && _dlss5Capability is { } capability
            ? LocalizeDlss5CapabilityReason(capability) : null;
        if (_runtime is not null && _uiState == RuntimeUiState.Running)
        {
            Dlss5StatusTextBlock.Text = FormatDlss5SessionStatus(_runtime.Dlss5Status, out detail);
            var display = _runtime.Dlss5DisplaySnapshot;
            if (!display.IsStopped && !string.IsNullOrWhiteSpace(display.FailureReason))
                Dlss5StatusTextBlock.Text = UiStrings.TranslateDlss5Error(display.FailureReason, _effectiveUiLanguage);
            else if (!display.IsStopped && display.IsPending)
                Dlss5StatusTextBlock.Text = UiText("正在等待游戏确认画面切换…");
            else if (!display.IsStopped && display.IsPaused)
                Dlss5StatusTextBlock.Text = UiText("DLSS5暂停中，当前显示原始画面。");
        }
        else if (_dlss5Checking)
            Dlss5StatusTextBlock.Text = UiText("正在检查 DLSS 5 运行支持…");
        else if (Dlss5NeedsInstall)
        {
            Dlss5StatusTextBlock.Text = Dlss5InstallStatus();
            detail = null;
        }
        else
        {
            var status = supported
                ? UiText(_dlss5Preference
                    ? "提前增强附近场景，准备完成后整体切换；视频按处理速度持续增强。"
                    : "已关闭，下次启动游戏时使用原始画面。")
                : detail ?? UiText("系统暂时不支持。");
            Dlss5StatusTextBlock.Text = _dlss5RuntimePresent ? UiText("DLSS5 已安装") + " · " + status : status;
        }
        ToolTipService.SetToolTip(Dlss5StatusTextBlock,
            string.IsNullOrWhiteSpace(detail) ? null : detail);
        RefreshDlss5HotkeyUi();
        UpdateDlss5HotkeyFromRuntime();
    }

    private void Dlss5HardwareAccelerationChanged(object sender, RoutedEventArgs args)
    {
        if (!_componentsReady || _applyingDlss5Ui) return;
        if (!CanEditDlss5Preference || !_dlss5Preference)
        {
            RefreshDlss5Ui();
            return;
        }

        _dlss5HardwareAccelerationPreference = Dlss5HardwareAccelerationCheckBox.IsChecked == true;
        RefreshDlss5Ui();
        SettingsChanged(sender, args);
    }

    private string FormatDlss5SessionStatus(string status, out string? diagnostic)
    {
        // Original diagnostics remain in the probe result/runtime log. Settings
        // use the structured cause in the selected language, never the raw payload.
        diagnostic = null;
        if (status.StartsWith("系统暂时不支持。", StringComparison.Ordinal))
        {
            var startupReason = _runtime?.Dlss5StartupSnapshot.FailureReason;
            diagnostic = !string.IsNullOrWhiteSpace(startupReason)
                ? UiStrings.TranslateDlss5Error(startupReason, _effectiveUiLanguage)
                : _dlss5Capability is { } capability ? LocalizeDlss5CapabilityReason(capability)
                : UiStrings.TranslateDlss5Error(null, _effectiveUiLanguage,
                    "DLSS5 检测遇到未识别的组件错误，请查看检测日志。");
            return UiText("DLSS 5：系统暂时不支持，继续使用原始画面和翻译功能。");
        }
        return UiStrings.Contains(status) ? UiText(status)
            : UiStrings.TranslateDlss5Error(status, _effectiveUiLanguage);
    }

    private string LocalizeDlss5CapabilityReason(Dlss5Capability capability)
    {
        if (capability.ReasonCode != "render_failed")
            return UiText(Dlss5FailureReason.Describe(capability.ReasonCode));
        return UiStrings.TranslateDlss5Error(capability.Message, _effectiveUiLanguage,
            "DLSS5 检测遇到未识别的组件错误，请查看检测日志。");
    }
}
