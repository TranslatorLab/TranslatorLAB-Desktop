using System.Globalization;
using System.Runtime.InteropServices;
using EnCn.LiveTranslator.UnityIl2Cpp;

namespace Doorstop;

public static class Entrypoint
{
    private delegate void TimerCallback(nint window, uint message, nuint timer, uint time);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nuint SetTimer(nint window, nuint timer, uint interval, TimerCallback callback);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(nint window, nuint timer);

    private static readonly TimerCallback Tick = OnTimer;
    private static GameTextBridge? _bridge;
    private static int _port;
    private static bool _ticking;

    public static void Start()
    {
        if (Environment.GetEnvironmentVariable("EN_CN_LT_IL2CPP_MODE_LIFE") != "1"
            || !int.TryParse(Environment.GetEnvironmentVariable("EN_CN_LT_PORT"),
                NumberStyles.None, CultureInfo.InvariantCulture, out _port)
            || _port is < 1 or > 65535) return;

        // Doorstop enters from Unity's IL2CPP initializer. The window message pump
        // invokes the timer on that same thread after initialization has returned.
        if (SetTimer(0, 0, 200, Tick) == 0)
            Report(new InvalidOperationException("Could not start the Unity main-thread timer."));
    }

    private static void OnTimer(nint window, uint message, nuint timer, uint time)
    {
        if (_ticking) return;
        _ticking = true;
        try
        {
            _bridge ??= new GameTextBridge(_port);
            _bridge.Update();
        }
        catch (Exception exception)
        {
            Report(exception);
            KillTimer(0, timer);
            try { _bridge?.Dispose(); }
            catch (Exception error) { Report(error); }
        }
        finally { _ticking = false; }
    }

    internal static void Report(Exception exception)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("EN_CN_LT_IL2CPP_DIAGNOSTIC");
            if (!string.IsNullOrEmpty(path)) File.WriteAllText(path,
                System.Text.Json.JsonSerializer.Serialize(new { code = "init_failed", detail = exception.ToString() }));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
