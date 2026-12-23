using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace TranslatorLab.App;

public partial class MainWindow
{
    // Isolated preview only. The capture rectangle is covered by this process's
    // own opaque backdrop before any pixels are read from desktop composition.
    private static async Task<bool> PreviewDlss5ToastMotionAsync(Dlss5ToastWindow toast, nint target, string directory)
    {
        var folder = Path.Combine(directory, "motion");
        Directory.CreateDirectory(folder);
        var settled = toast.CaptureSnapshot();
        var padding = (int)Math.Round(48 * settled.Dpi / 96d);
        var left = Math.Max(settled.MonitorX, settled.X - padding);
        var top = Math.Max(settled.MonitorY, settled.Y - padding);
        var bounds = new RectInt32(left, top, settled.ViewportX + settled.ViewportWidth - left,
            Math.Min(settled.MonitorY + settled.MonitorHeight, settled.Y + settled.Height + padding) - top);
        var backdrop = new Window
        {
            Title = "DLSS5 isolated animation preview",
            Content = new Grid { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 25, 25, 25)) },
        };
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        presenter.IsResizable = false;
        backdrop.AppWindow.SetPresenter(presenter);
        backdrop.AppWindow.IsShownInSwitchers = false;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(backdrop);
        var exStyle = MotionPreviewNative.GetWindowLongPtr(hwnd, -20).ToInt64();
        MotionPreviewNative.SetWindowLongPtr(hwnd, -20, (nint)(exStyle | 0x08000080L | 0x20L));
        // Keep the backdrop's own frame outside the captured rectangle. Clip at
        // the target display edge so even an adjacent monitor is not covered.
        backdrop.AppWindow.MoveAndResize(new RectInt32(bounds.X - 32, bounds.Y - 32, bounds.Width + 64, bounds.Height + 64));
        var region = MotionPreviewNative.CreateRectRgn(0, 0, bounds.Width + 32, bounds.Height + 64);
        if (MotionPreviewNative.SetWindowRgn(hwnd, region, false) == 0) MotionPreviewNative.DeleteObject(region);
        var frames = new List<byte[]>();
        var times = new List<object>();
        var duration = toast.SuccessDuration;
        var foreground = ToastPreviewNative.GetForegroundWindow();
        var hadVisible = false;
        var hadHidden = false;
        try
        {
            toast.Hide();
            backdrop.AppWindow.Show(false);
            await Task.Delay(200);
            toast.SuccessDuration = TimeSpan.FromSeconds(2);
            var clock = Stopwatch.StartNew();
            const int frameCount = 150;
            for (var i = 0; i < frameCount; i++)
            {
                var due = i * 1000d / 30;
                var delay = due - clock.Elapsed.TotalMilliseconds;
                if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay));
                if (i == 9) toast.Show(true, "DLSS5 已启用", null, target);
                var snapshot = toast.CaptureSnapshot();
                hadVisible |= snapshot.Visible;
                hadHidden |= i > 120 && !snapshot.Visible;
                frames.Add(ToastPreviewNative.CaptureOwnedRectangle(bounds.X, bounds.Y, bounds.Width, bounds.Height));
                times.Add(new { frame = i, elapsedMs = clock.Elapsed.TotalMilliseconds, snapshot });
            }
            var passed = hadVisible && hadHidden && foreground == ToastPreviewNative.GetForegroundWindow();
            // Encode after recording so disk work does not stall the animation.
            await using (var stream = File.Create(Path.Combine(folder, "frames.bgra")))
                foreach (var bytes in frames) await stream.WriteAsync(bytes);
            await File.WriteAllTextAsync(Path.Combine(folder, "capture.json"), JsonSerializer.Serialize(new
            {
                passed, width = bounds.Width, height = bounds.Height, frameRate = 30, frameCount = frames.Count,
                scope = "Actual desktop composition of the owned toast over an owned opaque gray backdrop.",
                syntheticStatus = true, userGameStarted = false, foregroundUnchanged = foreground == ToastPreviewNative.GetForegroundWindow(),
                samples = times,
            }, new JsonSerializerOptions { WriteIndented = true }));
            return passed;
        }
        finally
        {
            toast.Hide();
            toast.SuccessDuration = duration;
            backdrop.Close();
        }
    }

    private static class MotionPreviewNative
    {
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern nint GetWindowLongPtr(nint hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] internal static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
        [DllImport("gdi32.dll")] internal static extern nint CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("user32.dll")] internal static extern int SetWindowRgn(nint hwnd, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool DeleteObject(nint obj);
    }
}
