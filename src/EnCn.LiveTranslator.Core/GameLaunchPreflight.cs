namespace EnCn.LiveTranslator.App;

internal static class GameLaunchPreflight
{
    internal static void Validate(GameInfo game)
    {
        if (!File.Exists(game.ExecutablePath)) throw new FileNotFoundException("所选游戏启动文件已不存在。", game.ExecutablePath);
        if (!Directory.Exists(game.RootDirectory)) throw new DirectoryNotFoundException("游戏工作目录已不存在。");
        var name = Path.GetFileNameWithoutExtension(game.ExecutablePath).ToLowerInvariant();
        if (name is "python" or "pythonw" or "zsync" or "zsyncmake" or "chromedriver" or "notification_helper" or "nwjc"
            || name.StartsWith("unitycrash", StringComparison.Ordinal) || name.StartsWith("unins", StringComparison.Ordinal))
            throw new InvalidOperationException("所选文件是运行库或辅助工具，请选择游戏目录中的主程序。");
        if (GameDetector.ReadPeMachine(game.ExecutablePath) is not (0x014c or 0x8664 or 0xaa64))
            throw new InvalidDataException("所选文件不是完整的 Windows 游戏程序，可能尚未解压或文件已损坏。");
        if (game.Engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz
            && !IsNwHost(game.ExecutablePath))
        {
            var host = Directory.EnumerateFiles(game.RootDirectory, "*.exe").FirstOrDefault(IsNwHost);
            if (host is not null)
                throw new InvalidOperationException("所选程序未确认为游戏入口；此目录已找到 NW.js 游戏主程序，请选择：" + Path.GetFileName(host));
        }
        if (game.Engine == GameEngineKind.RenPy)
        {
            var lib = Path.Combine(game.RootDirectory, "lib");
            if (!Directory.Exists(lib) || !Directory.EnumerateDirectories(lib).Any(path =>
                    Path.GetFileName(path).Contains("windows", StringComparison.OrdinalIgnoreCase)
                    && Directory.EnumerateFiles(path, "*.exe").Any()))
                throw new InvalidDataException("Ren’Py 缺少 Windows 运行库，请完整解压游戏后再启动。");
        }
    }

    private static bool IsNwHost(string path)
    {
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
        return string.Equals(version.OriginalFilename, "nw.exe", StringComparison.OrdinalIgnoreCase)
            && string.Equals(version.ProductName, "nwjs", StringComparison.OrdinalIgnoreCase);
    }

    internal static string DescribeStartError(int code) => code switch
    {
        2 or 3 => "游戏启动文件或运行目录不存在，请重新选择游戏主程序。",
        5 => "系统拒绝访问游戏程序，请检查文件权限或安全软件的拦截记录。",
        193 or 216 => "游戏程序损坏，或程序架构与当前 Windows 不兼容。",
        267 => "游戏工作目录无效，请重新完整解压游戏。",
        740 => "该游戏要求管理员权限，当前普通权限无法启动。",
        _ => "Windows 未能启动游戏，系统错误码：" + code.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };
}
