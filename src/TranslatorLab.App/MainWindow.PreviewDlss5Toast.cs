using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace TranslatorLab.App;

public partial class MainWindow
{
    internal async Task RunDlss5ToastPreviewAsync(string outputDirectory)
    {
        if (!_previewMode) throw new InvalidOperationException("DLSS5 提示预览只能在隔离预览进程运行。");
        var directory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(directory);
        var checks = new List<object>();
        var captures = new List<object>();
        var toastOnly = Environment.GetCommandLineArgs().Contains("--dlss5-toast-only", StringComparer.Ordinal);
        object? hotkeyVerification = null;
        var passed = true;
        string? error = null;
        void Check(string name, bool ok, string detail)
        {
            passed &= ok;
            checks.Add(new { name, passed = ok, detail });
        }
        try
        {
            await WaitForPreviewLoadedAsync();
            if (toastOnly) AppWindow.Hide();
            if (Environment.GetCommandLineArgs().Contains("--dlss5-toast-demo-only", StringComparer.Ordinal))
            {
                // User-requested playback has no recording backdrop, language
                // cycling, keyboard test windows or desktop capture.
                AppWindow.Hide();
                var demoTarget = ToastPreviewNative.GetForegroundWindow();
                ShowDlss5Notification(true, null, demoTarget);
                await Task.Delay(3800);
                _dlss5ToastWindow!.ShowDisplayState(true, UiText("DLSS5 已暂停"), demoTarget);
                await Task.Delay(3800);
                _dlss5ToastWindow.ShowDisplayState(false, UiText("DLSS5 已恢复"), demoTarget);
                await Task.Delay(3800);
                Check("user-animation-demo", !_dlss5ToastWindow.CaptureSnapshot().Visible,
                    "Three production notification animations only, no backdrop or test language cycling; synthetic status, no actual GPU session.");
                return;
            }
            Check("isolated-preview", _runtime is null && _startupTask is null && !_dlss5ProbeStarted,
                "No game, real profile, capability probe or translation session.");
            Check("english-error-localized-to-chinese",
                UiStrings.TranslateDlss5Error("The DLSS5 display switch could not be requested.", "zh-Hans")
                    == "无法发送 DLSS5 画面切换请求。",
                "Known English component error resolves to the selected Chinese explanation.");
            var unknownError = UiStrings.TranslateDlss5Error("unexpected component failure 0x80070005", "zh-Hans");
            Check("unknown-english-error-not-leaked", unknownError.Contains("未识别", StringComparison.Ordinal)
                && unknownError.Contains("0X80070005", StringComparison.Ordinal)
                && !unknownError.Contains("unexpected", StringComparison.Ordinal),
                "Unrecognized diagnostics use a Chinese explanation and preserve the error code.");
            Check("english-selection-uses-english",
                UiStrings.TranslateDlss5Error("无法发送 DLSS5 画面切换请求。", "en")
                    == "The DLSS5 display switch could not be requested.",
                "Explicit English selection resolves the corresponding English error, without showing it during this Chinese preview.");
            var target = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var foreground = ToastPreviewNative.GetForegroundWindow();
            ShowDlss5Notification(true, null, target);
            var toast = _dlss5ToastWindow!;
            Check("show-does-not-activate", foreground == ToastPreviewNative.GetForegroundWindow(),
                "Foreground HWND unchanged across actual non-activating Show.");
            Check("default-durations", toast.SuccessDuration == TimeSpan.FromSeconds(2.5)
                && toast.FailureDuration == TimeSpan.FromSeconds(5.5), "Success 2.5 seconds, failure 5.5 seconds.");
            var samples = new List<Dlss5ToastWindow.Dlss5ToastSnapshot>();
            for (int i = 0; i < 100; ++i)
            {
                var sample = toast.CaptureSnapshot();
                if (sample.Phase != "entering") break;
                samples.Add(sample);
                await Task.Delay(10);
            }
            Check("band-then-reveal-then-content",
                samples.Any(x => x.ClippedWidth > 0 && x.ClippedWidth < x.Width && x.BandFraction == 1 && x.ContentOpacity == 0)
                && samples.Any(x => x.ClippedWidth == x.Width && x.BandFraction is > 0 and < 1 && x.ContentOpacity == 0)
                && samples.Any(x => x.BandFraction == 0 && x.ContentOpacity is > 0 and < 1),
                $"Observed {samples.Select(x => x.AnimationElapsedMs).Distinct().Count()} entry frames while polling the native window.");
            await Task.Delay(60);
            var success = toast.CaptureSnapshot();
            Check("native-passive-styles", success.Visible && success.NoActivate && success.ToolWindow
                && success.ClickThrough && success.Layered && success.Topmost && success.HiddenFromSwitchers,
                "Actual HWND styles: no activation, transparent layered topmost tool window, no task switching entry.");
            Check("native-hit-test", ToastPreviewNative.SendMessage(toast.Hwnd, 0x84, 0, 0) == -1
                && ToastPreviewNative.SendMessage(toast.Hwnd, 0x21, 0, 0) == 3,
                "WM_NCHITTEST returns HTTRANSPARENT and WM_MOUSEACTIVATE returns MA_NOACTIVATE.");
            var metrics = Dlss5ToastLayout.ForViewport(success.ViewportWidth, success.ViewportHeight, success.Dpi / 96d);
            Check("actual-monitor-placement", success.X + success.Width + metrics.Inset == success.ViewportX + success.ViewportWidth
                && success.Y == success.ViewportY + metrics.Inset && success.Y + success.Height <= success.ViewportY + success.ViewportHeight,
                "The top-right inset follows the target client area.");
            Check("actual-dpi-size", success.Width == metrics.Width && success.LogicalHeight <= 56
                && Math.Abs(success.LogicalWidth - metrics.Width / metrics.Scale) <= 2,
                "Compact WinUI bounds at the actual monitor DPI.");
            Check("success-content", success.Success && success.Title == "DLSS5 已启用" && success.Reason.Length == 0,
                "Production localized success title and no failure detail.");
            Check("adaptive-fonts", success.TitleFontSize == metrics.TitleSize && success.ReasonFontSize == metrics.ReasonSize
                && success.UiLanguage.StartsWith("zh", StringComparison.Ordinal),
                "Title and reason size follow the viewport.");
            captures.Add(await CaptureDlss5ToastAsync(toast, directory, "01-success.png"));
            var originalHwnd = toast.Hwnd;
            foreground = ToastPreviewNative.GetForegroundWindow();
            ShowDlss5Notification(false, "DLSS5 渲染组件启动超时。", target);
            Check("replace-preserves-focus-and-window", foreground == ToastPreviewNative.GetForegroundWindow()
                && toast.Hwnd == originalHwnd, "Failure replaces success in the same HWND without activation.");
            await Task.Delay(250);
            var failure = toast.CaptureSnapshot();
            Check("failure-reason-visible", !failure.Success && failure.Title == "DLSS5 已停止"
                && failure.Reason == "DLSS5 渲染组件启动超时。", "Actual reason is part of the popup, not only a tooltip.");
            Check("short-text-not-trimmed", ToastPreviewTextBlocks(toast.ContentRoot).All(x => !x.IsTextTrimmed),
                "Default Chinese title and reason fit the actual native layout.");
            captures.Add(await CaptureDlss5ToastAsync(toast, directory, "02-failure.png"));
            ShowDlss5Notification(false,
                "游戏画面桥连接超时。请从翻译器重新启动游戏，确认当前游戏使用支持的渲染器；已有游戏画面和翻译功能可以继续使用。", target);
            await Task.Delay(250);
            var longFailure = toast.CaptureSnapshot();
            Check("long-reason-wraps-within-screen", longFailure.Height >= failure.Height
                && longFailure.Y + longFailure.Height <= longFailure.MonitorY + longFailure.MonitorHeight
                && ToastPreviewTextBlocks(toast.ContentRoot).All(x => !x.IsTextTrimmed),
                "A multi-line reason increases height and stays inside the display without truncation.");
            captures.Add(await CaptureDlss5ToastAsync(toast, directory, "03-long-failure.png"));
            foreach (var language in new[] { "zh-Hant", "en" })
            {
                var localizedTitle = UiStrings.Translate("DLSS5 已启用", language);
                var localizedReason = UiStrings.Translate("DLSS5 渲染组件启动超时。", language);
                Check("localized-content-" + language, localizedTitle != "DLSS5 已启用"
                    && localizedReason != "DLSS5 渲染组件启动超时。",
                    "Localized strings exist. Do not flash another language onto the user's Chinese desktop during this preview.");
            }
            foreach (var paused in new[] { true, false })
            {
                toast.ShowDisplayState(paused, paused ? "DLSS5 已暂停" : "DLSS5 已恢复", target);
                await Task.Delay(150);
                var state = toast.CaptureSnapshot();
                Check(paused ? "paused-icon" : "resumed-icon", state.Kind == (paused ? "paused" : "resumed")
                    && state.Reason.Length == 0 && toast.DisplayStateDuration == TimeSpan.FromSeconds(2.5),
                    "Pause and resume use their own state icons without failure text.");
                captures.Add(await CaptureDlss5ToastAsync(toast, directory, paused ? "05-paused.png" : "06-resumed.png"));
            }
            foreach (var scale in new[] { 1d, 1.25, 1.5, 2d })
            {
                var monitor = new RectInt32(-2560, -240, 2560, 1440);
                var bounds = Dlss5ToastWindow.CalculateBounds(monitor, scale, 200);
                Check("placement-math-" + scale, bounds.X + bounds.Width == -(bounds.Y + 240)
                    && bounds.Y >= -240 && bounds.Y + bounds.Height <= 1200,
                    "Pure geometry calculation for negative monitor coordinates; not a live multi-monitor run.");
            }
            var small = Dlss5ToastWindow.CalculateBounds(new RectInt32(40, 30, 320, 180), 2, 300);
            Check("small-monitor-clamp", small.X > 40 && small.Y > 30 && small.X + small.Width < 360 && small.Y + small.Height < 210,
                "Geometry clamps to a small target rather than moving offscreen.");
            foreach (var (w, h) in new[] { (320, 640), (375, 812), (568, 320), (1280, 720), (3440, 1440) })
            {
                var bounds = Dlss5ToastWindow.CalculateBounds(new RectInt32(0, 0, w, h), 1, 0);
                Check($"viewport-{w}-{h}", bounds.Width <= Math.Min(248, w * (w < h ? .44 : .32))
                    && bounds.Height is >= 32 and <= 56 && w - bounds.X - bounds.Width == bounds.Y,
                    "Portrait, compact landscape and ultrawide geometry.");
            }
            if (toastOnly)
            {
                // Test the real text layout against a hidden target client.
                // Never resize a game, the working desktop or its display.
                var compact = new Window();
                try
                {
                    var presenter = Microsoft.UI.Windowing.OverlappedPresenter.Create();
                    presenter.SetBorderAndTitleBar(false, false);
                    presenter.IsResizable = false;
                    compact.AppWindow.SetPresenter(presenter);
                    var compactHwnd = WinRT.Interop.WindowNative.GetWindowHandle(compact);
                    foreach (var (w, h) in new[] { (320, 640), (568, 320) })
                    {
                        compact.AppWindow.MoveAndResize(new RectInt32(success.WorkAreaX, success.WorkAreaY,
                            (int)Math.Round(w * metrics.Scale), (int)Math.Round(h * metrics.Scale)));
                        ShowDlss5Notification(true, null, compactHwnd);
                        await Task.Delay(150);
                        var state = toast.CaptureSnapshot();
                        Check($"native-compact-{w}-{h}", state.LogicalWidth is >= 120 and <= 165
                            && state.LogicalHeight is >= 30 and <= 36
                            && ToastPreviewTextBlocks(toast.ContentRoot).All(x => !x.IsTextTrimmed),
                            "Header fits a compact client at the actual monitor DPI.");
                        captures.Add(await CaptureDlss5ToastAsync(toast, directory, $"07-start-{w}-{h}.png"));
                        ShowDlss5Notification(false, "DLSS5 渲染组件启动超时。", compactHwnd);
                        await Task.Delay(150);
                        var detail = toast.CaptureSnapshot();
                        Check($"native-compact-reason-{w}-{h}", detail.Height > state.Height
                            && detail.Y + detail.Height <= detail.ViewportY + detail.ViewportHeight
                            && ToastPreviewTextBlocks(toast.ContentRoot).All(x => !x.IsTextTrimmed),
                            "The failure reason wraps beneath the same compact header.");
                        captures.Add(await CaptureDlss5ToastAsync(toast, directory, $"08-failure-{w}-{h}.png"));
                    }
                }
                finally { compact.Close(); }
            }
            else if (Environment.GetCommandLineArgs().Contains("--dlss5-record-test-backdrop", StringComparer.Ordinal))
            {
                var motion = await PreviewDlss5ToastMotionAsync(toast, target, directory);
                Check("native-motion-capture", motion, "Actual HWND animation captured over an owned backdrop; see motion/capture.json.");
            }
            toast.Hide();
            toast.SuccessDuration = TimeSpan.FromMilliseconds(300);
            toast.FailureDuration = TimeSpan.FromMilliseconds(800);
            toast.Show(true, "DLSS5 已启用", null, target);
            await Task.Delay(390);
            toast.Show(false, "DLSS5 已停止", "DLSS5 渲染组件启动超时。", target);
            await Task.Delay(350);
            Check("replacement-cancels-old-timer", toast.CaptureSnapshot().Visible,
                "Old success expiry does not hide its newer replacement.");
            await Task.Delay(1150);
            Check("automatic-dismiss", !toast.CaptureSnapshot().Visible && !toast.CaptureSnapshot().TimerRunning,
                "Actual dispatcher timer automatically hides the notification.");
            toast.SuccessDuration = TimeSpan.FromMilliseconds(200);
            toast.Show(true, "DLSS5 已启用", null, target);
            for (int i = 0; i < 70 && toast.CaptureSnapshot().Phase != "exiting"; ++i)
                await Task.Delay(15);
            await Task.Delay(130);
            var exiting = toast.CaptureSnapshot();
            Check("exit-is-animated", exiting.Visible && exiting.Phase == "exiting" && exiting.AnimationRunning,
                "The expired toast remains visible while the actual exit animation runs.");
            toast.ShowDisplayState(false, "DLSS5 已恢复", target);
            var interrupted = toast.CaptureSnapshot();
            Check("replacement-during-exit-is-continuous", interrupted.Visible && interrupted.Phase == "entering"
                && Math.Abs(interrupted.X - exiting.X) <= 1
                && interrupted.StripeWidth == exiting.StripeWidth && interrupted.StripeWidth <= 3
                && interrupted.ClippedWidth == exiting.ClippedWidth
                && Math.Abs(interrupted.BandFraction - exiting.BandFraction) < .01
                && Math.Abs(interrupted.ContentOpacity - exiting.ContentOpacity) < 0.05,
                "A replacement resumes from the same reveal, color band and content opacity.");
            await Task.Delay(650);
            var resumed = toast.CaptureSnapshot();
            Check("replacement-survives-old-exit", resumed.Visible && resumed.Phase == "holding"
                && resumed.Kind == "resumed", "The previous dismissal cannot hide the newer notification.");
            toast.Show(true, "DLSS5 已启用", null, target);
            toast.Hide();
            Check("hide-cancels-timer", !toast.CaptureSnapshot().Visible && !toast.CaptureSnapshot().TimerRunning,
                "Explicit session stop hides and cancels pending notification work.");
            var handle = toast.Hwnd;
            DisposeDlss5Notifications();
            Check("dispose-destroys-window", !ToastPreviewNative.IsWindow(handle)
                && toast.CaptureSnapshot().Disposed && !toast.CaptureSnapshot().TimerRunning,
                "Disposal destroys the native window and leaves no running timer.");
            if (toastOnly) return;
            hotkeyVerification = await PreviewDlss5HotkeyAsync(Path.Combine(directory, "hotkey"));
            Check("hotkey-editor-and-native-registration",
                JsonSerializer.SerializeToElement(hotkeyVerification).GetProperty("passed").GetBoolean(),
                "See nested hotkey verification for editor, persistence and native registration checks.");
        }
        catch (Exception exception)
        {
            passed = false;
            error = exception.ToString();
        }
        finally
        {
            DisposeDlss5Notifications();
            File.WriteAllText(Path.Combine(directory, "toast-preview-results.json"), JsonSerializer.Serialize(new
            {
                passed, error, processId = Environment.ProcessId,
                scope = "Isolated native toast UI and lifecycle; synthetic result signals, no real GPU or user game session.",
                displaySettingsChanged = false, checks, captures, hotkeyVerification,
                limitation = "Only the actual current monitor was rendered. Other DPI and negative monitor arrangements were geometry checks. Exclusive fullscreen was not tested.",
            }, new JsonSerializerOptions { WriteIndented = true }));
            Close();
        }
    }

    private static IEnumerable<TextBlock> ToastPreviewTextBlocks(DependencyObject parent)
    {
        if (parent is TextBlock text) yield return text;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            foreach (var child in ToastPreviewTextBlocks(VisualTreeHelper.GetChild(parent, index))) yield return child;
    }

    private static async Task<object> CaptureDlss5ToastAsync(Dlss5ToastWindow toast, string directory, string name)
    {
        var root = toast.ContentRoot;
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(root);
        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) throw new InvalidOperationException("Toast bitmap is empty.");
        var pixels = await bitmap.GetPixelsAsync();
        var folder = await StorageFolder.GetFolderFromPathAsync(directory);
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        var scale = root.XamlRoot.RasterizationScale;
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * scale, 96 * scale, pixels.ToArray());
        await encoder.FlushAsync();
        var snapshot = toast.CaptureSnapshot();
        if (Environment.GetCommandLineArgs().Contains("--dlss5-toast-only", StringComparer.Ordinal)
            || !snapshot.Visible || snapshot.Phase != "holding" || snapshot.ContentOpacity < 1)
            return new { file = name, bitmap.PixelWidth, bitmap.PixelHeight, snapshot };
        // This second capture reads only this visible, opaque, owned toast's
        // rectangle. Unlike RenderTargetBitmap it verifies desktop composition.
        var desktopPixels = ToastPreviewNative.CaptureOwnedRectangle(snapshot.X, snapshot.Y, snapshot.Width, snapshot.Height);
        var desktopName = Path.GetFileNameWithoutExtension(name) + "-desktop.png";
        var desktopFile = await folder.CreateFileAsync(desktopName, CreationCollisionOption.ReplaceExisting);
        using var desktopStream = await desktopFile.OpenAsync(FileAccessMode.ReadWrite);
        var desktopEncoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, desktopStream);
        desktopEncoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            (uint)snapshot.Width, (uint)snapshot.Height, snapshot.Dpi, snapshot.Dpi, desktopPixels);
        await desktopEncoder.FlushAsync();
        return new { file = name, desktopFile = desktopName, bitmap.PixelWidth, bitmap.PixelHeight, snapshot };
    }

    private static class ToastPreviewNative
    {
        [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
        [DllImport("user32.dll", EntryPoint = "SendMessageW")] internal static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindow(nint hwnd);

        internal static byte[] CaptureOwnedRectangle(int x, int y, int width, int height)
        {
            if (width <= 0 || height <= 0 || width > 4000 || height > 4000)
                throw new InvalidOperationException("Invalid toast capture bounds.");
            var screen = GetDC(0);
            var memory = CreateCompatibleDC(screen);
            nint bitmap = 0, previous = 0;
            try
            {
                var header = new BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(), Width = width, Height = -height,
                    Planes = 1, BitCount = 32,
                };
                bitmap = CreateDIBSection(screen, ref header, 0, out var bits, 0, 0);
                if (screen == 0 || memory == 0 || bitmap == 0 || bits == 0)
                    throw new InvalidOperationException("Cannot allocate toast desktop capture.");
                previous = SelectObject(memory, bitmap);
                if (!BitBlt(memory, 0, 0, width, height, screen, x, y, 0x40CC0020))
                    throw new InvalidOperationException("Cannot capture the owned toast rectangle.");
                var pixels = new byte[checked(width * height * 4)];
                Marshal.Copy(bits, pixels, 0, pixels.Length);
                return pixels;
            }
            finally
            {
                if (previous != 0) SelectObject(memory, previous);
                if (bitmap != 0) DeleteObject(bitmap);
                if (memory != 0) DeleteDC(memory);
                if (screen != 0) ReleaseDC(0, screen);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            internal uint Size;
            internal int Width, Height;
            internal ushort Planes, BitCount;
            internal uint Compression, ImageSize;
            internal int XPelsPerMeter, YPelsPerMeter;
            internal uint ColorsUsed, ColorsImportant;
        }
        [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
        [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
        [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);
        [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BitBlt(nint target, int x, int y, int width, int height, nint source, int sx, int sy, uint operation);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint obj);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(nint dc);
    }
}
