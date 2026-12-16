using System.Runtime.InteropServices;

namespace EnCn.LiveTranslator.App;

/// <summary>UI-thread owned hotkey registration; inactive applications keep all their keyboard input.</summary>
internal sealed class Dlss5HotkeyService : IDisposable
{
    private const nuint SubclassId = 0xD156;
    private const uint NoRepeat = 0x4000;
    private readonly nint _window;
    private readonly Native.SubclassProc _subclass;
    private readonly Native.WinEventProc _foregroundChanged;
    private nint _foregroundHook;
    private nint _targetWindow;
    private uint _targetProcessId;
    private bool _enabled;
    private bool _disposed;
    private int _captureDepth;
    private ushort _registeredId;
    private Hotkey? _configured;

    internal event Action? Pressed;
    internal event Action<string>? CapturePressed;
    internal event Action<string>? RegistrationFailed;
    internal event Action? RegistrationSucceeded;
    internal string CurrentHotkey => _configured?.Text ?? string.Empty;
    internal string? LastError { get; private set; }
    internal bool IsRegistered => _registeredId != 0;
    internal int RegistrationId => _registeredId;
    internal bool IsCapturing => _captureDepth > 0;
    internal bool IsDisposed => _disposed;

    internal Dlss5HotkeyService(nint window)
    {
        if (!Native.IsWindow(window)) throw new ArgumentException("快捷键需要有效窗口。", nameof(window));
        _window = window;
        _subclass = WindowMessage;
        _foregroundChanged = (_, _, _, _, _, _, _) => RefreshActivation();
        if (!Native.SetWindowSubclass(window, _subclass, SubclassId, 0))
            throw new InvalidOperationException("无法接收 DLSS5 快捷键消息。");
        _foregroundHook = Native.SetWinEventHook(3, 3, 0, _foregroundChanged, 0, 0, 0);
        if (_foregroundHook == 0)
        {
            Native.RemoveWindowSubclass(window, _subclass, SubclassId);
            throw new InvalidOperationException("无法监测游戏前台窗口，未启用全局快捷键。");
        }
    }

    internal void SetTargetWindow(nint window)
    {
        if (_disposed) return;
        _targetWindow = window;
        Native.GetWindowThreadProcessId(window, out _targetProcessId);
        RefreshActivation();
    }

    internal void SetEnabled(bool enabled)
    {
        if (_disposed) return;
        _enabled = enabled;
        RefreshActivation();
    }

    internal void RefreshActivation()
    {
        if (_disposed) return;
        if (!ShouldRegister())
        {
            ReleaseRegistration();
            return;
        }
        if (IsRegistered || _configured is null) return;
        if (TryRegister(_configured, out var id, out var error))
        {
            _registeredId = id;
            LastError = null;
            RegistrationSucceeded?.Invoke();
            return;
        }
        if (LastError == error) return;
        LastError = error;
        RegistrationFailed?.Invoke(error!);
    }

    internal bool TrySetHotkey(string? value, out string? error)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryParse(value, out var candidate, out error)) return false;
        if (candidate is null)
        {
            ReleaseRegistration();
            _configured = null;
            LastError = null;
            return true;
        }
        if (candidate == _configured && IsRegistered)
        {
            LastError = null;
            return true;
        }
        // First reserve the replacement under a different ID. A conflict cannot
        // destroy either the previous preference or its live registration.
        if (!TryRegister(candidate, out var newId, out error)) return false;
        ReleaseRegistration();
        _configured = candidate;
        _registeredId = newId;
        LastError = null;
        if (!ShouldRegister()) ReleaseRegistration();
        return true;
    }

    internal IDisposable BeginCapture()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _captureDepth++;
        return new CaptureLease(this);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseRegistration();
        if (_foregroundHook != 0) Native.UnhookWinEvent(_foregroundHook);
        _foregroundHook = 0;
        Native.RemoveWindowSubclass(_window, _subclass, SubclassId);
        _captureDepth = 0;
        Pressed = null;
        CapturePressed = null;
        RegistrationFailed = null;
        RegistrationSucceeded = null;
    }

    internal static bool TryNormalizeHotkey(string? value, out string normalized, out string? error)
    {
        var success = TryParse(value, out var hotkey, out error);
        normalized = hotkey?.Text ?? string.Empty;
        return success;
    }

    internal static bool TryCreateHotkey(uint key, bool control, bool alt, bool shift, bool windows,
        out string normalized, out string? error)
    {
        normalized = string.Empty;
        if (windows)
        {
            error = "Win 组合键保留给系统，请使用 Ctrl、Alt、Shift 或单键。";
            return false;
        }
        var name = KeyName(key);
        if (name is null)
        {
            error = "请按字母、数字、功能键或常用按键，可搭配 Ctrl、Alt、Shift。";
            return false;
        }
        return TryNormalizeHotkey((control ? "Ctrl+" : "") + (alt ? "Alt+" : "") +
            (shift ? "Shift+" : "") + name, out normalized, out error);
    }

    private bool ShouldRegister()
    {
        if (!_enabled || _configured is null || !Native.IsWindow(_targetWindow)) return false;
        Native.GetWindowThreadProcessId(_targetWindow, out var processId);
        if (processId == 0 || processId != _targetProcessId) return false;
        var foreground = Native.GetForegroundWindow();
        return foreground != 0 && Native.GetAncestor(foreground, 2) == Native.GetAncestor(_targetWindow, 2);
    }

    private bool TryRegister(Hotkey hotkey, out ushort id, out string? error)
    {
        id = Native.GlobalAddAtom("EN_CN_LT.DLSS5." + Guid.NewGuid().ToString("N"));
        if (id == 0)
        {
            error = "系统未能分配快捷键，请稍后重试。";
            return false;
        }
        if (Native.RegisterHotKey(_window, id, hotkey.Modifiers | NoRepeat, hotkey.Key))
        {
            error = null;
            return true;
        }
        var code = Marshal.GetLastWin32Error();
        Native.GlobalDeleteAtom(id);
        id = 0;
        error = code == 1409
            ? "该快捷键已被其他程序占用，请换一个组合键。"
            : "系统无法注册该快捷键，请换一个组合键。";
        return false;
    }

    private void ReleaseRegistration()
    {
        if (_registeredId == 0) return;
        Native.UnregisterHotKey(_window, _registeredId);
        Native.GlobalDeleteAtom(_registeredId);
        _registeredId = 0;
    }

    private nint WindowMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == 0x0312 && !_disposed && _registeredId != 0 && wParam == _registeredId)
        {
            var key = (uint)((long)lParam >> 16) & 0xffff;
            var modifiers = (uint)(long)lParam & 0xf;
            if (_configured is null || key != _configured.Key || modifiers != _configured.Modifiers) return 0;
            if (_captureDepth > 0) CapturePressed?.Invoke(CurrentHotkey);
            else if (ShouldRegister()) Pressed?.Invoke();
            else RefreshActivation();
            return 0;
        }
        if (message == 0x0082) Dispose(); // WM_NCDESTROY: the window cannot retain registrations.
        return Native.DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private static bool TryParse(string? value, out Hotkey? hotkey, out string? error)
    {
        hotkey = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        var parts = value.Trim().Split('+', StringSplitOptions.TrimEntries);
        uint modifiers = 0;
        for (var index = 0; index < parts.Length - 1; index++)
        {
            var part = parts[index];
            uint modifier = part.ToUpperInvariant() switch { "CTRL" or "CONTROL" => 2, "ALT" => 1, "SHIFT" => 4, _ => 0 };
            if (modifier == 0 || (modifiers & modifier) != 0)
            {
                error = part.Equals("Win", StringComparison.OrdinalIgnoreCase) || part.Equals("Windows", StringComparison.OrdinalIgnoreCase)
                    ? "Win 组合键保留给系统，请使用 Ctrl、Alt、Shift 或单键。"
                    : "快捷键格式无效，请重新录入。";
                return false;
            }
            modifiers |= modifier;
        }
        var key = ParseKey(parts[^1]);
        if (key == 0)
        {
            error = "请按字母、数字、功能键或常用按键，可搭配 Ctrl、Alt、Shift。";
            return false;
        }
        if (key == 0x7B || ((modifiers & 1) != 0 && key is 0x09 or 0x73) ||
            ((modifiers & 3) == 3 && key == 0x2E))
        {
            error = "此组合键保留给系统，请换一个快捷键。";
            return false;
        }
        var text = ((modifiers & 2) != 0 ? "Ctrl+" : "") + ((modifiers & 1) != 0 ? "Alt+" : "") +
            ((modifiers & 4) != 0 ? "Shift+" : "") + KeyName(key);
        hotkey = new Hotkey(text, key, modifiers);
        return true;
    }

    private static uint ParseKey(string value)
    {
        var name = value.ToUpperInvariant();
        if (name.Length == 1 && (name[0] is >= 'A' and <= 'Z' or >= '0' and <= '9')) return name[0];
        if (name.StartsWith('F') && int.TryParse(name.AsSpan(1), out var function) && function is >= 1 and <= 24)
            return (uint)(0x6F + function);
        if (name.StartsWith("NUMPAD", StringComparison.Ordinal) && int.TryParse(name.AsSpan(6), out var digit) && digit is >= 0 and <= 9)
            return (uint)(0x60 + digit);
        return NamedKeys.FirstOrDefault(pair => pair.Value.Equals(value, StringComparison.OrdinalIgnoreCase)).Key;
    }

    private static string? KeyName(uint key)
    {
        if (key is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A) return ((char)key).ToString();
        if (key is >= 0x70 and <= 0x87) return "F" + (key - 0x6F);
        if (key is >= 0x60 and <= 0x69) return "NumPad" + (key - 0x60);
        return NamedKeys.GetValueOrDefault(key);
    }

    private static readonly IReadOnlyDictionary<uint, string> NamedKeys = new Dictionary<uint, string>
    {
        [0x08] = "Backspace", [0x09] = "Tab", [0x0D] = "Enter", [0x20] = "Space",
        [0x21] = "PageUp", [0x22] = "PageDown", [0x23] = "End", [0x24] = "Home",
        [0x25] = "Left", [0x26] = "Up", [0x27] = "Right", [0x28] = "Down",
        [0x2D] = "Insert", [0x2E] = "Delete", [0x6A] = "Multiply", [0x6B] = "Add",
        [0x6D] = "Subtract", [0x6E] = "Decimal", [0x6F] = "Divide", [0xBA] = "Semicolon",
        [0xBB] = "Plus", [0xBC] = "Comma", [0xBD] = "Minus", [0xBE] = "Period",
        [0xBF] = "Slash", [0xC0] = "Backtick", [0xDB] = "LeftBracket", [0xDC] = "Backslash",
        [0xDD] = "RightBracket", [0xDE] = "Quote",
    };

    private sealed record Hotkey(string Text, uint Key, uint Modifiers);
    private sealed class CaptureLease(Dlss5HotkeyService owner) : IDisposable
    {
        private Dlss5HotkeyService? _owner = owner;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current is not null && current._captureDepth > 0) current._captureDepth--;
        }
    }

    private static class Native
    {
        internal delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
        internal delegate void WinEventProc(nint hook, uint eventType, nint hwnd, int objectId, int childId, uint threadId, uint eventTime);
        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool UnregisterHotKey(nint hwnd, int id);
        [DllImport("kernel32.dll", EntryPoint = "GlobalAddAtomW", CharSet = CharSet.Unicode)] internal static extern ushort GlobalAddAtom(string value);
        [DllImport("kernel32.dll")] internal static extern ushort GlobalDeleteAtom(ushort atom);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindow(nint hwnd);
        [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern nint GetAncestor(nint hwnd, uint flags);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
        [DllImport("user32.dll")] internal static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint module, WinEventProc callback, uint processId, uint threadId, uint flags);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool UnhookWinEvent(nint hook);
        [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
        [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
        [DllImport("comctl32.dll")] internal static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    }
}
