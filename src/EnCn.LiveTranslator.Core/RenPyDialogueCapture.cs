using System.Diagnostics;
using System.Text;

namespace EnCn.LiveTranslator.App;

// In-memory consent for one launch of the selected original, even when launching a replica.
internal static class RenPyDialogueCapture
{
    internal const string Variable="EN_CN_LT_DIALOGUE_TAB_UTF8";
    private sealed record Pending(string Exe,string File,long Created);
    private static Pending? pending;
    private static readonly object Gate=new();

    internal static string Arm(GameInfo game)
    {
        if(game.Engine!=GameEngineKind.RenPy)throw new InvalidDataException("Ren’Py EXE required.");
        var exe=Path.GetFullPath(game.ExecutablePath);
        var folder=Path.Combine(GameLibrary.Root,"Dialogue");
        if(GameLibrary.Inside(game.RootDirectory,folder))throw new IOException("Keep TranslatorLAB outside the game.");
        var file=Path.Combine(folder,DateTime.UtcNow.ToString("yyyyMMdd-HHmmss",
            System.Globalization.CultureInfo.InvariantCulture)+"-"+Guid.NewGuid().ToString("N")+".tab");
        GameLibrary.Guard(file);
        Directory.CreateDirectory(folder);
        lock(Gate)pending=new(exe,file,Environment.TickCount64);
        return file;
    }

    internal static void Configure(ProcessStartInfo start,GameInfo original)
    {
        start.Environment.Remove(Variable);
        if(original.Engine!=GameEngineKind.RenPy)return;
        lock(Gate)
        {
            if(pending is not {} item || !string.Equals(item.Exe,Path.GetFullPath(original.ExecutablePath),
                StringComparison.OrdinalIgnoreCase))return;
            pending=null;
            if(Environment.TickCount64-item.Created>30*60*1000)return;
            GameLibrary.Guard(item.File);
            if(File.Exists(item.File) || File.Exists(item.File+".part"))return;
            start.Environment[Variable]=Convert.ToBase64String(Encoding.UTF8.GetBytes(item.File));
        }
    }
}
