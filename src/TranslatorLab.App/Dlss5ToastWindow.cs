using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.Text;

namespace TranslatorLab.App;

/// <summary>A single, passive desktop notice. All members run on the owning UI thread.</summary>
internal sealed class Dlss5ToastWindow : IDisposable
{
    private const uint WindowSubclassId = 0xD155;
    private static readonly Color BandGreen = Color.FromArgb(255, 118, 185, 0);
    private static readonly Color Accent = Color.FromArgb(255, 144, 210, 32);
    private static readonly Color Inactive = Color.FromArgb(255, 217, 224, 228);
    private static readonly Color Warning = Color.FromArgb(255, 255, 186, 86);
    private readonly Window _window;
    private readonly Grid _root;
    private readonly StackPanel _textPanel;
    private readonly TextBlock _title;
    private readonly TextBlock _reason;
    private readonly Canvas _icon;
    private readonly Viewbox _iconView;
    private readonly ScaleTransform _bandScale = new();
    private readonly SolidColorBrush _bandBrush = new(BandGreen);
    private Dlss5ToastLayout _layout;
    private RectInt32 _viewport;
    private readonly Native.SubclassProc _subclass;
    private DispatcherQueueTimer? _timer;
    private DispatcherQueueTimer? _animationTimer;
    private long _animationStart;
    private double _animationElapsedMs;
    private double _animationDurationMs;
    private Dlss5ToastFrame _fromFrame;
    private Dlss5ToastFrame _frame = Dlss5ToastFrame.Hidden;
    private string _phase = "hidden";
    private int _clippedWidth;
    private int _clippedHeight;
    private int _clipLeft;
    private RectInt32? _placedBounds;
    private RectInt32 _targetBounds;
    private TimeSpan _holdDuration;
    private long _generation;
    private bool _disposed;
    private bool _visible;
    private bool _success;
    private string _displayTitle = string.Empty;
    private string _displayReason = string.Empty;
    private string _kind = "startup";
    private nint _targetWindow;
    private RectInt32 _monitorBounds;
    private RectInt32 _workArea;
    private uint _dpi = 96;
    private bool _placing;
    private string _uiLanguage = "zh-Hans";
    private double _titleFontSize = 12;
    private double _reasonFontSize = 12;

    internal TimeSpan SuccessDuration { get; set; } = TimeSpan.FromMilliseconds(Dlss5ToastLayout.HoldMs);
    internal TimeSpan FailureDuration { get; set; } = TimeSpan.FromMilliseconds(Dlss5ToastLayout.ErrorHoldMs);
    internal TimeSpan DisplayStateDuration { get; set; } = TimeSpan.FromMilliseconds(Dlss5ToastLayout.HoldMs);
    internal Action<string>? Diagnostic { get; set; }
    internal FrameworkElement ContentRoot => _root;
    internal nint Hwnd { get; }

    internal Dlss5ToastWindow()
    {
        _window = new Window { Title = "TranslatorLAB · DLSS5" };
        _root = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 17, 20, 23)),
            RequestedTheme = ElementTheme.Dark,
            Language = "zh-Hans",
            IsHitTestVisible = false,
            UseLayoutRounding = true,
        };
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _root.Children.Add(new Border { Background = _bandBrush });
        _icon = new Canvas { Width = 56, Height = 60 };
        _iconView = new Viewbox
        {
            Child = _icon,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_iconView, 1);
        _root.Children.Add(_iconView);
        _title = new TextBlock
        {
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 248, 250, 251)),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
        };
        _reason = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(255, 211, 217, 220)),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed,
        };
        _textPanel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        _textPanel.Children.Add(_title);
        _textPanel.Children.Add(_reason);
        Grid.SetColumn(_textPanel, 2);
        _root.Children.Add(_textPanel);
        // Transform a single solid overlay. It never participates in layout
        // during motion, and the permanent stripe stays sharp at rest.
        var band = new Border { Background = _bandBrush, RenderTransform = _bandScale };
        Grid.SetColumnSpan(band, 3);
        _root.Children.Add(band);
        _window.Content = _root;

        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsMinimizable = false;
        presenter.IsMaximizable = false;
        presenter.IsAlwaysOnTop = true;
        _window.AppWindow.SetPresenter(presenter);
        _window.AppWindow.IsShownInSwitchers = false;
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        _subclass = HandleWindowMessage;
        if (!Native.SetWindowSubclass(Hwnd, _subclass, WindowSubclassId, 0))
        {
            _window.Close();
            throw new InvalidOperationException("无法创建不抢焦点的 DLSS5 提示窗口。");
        }
        // OverlappedPresenter hides the caption but may retain resize-frame
        // insets. A real popup style makes client pixels reach all four edges.
        var nativeStyle = unchecked((uint)Native.GetWindowLongPtr(Hwnd, Native.GwlStyle).ToInt64());
        nativeStyle = (nativeStyle & ~(Native.WsCaption | Native.WsThickFrame | Native.WsBorder | Native.WsDlgFrame))
            | Native.WsPopup;
        Native.SetWindowLongPtr(Hwnd, Native.GwlStyle, unchecked((nint)(int)nativeStyle));
        var cornerPreference = 1; // DWMWCP_DONOTROUND.
        Native.DwmSetWindowAttribute(Hwnd, 33, ref cornerPreference, sizeof(int));
        var nonClientPolicy = 1; // DWMNCRP_DISABLED: no invisible DWM frame/shadow.
        Native.DwmSetWindowAttribute(Hwnd, 2, ref nonClientPolicy, sizeof(int));
        var style = Native.GetWindowLongPtr(Hwnd, Native.GwlExStyle).ToInt64();
        // A layered transparent tool window lets clicks pass through to other processes too.
        style = (style | Native.WsExNoActivate | Native.WsExToolWindow |
            Native.WsExTransparent | Native.WsExLayered) & ~(Native.WsExAppWindow |
            Native.WsExWindowEdge | Native.WsExClientEdge | Native.WsExStaticEdge | Native.WsExDlgModalFrame);
        Native.SetWindowLongPtr(Hwnd, Native.GwlExStyle, (nint)style);
        var appliedStyle = Native.GetWindowLongPtr(Hwnd, Native.GwlExStyle).ToInt64();
        const long passiveStyles = Native.WsExNoActivate | Native.WsExToolWindow | Native.WsExTransparent | Native.WsExLayered;
        if ((appliedStyle & passiveStyles) != passiveStyles || (appliedStyle & Native.WsExAppWindow) != 0 ||
            !Native.SetLayeredWindowAttributes(Hwnd, 0, 255, Native.LwaAlpha))
        {
            _window.Close();
            throw new InvalidOperationException("无法设置 DLSS5 提示窗口的被动显示样式。");
        }
        // The subclass must own WM_NCCALCSIZE before asking Windows to recalculate
        // the frame. Clearing caption styles alone leaves a WinUI edge inset.
        if (!Native.SetWindowPos(Hwnd, 0, 0, 0, 0, 0,
            Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate | Native.SwpNoZOrder | Native.SwpFrameChanged))
        {
            var error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "DLSS5 notification frame setup failed.");
            _window.Close();
            throw error;
        }
        _window.Closed += WindowClosed;
    }

    internal void Show(bool success, string title, string? reason = null, nint targetWindow = default) =>
        ShowCore(success, title, reason, targetWindow, null);

    internal void ShowDisplayState(bool paused, string title, nint targetWindow = default) =>
        ShowCore(!paused, title, null, targetWindow, paused);

    internal void SetUiLanguage(string? language)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var requested = string.IsNullOrWhiteSpace(language) ? "zh-Hans" : language.Trim();
        if (_uiLanguage == requested) return;
        _uiLanguage = requested;
        _root.Language = UiPacks.Culture(requested);
        _textPanel.FlowDirection = UiPacks.Rtl(requested) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        if (_visible) PlaceWindow();
    }

    private void ShowCore(bool success, string title, string? reason, nint targetWindow, bool? paused)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var wasVisible = _visible;
        var replaceHolding = wasVisible && _phase == "holding";
        CancelTimer();
        StopAnimation();
        _success = success;
        _kind = paused.HasValue ? paused.Value ? "paused" : "resumed" : success ? "started" : "failed";
        _bandBrush.Color = _kind == "failed" ? Warning : BandGreen;
        _targetWindow = targetWindow;
        var defaultTitle = paused switch
        {
            true => "DLSS5 已暂停",
            false => "DLSS5 已恢复",
            _ => success ? "DLSS5 已启用" : "DLSS5 已停止",
        };
        _displayTitle = string.IsNullOrWhiteSpace(title)
            ? UiStrings.Translate(defaultTitle, _uiLanguage)
            : title.Trim();
        _displayReason = success ? string.Empty : NormalizeReason(reason);
        _title.Text = _displayTitle;
        _reason.Text = _displayReason;
        _reason.Visibility = _displayReason.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (paused.HasValue) DrawDisplayStateIcon(paused.Value);
        else DrawIcon(success);
        _holdDuration = paused.HasValue ? DisplayStateDuration : success ? SuccessDuration : FailureDuration;
        if (!wasVisible) _frame = Dlss5ToastFrame.Hidden;
        PlaceWindow();
        ApplyAnimationVisuals();
        // Never call Window.Activate: notification visibility must not affect gameplay focus.
        if (!wasVisible) _window.AppWindow.Show(activateWindow: false);
        if (!Native.SetWindowPos(Hwnd, Native.HwndTopmost, 0, 0, 0, 0,
            Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "DLSS5 notification topmost placement failed.");
        if (!Native.IsWindowVisible(Hwnd))
            throw new InvalidOperationException("DLSS5 notification window remained hidden.");
        _visible = true;
        ReportDiagnostic($"desktop_visible kind={_kind} targetHwnd={_targetWindow.ToInt64()} hwnd={Hwnd.ToInt64()} monitor={_monitorBounds.X},{_monitorBounds.Y},{_monitorBounds.Width},{_monitorBounds.Height} dpi={_dpi}");
        if (replaceHolding)
        {
            _phase = "holding";
            StartHoldTimer();
        }
        else BeginEntry();
    }

    private void StartHoldTimer()
    {
        var generation = _generation;
        var timer = _root.DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = _holdDuration > TimeSpan.Zero ? _holdDuration : TimeSpan.FromMilliseconds(1);
        timer.Tick += (_, _) =>
        {
            if (!_disposed && generation == _generation) BeginExit();
        };
        _timer = timer;
        timer.Start();
    }

    internal void Hide()
    {
        CancelTimer();
        StopAnimation();
        if (_disposed) return;
        _window.AppWindow.Hide();
        _visible = false;
        _phase = "hidden";
    }

    public void Dispose()
    {
        if (_disposed) return;
        CancelTimer();
        StopAnimation();
        _visible = false;
        _phase = "hidden";
        _disposed = true;
        Native.RemoveWindowSubclass(Hwnd, _subclass, WindowSubclassId);
        _window.Closed -= WindowClosed;
        _window.Close();
    }

    internal Dlss5ToastSnapshot CaptureSnapshot()
    {
        var style = _disposed ? 0 : Native.GetWindowLongPtr(Hwnd, Native.GwlExStyle).ToInt64();
        Native.Rect bounds = default;
        if (!_disposed) Native.GetWindowRect(Hwnd, out bounds);
        return new Dlss5ToastSnapshot(
            Hwnd.ToInt64(), !_disposed && _visible && Native.IsWindowVisible(Hwnd), _disposed,
            _success, _displayTitle, _displayReason, style,
            (style & Native.WsExNoActivate) != 0, (style & Native.WsExToolWindow) != 0,
            (style & Native.WsExTransparent) != 0, (style & Native.WsExLayered) != 0,
            (style & Native.WsExTopmost) != 0, _disposed || !_window.AppWindow.IsShownInSwitchers,
            bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
            _monitorBounds.X, _monitorBounds.Y, _monitorBounds.Width, _monitorBounds.Height,
            _workArea.X, _workArea.Y, _workArea.Width, _workArea.Height, _dpi,
            _disposed ? 0 : _root.ActualWidth, _disposed ? 0 : _root.ActualHeight,
            _timer?.IsRunning == true, _generation, _kind,
            _phase, _animationTimer?.IsRunning == true, _animationElapsedMs, _layout.Stripe, _frame.Opacity,
            _targetBounds.X, _targetBounds.Y, _targetBounds.Width, _targetBounds.Height, _frame.Band, _clippedWidth,
            _uiLanguage, _titleFontSize, _reasonFontSize, _viewport.X, _viewport.Y, _viewport.Width, _viewport.Height);
    }

    internal static RectInt32 CalculateBounds(RectInt32 viewport, double scale, double desiredHeight)
    {
        var layout = Dlss5ToastLayout.ForViewport(viewport.Width, viewport.Height, scale);
        return new RectInt32(viewport.X + Math.Max(1, viewport.Width) - layout.Inset - layout.Width,
            viewport.Y + layout.Inset, layout.Width, layout.Height(desiredHeight));
    }

    // Prefer the actual game client, not the entire monitor behind a small
    // window. An absent or minimized client falls back to the work area.
    private RectInt32 GameViewport()
    {
        if (_targetWindow == 0 || _targetWindow == Hwnd || !Native.IsWindow(_targetWindow)
            || Native.IsIconic(_targetWindow) || !Native.GetClientRect(_targetWindow, out var client))
            return _workArea;
        PointInt32 origin = default;
        if (!Native.ClientToScreen(_targetWindow, ref origin)) return _workArea;
        var x = Math.Max(origin.X, _monitorBounds.X);
        var y = Math.Max(origin.Y, _monitorBounds.Y);
        var right = Math.Min(origin.X + client.Right, _monitorBounds.X + _monitorBounds.Width);
        var bottom = Math.Min(origin.Y + client.Bottom, _monitorBounds.Y + _monitorBounds.Height);
        return right > x && bottom > y ? new RectInt32(x, y, right - x, bottom - y) : _workArea;
    }

    private void PlaceWindow()
    {
        if (_disposed || _placing) return;
        _placing = true;
        try
        {
            var target = Native.IsWindow(_targetWindow) ? _targetWindow : Native.GetForegroundWindow();
            if (target == Hwnd || !Native.IsWindow(target)) target = Native.GetDesktopWindow();
            var monitor = Native.MonitorFromWindow(target, 2);
            var info = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
            if (!Native.GetMonitorInfo(monitor, ref info))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "DLSS5 notification monitor lookup failed.");
            _monitorBounds = info.Monitor.ToRectInt32();
            _workArea = info.Work.ToRectInt32();
            _viewport = GameViewport();
            _dpi = 96;
            if (Native.GetDpiForMonitor(monitor, 0, out var monitorDpi, out _) == 0 && monitorDpi > 0)
                _dpi = monitorDpi;
            var scale = _dpi / 96.0;
            _layout = Dlss5ToastLayout.ForViewport(_viewport.Width, _viewport.Height, scale);
            _root.ColumnDefinitions[0].Width = new GridLength(_layout.Stripe);
            _root.ColumnDefinitions[1].Width = new GridLength(_layout.IconColumn);
            _iconView.Width = _layout.IconWidth;
            _iconView.Height = _layout.IconWidth * 60 / 56;
            _textPanel.Margin = new Thickness(0, _layout.Padding, _layout.RightPadding, _layout.Padding);
            _textPanel.Spacing = _layout.Spacing;
            _title.FontSize = _titleFontSize = _layout.TitleSize;
            _reason.FontSize = _reasonFontSize = _layout.ReasonSize;
            var measure = new Size(_layout.TextWidth, double.PositiveInfinity);
            _title.Measure(measure);
            var desired = _layout.Padding * 2 + _title.DesiredSize.Height + 1;
            if (_reason.Visibility == Visibility.Visible)
            {
                _reason.MaxHeight = Math.Max(1, _layout.Height(280) / scale - desired - _layout.Spacing);
                _reason.Measure(measure);
                desired += _layout.Spacing + _reason.DesiredSize.Height;
            }
            _targetBounds = CalculateBounds(_viewport, scale, desired);
            _placedBounds = null;
            if (_visible) ApplyAnimationVisuals();
        }
        finally { _placing = false; }
    }

    private void BeginEntry()
    {
        _phase = "entering";
        _animationDurationMs = _frame.EnterMs;
        StartAnimationClock();
    }

    private void BeginExit()
    {
        _timer?.Stop();
        _timer = null;
        StopAnimation();
        _phase = "exiting";
        _animationDurationMs = Dlss5ToastFrame.ExitMs;
        StartAnimationClock();
    }

    private void StartAnimationClock()
    {
        _fromFrame = _frame;
        _animationElapsedMs = 0;
        _animationStart = Stopwatch.GetTimestamp();
        // Follow compositor frames. The watchdog only samples when rendering
        // stalls, e.g. an occluded XAML surface or a completely transparent HWND.
        var timer = _root.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            if (_animationTimer == timer && Stopwatch.GetElapsedTime(_animationStart).TotalMilliseconds
                - _animationElapsedMs >= 24) AdvanceAnimation();
        };
        _animationTimer = timer;
        CompositionTarget.Rendering += RenderFrame;
        timer.Start();
    }

    private void RenderFrame(object? sender, object args) => AdvanceAnimation();

    private void AdvanceAnimation()
    {
        if (_disposed || _animationTimer == null) return;
        try
        {
            _animationElapsedMs = Math.Min(Stopwatch.GetElapsedTime(_animationStart).TotalMilliseconds, _animationDurationMs);
            var entering = _phase == "entering";
            _frame = entering ? _fromFrame.Enter(_animationElapsedMs) : Dlss5ToastFrame.Exit(_animationElapsedMs);
            ApplyAnimationVisuals();
            if (_animationElapsedMs < _animationDurationMs) return;
            if (!entering) { Hide(); return; }
            StopAnimation();
            _phase = "holding";
            StartHoldTimer();
        }
        catch (Exception error)
        {
            ReportDiagnostic("desktop_animation_failed " + error.GetType().Name + ": " + error.Message);
            Hide();
        }
    }

    private void ApplyAnimationVisuals()
    {
        if (_disposed || _targetBounds.Width <= 0) return;
        _textPanel.Opacity = _iconView.Opacity = _frame.Opacity;
        var stripe = Math.Min(1, _layout.Stripe * _layout.Scale / _targetBounds.Width);
        _bandScale.ScaleX = _frame.Band > 0 ? stripe + (1 - stripe) * _frame.Band : 0;
        var x = _targetBounds.X;
        var y = _targetBounds.Y;
        int width = _targetBounds.Width, height = _targetBounds.Height;
        var visible = (int)Math.Round(width * _frame.Reveal);
        var left = width - visible;
        if (_clipLeft != left || _clippedWidth != visible || _clippedHeight != height)
        {
            // Clip the stationary HWND from its right edge, preserving focus
            // and avoiding per-frame moves, resizes and cross-monitor flicker.
            var region = Native.CreateRectRgn(left, 0, width, height);
            if (region == 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "DLSS5 notification clipping allocation failed.");
            if (Native.SetWindowRgn(Hwnd, region, true) == 0)
            {
                var error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "DLSS5 notification clipping failed.");
                Native.DeleteObject(region);
                throw error;
            }
            _clipLeft = left;
            _clippedWidth = visible;
            _clippedHeight = height;
        }
        if (_placedBounds is { } last && last.X == x && last.Y == y && last.Width == width && last.Height == height)
            return;
        if (!Native.SetWindowPos(Hwnd, 0, x, y, width, height, Native.SwpNoActivate | Native.SwpNoZOrder))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "DLSS5 notification animation placement failed.");
        _placedBounds = new RectInt32(x, y, width, height);
    }

    private void ReportDiagnostic(string message)
    {
        try { Diagnostic?.Invoke(message); }
        catch (Exception) { } // Diagnostic persistence cannot disrupt the game.
    }

    private void StopAnimation()
    {
        if (_animationTimer is null) return;
        CompositionTarget.Rendering -= RenderFrame;
        _animationTimer.Stop();
        _animationTimer = null;
    }

    private void DrawIcon(bool success)
    {
        _icon.Children.Clear();
        var brush = new SolidColorBrush(success ? Accent : Warning);
        var ring = new Ellipse { Width = 48, Height = 48, Stroke = brush, StrokeThickness = 5 };
        Canvas.SetLeft(ring, 4);
        Canvas.SetTop(ring, 6);
        _icon.Children.Add(ring);
        // A simple state mark, drawn with vectors so it remains crisp at every monitor DPI.
        if (success)
        {
            var check = new Polyline
            {
                Points = new PointCollection { new(17, 30), new(25, 38), new(40, 22) },
                Stroke = brush,
                StrokeThickness = 5,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
            };
            _icon.Children.Add(check);
        }
        else
        {
            var stem = new Rectangle { Width = 5, Height = 18, RadiusX = 2.5, RadiusY = 2.5, Fill = brush };
            Canvas.SetLeft(stem, 25.5);
            Canvas.SetTop(stem, 17);
            _icon.Children.Add(stem);
            var dot = new Ellipse { Width = 5, Height = 5, Fill = brush };
            Canvas.SetLeft(dot, 25.5);
            Canvas.SetTop(dot, 39);
            _icon.Children.Add(dot);
        }
    }

    private void DrawDisplayStateIcon(bool paused)
    {
        _icon.Children.Clear();
        var brush = new SolidColorBrush(paused ? Inactive : Accent);
        var ring = new Ellipse { Width = 48, Height = 48, Stroke = brush, StrokeThickness = 5 };
        Canvas.SetLeft(ring, 4);
        Canvas.SetTop(ring, 6);
        _icon.Children.Add(ring);
        if (paused)
        {
            foreach (var left in new[] { 18.0, 31.0 })
            {
                var bar = new Rectangle { Width = 7, Height = 23, RadiusX = 1, RadiusY = 1, Fill = brush };
                Canvas.SetLeft(bar, left);
                Canvas.SetTop(bar, 18.5);
                _icon.Children.Add(bar);
            }
        }
        else
        {
            _icon.Children.Add(new Polygon
            {
                Points = new PointCollection { new(22, 18), new(22, 42), new(41, 30) },
                Fill = brush,
            });
        }
    }

    private static string NormalizeReason(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var text = value.Trim().Replace('\r', ' ').Replace('\t', ' ');
        return text.Length <= 600 ? text : text[..599] + "…";
    }

    private void CancelTimer()
    {
        _generation++;
        _timer?.Stop();
        _timer = null;
    }

    private void WindowClosed(object sender, WindowEventArgs args)
    {
        CancelTimer();
        StopAnimation();
        _visible = false;
        _disposed = true;
        _phase = "hidden";
        Native.RemoveWindowSubclass(Hwnd, _subclass, WindowSubclassId);
        _window.Closed -= WindowClosed;
    }

    private nint HandleWindowMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == 0x0083) return 0; // WM_NCCALCSIZE: client covers the entire popup.
        if (message == 0x0085) return 0; // WM_NCPAINT: no native outline.
        if (message == 0x0086) return 1; // WM_NCACTIVATE: no active/inactive border.
        if (message == 0x0084) return -1; // WM_NCHITTEST: HTTRANSPARENT.
        if (message == 0x0021) return 3; // WM_MOUSEACTIVATE: MA_NOACTIVATE.
        var result = Native.DefSubclassProc(hwnd, message, wParam, lParam);
        if (!_disposed && _visible && message is 0x02E0 or 0x007E) // DPI / display changed.
            _root.DispatcherQueue.TryEnqueue(() =>
            {
                try { PlaceWindow(); }
                catch (Exception error)
                {
                    ReportDiagnostic("desktop_reposition_failed " + error.GetType().Name + ": " + error.Message);
                    Hide();
                }
            });
        return result;
    }

    internal sealed record Dlss5ToastSnapshot(
        long Hwnd, bool Visible, bool Disposed, bool Success, string Title, string Reason, long ExtendedStyle,
        bool NoActivate, bool ToolWindow, bool ClickThrough, bool Layered, bool Topmost, bool HiddenFromSwitchers,
        int X, int Y, int Width, int Height,
        int MonitorX, int MonitorY, int MonitorWidth, int MonitorHeight,
        int WorkAreaX, int WorkAreaY, int WorkAreaWidth, int WorkAreaHeight, uint Dpi,
        double LogicalWidth, double LogicalHeight, bool TimerRunning, long Generation, string Kind,
        string Phase, bool AnimationRunning, double AnimationElapsedMs, double StripeWidth, double ContentOpacity,
        int TargetX, int TargetY, int TargetWidth, int TargetHeight, double BandFraction, int ClippedWidth,
        string UiLanguage, double TitleFontSize, double ReasonFontSize,
        int ViewportX, int ViewportY, int ViewportWidth, int ViewportHeight);

    private static class Native
    {
        internal const int GwlStyle = -16;
        internal const int GwlExStyle = -20;
        internal const uint WsCaption = 0x00C00000;
        internal const uint WsThickFrame = 0x00040000;
        internal const uint WsBorder = 0x00800000;
        internal const uint WsDlgFrame = 0x00400000;
        internal const uint WsPopup = 0x80000000;
        internal const long WsExTopmost = 0x00000008;
        internal const long WsExTransparent = 0x00000020;
        internal const long WsExToolWindow = 0x00000080;
        internal const long WsExWindowEdge = 0x00000100;
        internal const long WsExClientEdge = 0x00000200;
        internal const long WsExStaticEdge = 0x00020000;
        internal const long WsExDlgModalFrame = 0x00000001;
        internal const long WsExAppWindow = 0x00040000;
        internal const long WsExLayered = 0x00080000;
        internal const long WsExNoActivate = 0x08000000;
        internal const uint LwaAlpha = 2;
        internal const uint SwpNoSize = 1;
        internal const uint SwpNoMove = 2;
        internal const uint SwpNoActivate = 0x10;
        internal const uint SwpNoZOrder = 4;
        internal const uint SwpFrameChanged = 0x20;
        internal static readonly nint HwndTopmost = -1;

        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect
        {
            internal int Left, Top, Right, Bottom;
            internal readonly RectInt32 ToRectInt32() => new(Left, Top, Right - Left, Bottom - Top);
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MonitorInfo { internal int Size; internal Rect Monitor; internal Rect Work; internal uint Flags; }

        internal delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern nint GetWindowLongPtr(nint hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] internal static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetLayeredWindowAttributes(nint hwnd, uint colorKey, byte alpha, uint flags);
        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetWindowRect(nint hwnd, out Rect rect);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetClientRect(nint hwnd, out Rect rect);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ClientToScreen(nint hwnd, ref PointInt32 point);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsIconic(nint hwnd);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindowVisible(nint hwnd);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindow(nint hwnd);
        [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern nint GetDesktopWindow();
        [DllImport("user32.dll")] internal static extern nint MonitorFromWindow(nint hwnd, uint flags);
        [DllImport("gdi32.dll", SetLastError = true)] internal static extern nint CreateRectRgn(int left, int top, int right, int bottom);
        [DllImport("user32.dll", SetLastError = true)] internal static extern int SetWindowRgn(nint hwnd, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool DeleteObject(nint handle);
        [DllImport("dwmapi.dll")] internal static extern int DwmSetWindowAttribute(nint hwnd, uint attribute, ref int value, int size);
        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
        [DllImport("shcore.dll")] internal static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);
        [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
        [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
        [DllImport("comctl32.dll")] internal static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    }
}
