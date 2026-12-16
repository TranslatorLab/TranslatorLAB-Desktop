using Microsoft.UI.Xaml;

namespace EnCn.LiveTranslator.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        UnhandledException += (_, exception) =>
        {
            if (WritePreviewFailure(exception.Exception))
            {
                exception.Handled = true;
                Exit();
            }
        };
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();

        var dlss5ToastPreviewIndex = Array.IndexOf(arguments, "--dlss5-toast-preview");
        var activityStress = arguments.Contains("--activity-stress-preview", StringComparer.Ordinal);
        var preview = arguments.Contains("--ui-preview", StringComparer.Ordinal) || dlss5ToastPreviewIndex >= 0 || activityStress;
        try
        {
            if (!preview) TestUserDataProfile.InitializeFromPackage();
            _window = new MainWindow(preview);
            if (dlss5ToastPreviewIndex >= 0) _window.AppWindow.Show(activateWindow: false);
            else _window.Activate();
            var snapshotIndex = Array.IndexOf(arguments, "--ui-snapshot");
            if (dlss5ToastPreviewIndex >= 0 && dlss5ToastPreviewIndex + 1 < arguments.Length)
                _ = _window.RunDlss5ToastPreviewAsync(arguments[dlss5ToastPreviewIndex + 1]);
            else if (activityStress)
                _ = _window.RunActivityStressPreviewAsync(arguments);
            else if (preview && snapshotIndex >= 0 && snapshotIndex + 1 < arguments.Length)
                _ = _window.RunPreviewAsync(arguments[snapshotIndex + 1]);
        }
        catch (Exception exception) when (preview && WritePreviewFailure(exception)) { Exit(); }
    }

    private static bool WritePreviewFailure(Exception exception)
    {
        var arguments = Environment.GetCommandLineArgs();
        var toastIndex = Array.IndexOf(arguments, "--dlss5-toast-preview");
        var index = toastIndex >= 0 ? toastIndex : Array.IndexOf(arguments,"--ui-snapshot");
        if (index < 0 || index + 1 >= arguments.Length || toastIndex < 0 && !arguments.Contains("--ui-preview")) return false;
        try
        {
            var directory = Path.GetFullPath(arguments[index + 1]);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory,"preview-startup-error.txt"),exception.ToString());
        }
        catch { }
        return true;
    }
}
