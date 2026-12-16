using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.App;

Console.OutputEncoding = Encoding.UTF8;
string? Argument(string key) => args.SkipWhile(item => item != key).Skip(1).FirstOrDefault();
var inventoryPath = Argument("--inventory");
var root = Argument("--root");
var output = Argument("--output") ?? Path.Combine(AppContext.BaseDirectory, "compatibility-report.json");
var paths = new List<string>();
if (inventoryPath is not null)
{
    using var inventory = JsonDocument.Parse(File.ReadAllText(inventoryPath));
    foreach (var game in inventory.RootElement.GetProperty("projects").EnumerateArray())
        paths.Add(game.GetProperty("executablePath").GetString()!);
}
else if (root is not null && Directory.Exists(root))
{
    var pending = new Stack<string>(); pending.Push(Path.GetFullPath(root));
    while (pending.TryPop(out var directory))
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.exe"))
        {
            var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
            if (name is "python" or "pythonw" or "zsync" or "zsyncmake" or "chromedriver" or "notification_helper" or "config"
                || name.StartsWith("unitycrash") || name.StartsWith("unins") || name.StartsWith("dxweb") || name.StartsWith("vcredist")) continue;
            paths.Add(file);
        }
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(child).ToLowerInvariant();
            if (name is "lib" or "renpy" or "node_modules" or "monobleedingedge" or "livetranslatordata" or "saves" or "cache"
                || name.EndsWith("_data") || (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
            pending.Push(child);
        }
    }
}
else
{
    Console.WriteLine("用法：游戏兼容性测试器 --root 游戏总目录 --output 报告.json");
    return 2;
}
var results = new List<object>();
var jsonOptions = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
{
    var stage = "选择游戏/识别引擎";
    try
    {
        var game = GameDetector.Detect(path);
        stage = "启动文件与运行库";
        GameLaunchPreflight.Validate(game);
        stage = "语言来源与中文归属";
        var language = game.Engine == GameEngineKind.RenPy ? RenPyLaunchLanguagePlan.Inspect(game.DataDirectory, "en") : null;
        stage = "启动参数及文字桥配置";
        var settings = new AppSettings { GameExecutable = path, SourceLanguage = "en", TargetLanguage = "zh-CN" };
        var info = new GameLauncher().CreateStartInfo(game, 12345, settings, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "isolated-cache.json"),
            language?.RuntimeOnly == true ? language.RuntimeSourceLanguage : "live_translator_schinese", language?.RuntimeSourceLanguage,
            install: false, diagnosticBridgeDirectory: Path.Combine(AppContext.BaseDirectory, "bridge"));
        var launchExecutable = game.Engine switch
        {
            GameEngineKind.Godot => GodotGameAdapter.RuntimeExecutable(game.ExecutablePath),
            GameEngineKind.UnityIl2Cpp => ModeLifeGameAdapter.RuntimeExecutable(game.ExecutablePath),
            _ => game.ExecutablePath,
        };
        if (info.FileName != launchExecutable || info.WorkingDirectory != Path.GetDirectoryName(launchExecutable) || info.UseShellExecute)
            throw new InvalidDataException("启动目标或工作目录不一致。");
        var historical = new[] { "traceback.txt", "errors.txt" }.Select(name => Path.Combine(game.RootDirectory, name))
            .Where(File.Exists).Select(file => new { File = file, ModifiedUtc = File.GetLastWriteTimeUtc(file), Bytes = new FileInfo(file).Length }).ToArray();
        results.Add(new { Executable = path, Engine = game.Engine.ToString(), Status = "启动前检查通过", RuntimeLaunched = false,
            RenPyBridge = game.Engine == GameEngineKind.RenPy ? game.RenPyBridgeMode.ToString() : null,
            RenderingCompatibility = game.Engine == GameEngineKind.RenPy ? GameDetector.GetRenPyRenderingCompatibility(game) : null,
            Language = language, HistoricalErrorFiles = historical,
            Limitation = "已检查实际启动参数；未运行游戏，历史报错不代表本轮启动结果。" });
        Console.WriteLine("通过 " + path);
    }
    catch (Exception error)
    {
        results.Add(new { Executable = path, Status = "需要处理", Stage = stage, ErrorType = error.GetType().Name,
            Reason = error.Message, RuntimeLaunched = false });
        Console.WriteLine("需处理 " + path + "：" + error.Message);
    }
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
    File.WriteAllText(output, JsonSerializer.Serialize(new { CreatedUtc = DateTime.UtcNow,
        Mode = "只读启动诊断：使用与软件启动按钮相同的识别、语言选择、启动配置逻辑",
        GamesLaunched = false, GameFilesChanged = false, ApiRequests = false, Results = results }, jsonOptions));
}
Console.WriteLine("完成 " + results.Count + " 项；报告：" + Path.GetFullPath(output));
return 0;
