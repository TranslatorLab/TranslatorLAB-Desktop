using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private async Task<object> PreviewDlss5HotkeyAsync(string outputDirectory)
    {
        if (!_previewMode) throw new InvalidOperationException("快捷键验收只能运行在隔离预览进程。");
        var directory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(directory);
        var checks = new List<object>();
        var captures = new List<object>();
        var skipped = new List<string>();
        var passed = true;
        string? error = null;
        void Check(string name, bool ok, string detail)
        {
            passed &= ok;
            checks.Add(new { name, passed = ok, detail });
        }
        var originalValue = _dlss5HotkeyValue;
        var originalError = _dlss5HotkeyError;
        var foregroundBefore = HotkeyPreviewNative.GetForegroundWindow();
        var receiver = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Window? otherWindow = null;
        nint other = 0;
        const int competingId = 0x5E11;
        var competitorRegistered = false;
        Dlss5HotkeyService? service = null;
        var callbacks = 0;
        var capturesFromMessage = 0;
        var foregroundRestored = false;
        var foregroundChecksPerformed = false;
        try
        {
            await WaitForPreviewLoadedAsync();
            Check("isolated-preview", _runtime is null && _startupTask is null && _dlss5HotkeyService is null,
                "No game/session, no production hotkey instance; preview SaveSettings performs no profile writes.");
            if (_dlss5HotkeyService is not null) throw new InvalidOperationException("Unexpected existing preview hotkey service.");
            foreach (var (input, expected) in new[]
            {
                ("F10", "F10"), ("shift+control+f9", "Ctrl+Shift+F9"),
                ("Alt+7", "Alt+7"), ("a", "A"), ("Ctrl+Alt+Shift+F23", "Ctrl+Alt+Shift+F23"),
                ("Ctrl+NumPad2", "Ctrl+NumPad2"), ("", ""),
            })
                Check("parse-" + input, Dlss5HotkeyService.TryNormalizeHotkey(input, out var normalized, out _)
                    && normalized == expected, "Stable saved key spelling and modifier order.");
            foreach (var input in new[] { "Win+F10", "F12", "Alt+Tab", "Alt+F4", "Ctrl+Alt+Delete", "Ctrl+Ctrl+F10", "Ctrl+" })
                Check("reject-" + input, !Dlss5HotkeyService.TryNormalizeHotkey(input, out _, out var reason)
                    && !string.IsNullOrWhiteSpace(reason), "Reserved or malformed keys return a user-readable reason.");

            otherWindow = new Window
            {
                Title = "DLSS5 快捷键隔离验收",
                Content = new TextBlock { Text = "DLSS5 快捷键隔离验收", Margin = new Thickness(20) },
            };
            otherWindow.AppWindow.IsShownInSwitchers = false;
            otherWindow.AppWindow.MoveAndResize(new RectInt32(AppWindow.Position.X + 30, AppWindow.Position.Y + 30, 340, 140));
            other = WinRT.Interop.WindowNative.GetWindowHandle(otherWindow);
            service = new Dlss5HotkeyService(receiver);
            _dlss5HotkeyService = service;
            service.Pressed += () => callbacks++;
            service.CapturePressed += _ => capturesFromMessage++;
            const string initial = "Ctrl+Alt+Shift+F23";
            Check("native-save-while-inactive", service.TrySetHotkey(initial, out var initialError)
                && service.CurrentHotkey == initial && !service.IsRegistered,
                initialError ?? "Validation really registered the combination, then released it while no game target was enabled.");
            _dlss5HotkeyValue = initial;
            competitorRegistered = HotkeyPreviewNative.RegisterHotKey(other, competingId, 0x4007, 0x87);
            Check("native-conflict-fixture", competitorRegistered, "A different owned HWND reserves Ctrl+Alt+Shift+F24 using RegisterHotKey.");
            if (!competitorRegistered) throw new InvalidOperationException("The isolated conflict fixture key is unavailable.");

            // Focus changes are restricted to this isolated process. No keyboard input is injected.
            // The launcher's STARTUPINFO may hide the very first Show call. A
            // second normal Show/Activate request makes this owned window visible.
            AppWindow.Show(activateWindow: true);
            Activate();
            HotkeyPreviewNative.SetForegroundWindow(receiver);
            foregroundChecksPerformed = await TryWaitHotkeyPreviewAsync(
                () => HotkeyPreviewNative.IsWindowVisible(receiver) && HotkeyPreviewNative.GetForegroundWindow() == receiver);
            service.SetTargetWindow(receiver);
            service.SetEnabled(true);
            if (foregroundChecksPerformed)
                Check("foreground-registers", service.IsRegistered, "The actual target HWND is foreground and acquires the configured hotkey.");
            else skipped.Add("Foreground activation was denied after normal Show/Activate. Live foreground/message routing checks were not performed; native save/conflict/dialog checks continue.");
            var oldId = service.RegistrationId;
            var conflictAccepted = service.TrySetHotkey("Ctrl+Alt+Shift+F24", out var conflictError);
            Check("conflict-preserves-live-binding", !conflictAccepted && service.CurrentHotkey == initial
                && service.RegistrationId == oldId && (!foregroundChecksPerformed || service.IsRegistered)
                && !string.IsNullOrWhiteSpace(conflictError),
                (conflictError ?? "Expected actual ERROR_HOTKEY_ALREADY_REGISTERED.") + " Active=" + foregroundChecksPerformed);
            if (foregroundChecksPerformed)
            {
                HotkeyPreviewNative.SendMessage(receiver, 0x0312, oldId, (0x86 << 16) | 7);
                Check("standard-hotkey-message-routes", callbacks == 1, "Synthetic WM_HOTKEY with actual registration ID and standard key/modifier payload reaches the action once.");
                HotkeyPreviewNative.SendMessage(receiver, 0x0312, oldId, (0x85 << 16) | 7);
                Check("stale-key-payload-rejected", callbacks == 1, "An ID carrying a different key cannot toggle the current binding.");
                using (service.BeginCapture())
                    HotkeyPreviewNative.SendMessage(receiver, 0x0312, oldId, (0x86 << 16) | 7);
                Check("recording-suppresses-toggle", callbacks == 1 && capturesFromMessage == 1 && !service.IsCapturing,
                    "During recording, a registered key fills the capture path and does not toggle DLSS5.");
            }
            service.SetEnabled(false);
            Check("disabled-unregisters", !service.IsRegistered && service.CurrentHotkey == initial,
                "Disabling releases the OS registration without deleting the preference.");
            var releasedKey = HotkeyPreviewNative.RegisterHotKey(other, competingId + 1, 0x4007, 0x86);
            Check("disabled-key-really-available", releasedKey, "A different HWND can immediately reserve the former combination.");
            if (releasedKey) HotkeyPreviewNative.UnregisterHotKey(other, competingId + 1);
            service.SetEnabled(true);
            if (foregroundChecksPerformed)
            {
                otherWindow.AppWindow.Show(activateWindow: true);
                otherWindow.Activate();
                HotkeyPreviewNative.SetForegroundWindow(other);
                if (await TryWaitHotkeyPreviewAsync(() => HotkeyPreviewNative.GetForegroundWindow() == other))
                {
                    await Task.Delay(100);
                    Check("foreground-hook-releases", !service.IsRegistered, "Actual EVENT_SYSTEM_FOREGROUND releases registration after switching to the other owned window.");
                }
                else skipped.Add("The owned auxiliary window could not become foreground; foreground-leave release was not observed.");
                AppWindow.Show(activateWindow: true);
                Activate();
                HotkeyPreviewNative.SetForegroundWindow(receiver);
                if (await TryWaitHotkeyPreviewAsync(() => HotkeyPreviewNative.GetForegroundWindow() == receiver))
                {
                    await Task.Delay(100);
                    Check("foreground-hook-reacquires", service.IsRegistered, "The same foreground hook reacquires registration when the owned target becomes foreground again.");
                }
                else skipped.Add("The owned target could not regain foreground; reacquisition was not observed.");
            }
            otherWindow.AppWindow.Hide();

            var dialog = await OpenHotkeyPreviewDialogAsync();
            Check("dialog-really-opened", _dlss5HotkeyDialogOpen && service.IsCapturing && dialog.Content is FrameworkElement { ActualWidth: > 0 },
                "Production ContentDialog and capture lease are active.");
            _dlss5HotkeyPreviewCaptureKey!(0x87, true, true, true, false);
            InvokeHotkeyDialogButton(dialog, "PrimaryButton");
            await Task.Delay(160);
            Check("dialog-save-conflict-stays-open", _dlss5HotkeyDialogOpen && ReadSettings().Dlss5ToggleHotkey == initial
                && service.CurrentHotkey == initial && HotkeyDialogText(dialog).Any(text => text.Text.Contains("占用", StringComparison.Ordinal)),
                "The real Save button hits native registration conflict, shows the reason, and retains the previous setting.");
            captures.Add(await CaptureDialogContentAsync(dialog, directory, "hotkey-01-conflict.png"));
            _dlss5HotkeyPreviewCaptureKey!(0x85, true, true, true, false);
            InvokeHotkeyDialogButton(dialog, "CloseButton");
            await WaitHotkeyPreviewAsync(() => !_dlss5HotkeyDialogOpen, "cancel-dialog");
            Check("dialog-cancel-preserves-preference", ReadSettings().Dlss5ToggleHotkey == initial && service.CurrentHotkey == initial,
                "Changing the recorded proposal and cancelling commits nothing.");

            dialog = await OpenHotkeyPreviewDialogAsync();
            _dlss5HotkeyPreviewCaptureKey!(0x85, true, true, true, false);
            captures.Add(await CaptureDialogContentAsync(dialog, directory, "hotkey-02-recorded.png"));
            InvokeHotkeyDialogButton(dialog, "PrimaryButton");
            await WaitHotkeyPreviewAsync(() => !_dlss5HotkeyDialogOpen, "save-dialog");
            var saved = ReadSettings();
            Check("dialog-save-real-registration", saved.Dlss5ToggleHotkey == "Ctrl+Alt+Shift+F22"
                && service.CurrentHotkey == saved.Dlss5ToggleHotkey, "Actual Save validates native registration and reaches the normal ReadSettings field.");
            var roundTrip = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(saved));
            Check("settings-json-roundtrip", roundTrip?.Dlss5ToggleHotkey == saved.Dlss5ToggleHotkey,
                "Normal AppSettings JSON retains the chosen hotkey; this serialization stays in memory.");

            dialog = await OpenHotkeyPreviewDialogAsync();
            InvokeHotkeyDialogButton(dialog, "SecondaryButton");
            await Task.Delay(100);
            Check("clear-is-proposal-until-save", _dlss5HotkeyDialogOpen && ReadSettings().Dlss5ToggleHotkey == saved.Dlss5ToggleHotkey,
                "The clear button edits the capture proposal without committing early.");
            captures.Add(await CaptureDialogContentAsync(dialog, directory, "hotkey-03-cleared.png"));
            InvokeHotkeyDialogButton(dialog, "PrimaryButton");
            await WaitHotkeyPreviewAsync(() => !_dlss5HotkeyDialogOpen, "save-clear-dialog");
            Check("clear-save-persists-empty", ReadSettings().Dlss5ToggleHotkey == string.Empty
                && service.CurrentHotkey == string.Empty && !service.IsRegistered,
                "Saving clear keeps an explicit empty setting and no live registration.");
            service.Dispose();
            HotkeyPreviewNative.SendMessage(receiver, 0x0312, oldId, (0x86 << 16) | 7);
            Check("dispose-unregisters-and-detaches", service.IsDisposed && !service.IsRegistered
                && callbacks == (foregroundChecksPerformed ? 1 : 0),
                "Disposal removes the native subclass/hook and old messages cannot invoke the action.");
        }
        catch (Exception exception)
        {
            passed = false;
            error = exception.ToString();
        }
        finally
        {
            _dlss5HotkeyDialog?.Hide();
            if (_dlss5HotkeyDialogOpen)
            {
                try { await WaitHotkeyPreviewAsync(() => !_dlss5HotkeyDialogOpen, "cleanup-dialog"); }
                catch { }
            }
            service?.Dispose();
            _dlss5HotkeyService = null;
            if (competitorRegistered && other != 0) HotkeyPreviewNative.UnregisterHotKey(other, competingId);
            var current = HotkeyPreviewNative.GetForegroundWindow();
            if ((current == receiver || current == other) && foregroundBefore != 0 &&
                foregroundBefore != other && HotkeyPreviewNative.IsWindow(foregroundBefore))
                HotkeyPreviewNative.SetForegroundWindow(foregroundBefore);
            foregroundRestored = HotkeyPreviewNative.GetForegroundWindow() == foregroundBefore;
            otherWindow?.Close();
            _dlss5HotkeyValue = originalValue;
            _dlss5HotkeyError = originalError;
            RefreshDlss5HotkeyUi();
        }
        return new
        {
            passed, checks, captures, skipped, error, foregroundRestored, foregroundChecksPerformed,
            physicalKeyboardInputUsed = false,
            syntheticHotkeyMessagesUsed = true,
            nativeRegisterHotKeyUsed = true,
            nativeForegroundWinEventUsed = true,
            actualProfilesReadOrWritten = false,
            noRepeatValidation = "Production RegisterHotKey uses MOD_NOREPEAT; physical key-hold repetition was not simulated or claimed by synthetic WM_HOTKEY routing.",
        };
    }

    private async Task<ContentDialog> OpenHotkeyPreviewDialogAsync()
    {
        Dlss5HotkeyButtonClick(this, new RoutedEventArgs());
        await WaitHotkeyPreviewAsync(() => _dlss5HotkeyDialog is { Content: FrameworkElement { ActualWidth: > 0 } }
            && _dlss5HotkeyPreviewCaptureKey is not null, "open-hotkey-dialog");
        await Task.Delay(120);
        return _dlss5HotkeyDialog!;
    }

    private static async Task WaitHotkeyPreviewAsync(Func<bool> condition, string step)
    {
        var until = Environment.TickCount64 + 2500;
        while (!condition())
        {
            if (Environment.TickCount64 >= until) throw new TimeoutException("Hotkey preview timed out: " + step);
            await Task.Delay(25);
        }
    }

    private static async Task<bool> TryWaitHotkeyPreviewAsync(Func<bool> condition)
    {
        var until = Environment.TickCount64 + 1500;
        while (!condition())
        {
            if (Environment.TickCount64 >= until) return false;
            await Task.Delay(25);
        }
        return true;
    }

    private void InvokeHotkeyDialogButton(ContentDialog dialog, string name)
    {
        var roots = new List<DependencyObject> { dialog };
        roots.AddRange(VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot)
            .Where(popup => popup.Child is not null).Select(popup => (DependencyObject)popup.Child));
        var button = roots.SelectMany(HotkeyPreviewElements).OfType<Button>().FirstOrDefault(element => element.Name == name)
            ?? throw new InvalidOperationException("Dialog template button not found: " + name);
        var peer = new ButtonAutomationPeer(button);
        if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            throw new InvalidOperationException("Dialog button has no Invoke provider: " + name);
        invoke.Invoke();
    }

    private static IEnumerable<DependencyObject> HotkeyPreviewElements(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var item in HotkeyPreviewElements(VisualTreeHelper.GetChild(root, index))) yield return item;
    }

    private static IEnumerable<TextBlock> HotkeyDialogText(ContentDialog dialog) =>
        HotkeyPreviewElements((DependencyObject)dialog.Content).OfType<TextBlock>();

    private static async Task<object> CaptureDialogContentAsync(ContentDialog dialog, string directory, string name)
    {
        var target = dialog.Content as FrameworkElement ?? throw new InvalidOperationException("Dialog content is missing.");
        target.UpdateLayout();
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(target);
        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) throw new InvalidOperationException("Dialog content capture is empty.");
        var bytes = (await bitmap.GetPixelsAsync()).ToArray();
        var folder = await StorageFolder.GetFolderFromPathAsync(directory);
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        var scale = target.XamlRoot.RasterizationScale;
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * scale, 96 * scale, bytes);
        await encoder.FlushAsync();
        return new { file = name, bitmap.PixelWidth, bitmap.PixelHeight, scope = "Own ContentDialog content only; no desktop capture." };
    }

    private static class HotkeyPreviewNative
    {
        [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetForegroundWindow(nint hwnd);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindow(nint hwnd);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindowVisible(nint hwnd);
        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool UnregisterHotKey(nint hwnd, int id);
        [DllImport("user32.dll", EntryPoint = "SendMessageW")] internal static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);
    }
}
