using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Text;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private Dlss5HotkeyService? _dlss5HotkeyService;
    private string _dlss5HotkeyValue = "F10";
    private string? _dlss5HotkeyError;
    private Action? _dlss5HotkeyAction;
    private ContentDialog? _dlss5HotkeyDialog;
    private bool _dlss5HotkeyDialogOpen;
    private Action<uint, bool, bool, bool, bool>? _dlss5HotkeyPreviewCaptureKey;

    private void InitializeDlss5Hotkey(string? savedValue, Action onPressed)
    {
        _dlss5HotkeyAction = onPressed;
        _dlss5HotkeyValue = savedValue ?? "F10";
        _dlss5HotkeyError = null;
        if (Dlss5HotkeyService.TryNormalizeHotkey(_dlss5HotkeyValue, out var normalized, out var parseError))
            _dlss5HotkeyValue = normalized;
        else
            _dlss5HotkeyError = parseError;
        if (!_previewMode && !_windowClosed && !_closingRequested)
        {
            try
            {
                EnsureDlss5HotkeyService();
                if (!_dlss5HotkeyService!.TrySetHotkey(_dlss5HotkeyValue, out var error))
                    _dlss5HotkeyError = error;
            }
            catch (Exception)
            {
                _dlss5HotkeyError = "快捷键暂时无法启用，请重新设置。";
            }
        }
        RefreshDlss5HotkeyUi();
    }

    private string GetDlss5HotkeySetting() => _dlss5HotkeyValue;

    private void EnsureDlss5HotkeyService()
    {
        if (_dlss5HotkeyService is not null || _previewMode) return;
        var service = new Dlss5HotkeyService(WinRT.Interop.WindowNative.GetWindowHandle(this));
        service.Pressed += () =>
        {
            if (!_windowClosed && !_closingRequested && !_dlss5HotkeyDialogOpen)
                _dlss5HotkeyAction?.Invoke();
        };
        service.RegistrationFailed += error =>
        {
            _dlss5HotkeyError = error;
            RefreshDlss5HotkeyUi();
        };
        service.RegistrationSucceeded += () =>
        {
            _dlss5HotkeyError = null;
            RefreshDlss5HotkeyUi();
        };
        _dlss5HotkeyService = service;
    }

    private void UpdateDlss5HotkeyActivation(bool enabled, nint targetWindow)
    {
        if (!enabled)
        {
            _dlss5HotkeyService?.SetEnabled(false);
            _dlss5HotkeyService?.SetTargetWindow(0);
            return;
        }
        if (_previewMode || _windowClosed || _closingRequested) return;
        try
        {
            EnsureDlss5HotkeyService();
            var service = _dlss5HotkeyService!;
            // A preference whose initial validation conflicted may become available
            // by the time the user enters the game. Retry only on this lifecycle update.
            if (enabled && service.CurrentHotkey != _dlss5HotkeyValue &&
                !service.TrySetHotkey(_dlss5HotkeyValue, out var error))
                _dlss5HotkeyError = error;
            service.SetTargetWindow(targetWindow);
            service.SetEnabled(enabled);
            if (service.IsRegistered) _dlss5HotkeyError = null;
            RefreshDlss5HotkeyUi();
        }
        catch (Exception)
        {
            _dlss5HotkeyError = "快捷键暂时无法启用，请重新设置。";
            RefreshDlss5HotkeyUi();
        }
    }

    private void RefreshDlss5HotkeyUi()
    {
        if (!_componentsReady || _windowClosed) return;
        if (RootGrid.FindName("Dlss5HotkeyButton") is Button button)
        {
            button.Content = string.IsNullOrEmpty(_dlss5HotkeyValue) ? UiText("未设置") : _dlss5HotkeyValue;
            button.IsEnabled = !_closingRequested && !_dlss5HotkeyDialogOpen && !_dlss5Checking &&
                _dlss5Capability is { IsSupported: true };
            ToolTipService.SetToolTip(button, UiText("点击录入暂停或恢复 DLSS5 的快捷键。"));
        }
        if (RootGrid.FindName("Dlss5HotkeyStatusTextBlock") is TextBlock status)
        {
            status.Text = UiText(_dlss5HotkeyError ?? "仅在游戏前台生效，按一次暂停，再按一次恢复。");
            status.Visibility = Visibility.Visible;
        }
    }

    private async void Dlss5HotkeyButtonClick(object sender, RoutedEventArgs args)
    {
        if (_dlss5HotkeyDialogOpen || _windowClosed || _closingRequested) return;
        _dlss5HotkeyDialogOpen = true;
        RefreshDlss5HotkeyUi();
        Dlss5HotkeyService? service = null;
        IDisposable? captureLease = null;
        Action<string>? capturedRegisteredKey = null;
        try
        {
            if (!_previewMode) EnsureDlss5HotkeyService();
            service = _dlss5HotkeyService;
            captureLease = service?.BeginCapture();
            var proposed = _dlss5HotkeyValue;
            var captureBox = new TextBox
            {
                IsReadOnly = true,
                IsSpellCheckEnabled = false,
                IsTextPredictionEnabled = false,
                FontSize = 22,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Text = string.IsNullOrEmpty(proposed) ? UiText("按下快捷键") : proposed,
                MinHeight = 56,
            };
            var hint = new TextBlock
            {
                Text = UiText("在上方按下快捷键，可搭配 Ctrl、Alt、Shift。Esc 取消，Delete 或 Backspace 清除。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
            };
            var errorText = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
                Visibility = Visibility.Collapsed,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 224, 96, 88)),
            };
            var panel = new StackPanel { Spacing = 14, MinWidth = 300, MaxWidth = 430 };
            panel.Children.Add(captureBox);
            panel.Children.Add(hint);
            panel.Children.Add(errorText);
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = RootGrid.ActualTheme,
                Title = UiText("设置 DLSS5 快捷键"),
                Content = panel,
                PrimaryButtonText = UiText("保存"),
                SecondaryButtonText = UiText("清除"),
                CloseButtonText = UiText("取消"),
                DefaultButton = ContentDialogButton.None,
            };
            _dlss5HotkeyDialog = dialog;
            void SetProposed(string value)
            {
                proposed = value;
                captureBox.Text = value.Length == 0 ? UiText("未设置") : value;
                errorText.Visibility = Visibility.Collapsed;
            }
            void ShowError(string? error)
            {
                errorText.Text = UiText(error ?? "快捷键暂时无法启用，请重新设置。");
                errorText.Visibility = Visibility.Visible;
            }
            void CaptureCandidate(uint key, bool control, bool alt, bool shift, bool windows)
            {
                if (Dlss5HotkeyService.TryCreateHotkey(key, control, alt, shift, windows,
                    out var value, out var error)) SetProposed(value);
                else ShowError(error);
            }
            // The isolated preview feeds the same capture parser and then invokes
            // the real dialog button. It cannot bypass native save validation.
            if (_previewMode) _dlss5HotkeyPreviewCaptureKey = CaptureCandidate;
            capturedRegisteredKey = SetProposed;
            if (service is not null) service.CapturePressed += capturedRegisteredKey;
            KeyEventHandler captureKey = (_, keyArgs) =>
            {
                var key = keyArgs.OriginalKey;
                if (key == VirtualKey.Escape)
                {
                    keyArgs.Handled = true;
                    dialog.Hide();
                    return;
                }
                if (key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl or
                    VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu or
                    VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift) return;
                var control = Dlss5HotkeyKeyDown(0x11);
                var alt = Dlss5HotkeyKeyDown(0x12);
                var shift = Dlss5HotkeyKeyDown(0x10);
                var windows = Dlss5HotkeyKeyDown(0x5B) || Dlss5HotkeyKeyDown(0x5C);
                if (!control && !alt && !shift && !windows && (key is VirtualKey.Delete or VirtualKey.Back))
                {
                    keyArgs.Handled = true;
                    SetProposed(string.Empty);
                    return;
                }
                CaptureCandidate((uint)key, control, alt, shift, windows);
                // Windows keys remain owned by the shell; only this focused capture box handles other keys.
                keyArgs.Handled = key is not (VirtualKey.LeftWindows or VirtualKey.RightWindows) && !windows;
            };
            captureBox.AddHandler(UIElement.PreviewKeyDownEvent, captureKey, true);
            dialog.Opened += (_, _) => captureBox.Focus(FocusState.Programmatic);
            dialog.SecondaryButtonClick += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                SetProposed(string.Empty);
                captureBox.Focus(FocusState.Programmatic);
            };
            dialog.PrimaryButtonClick += (_, eventArgs) =>
            {
                if (!Dlss5HotkeyService.TryNormalizeHotkey(proposed, out var normalized, out var error) ||
                    service is not null && !service.TrySetHotkey(normalized, out error))
                {
                    eventArgs.Cancel = true;
                    ShowError(error);
                    return;
                }
                _dlss5HotkeyValue = normalized;
                _dlss5HotkeyError = null;
            };
            var result = await dialog.ShowAsync();
            captureBox.RemoveHandler(UIElement.PreviewKeyDownEvent, captureKey);
            if (result == ContentDialogResult.Primary && !_windowClosed && !_closingRequested)
                SettingsChanged(sender, args);
        }
        catch (Exception)
        {
            _dlss5HotkeyError = "快捷键设置窗口未能打开，请稍后重试。";
        }
        finally
        {
            if (service is not null && capturedRegisteredKey is not null)
                service.CapturePressed -= capturedRegisteredKey;
            captureLease?.Dispose();
            _dlss5HotkeyDialog = null;
            _dlss5HotkeyPreviewCaptureKey = null;
            _dlss5HotkeyDialogOpen = false;
            RefreshDlss5HotkeyUi();
            UpdateDlss5HotkeyFromRuntime();
        }
    }

    private void DisposeDlss5Hotkey()
    {
        _dlss5HotkeyDialog?.Hide();
        _dlss5HotkeyService?.Dispose();
        _dlss5HotkeyService = null;
        _dlss5HotkeyAction = null;
    }

    private static bool Dlss5HotkeyKeyDown(int key) => (Dlss5GetKeyState(key) & 0x8000) != 0;
    [DllImport("user32.dll", EntryPoint = "GetKeyState")]
    private static extern short Dlss5GetKeyState(int key);
}
