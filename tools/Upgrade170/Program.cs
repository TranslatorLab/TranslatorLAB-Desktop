using System.Globalization;

namespace TranslatorLab.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--verify-payload"]) return Migration.SelfTest();
        ApplicationConfiguration.Initialize();
        Application.Run(new UpgradeWindow(args.Length == 1 ? args[0] : null));
        return 0;
    }
}

internal sealed record Step(string Text, int Percent, bool Committing = false);

internal static partial class Migration
{
    internal static string Text(string zh, string tw, string en)
    {
        var language = CultureInfo.CurrentUICulture;
        if (language.TwoLetterISOLanguageName != "zh") return en;
        return language.Name.Contains("Hant", StringComparison.OrdinalIgnoreCase) ||
            language.Name is "zh-TW" or "zh-HK" or "zh-MO" ? tw : zh;
    }
}
