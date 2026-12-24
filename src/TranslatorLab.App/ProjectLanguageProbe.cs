namespace TranslatorLab.App;

// Selection and results belong to the UI thread. The worker receives only an
// immutable snapshot; neither the project nor the saved AUTO preference changes.
internal sealed class ProjectLanguageProbe
{
    internal sealed record Selection(string Id, string Executable, string Source, string Target);
    private readonly Dictionary<string, (Selection Key, RenPyAutoLanguageInfo? Value)> _checked = new();
    private readonly Func<Selection, CancellationToken, RenPyAutoLanguageInfo?> _inspect;
    private readonly SemaphoreSlim _reader = new(1, 1);
    private CancellationTokenSource? _pending;
    private Task _task = Task.CompletedTask;
    internal Selection? Selected { get; private set; }
    internal RenPyAutoLanguageInfo? Current { get; private set; }
    internal bool Checking => _pending is not null;
    internal bool Failed { get; private set; }

    internal ProjectLanguageProbe(Func<Selection, CancellationToken, RenPyAutoLanguageInfo?>? inspect = null) =>
        _inspect = inspect ?? Inspect;

    internal static string NewSource(GameProject? parent) => parent?.SourceLanguage ?? "auto";

    private static RenPyAutoLanguageInfo? Inspect(Selection selected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Other engines have their own launch checks. Do not scan their data
        // or open a fallback caption route just to populate this badge.
        var root = Path.GetDirectoryName(selected.Executable);
        if (string.IsNullOrEmpty(root) || !Directory.Exists(Path.Combine(root, "renpy"))
            || !Directory.Exists(Path.Combine(root, "game"))) return null;
        var game = GameDetector.Detect(selected.Executable);
        if (game.Engine != GameEngineKind.RenPy) return null;
        token.ThrowIfCancellationRequested();
        var info = RenPyAutoLanguage.Inspect(game.DataDirectory, selected.Source, selected.Target, token);
        // A launch plan may hold all of a game's script text. Keep only the
        // small language identifiers needed to redisplay the badge.
        return new(info.Source, info.TargetName, BaseLanguage: info.BaseLanguage);
    }

    internal string? Summary(string uiLanguage)
    {
        string Text(string source) => UiStrings.Translate(source, uiLanguage);
        string Label(string code) => HyLanguageCatalog.Find(code) is { } language ? Text(language.Label) : code;
        if (Checking) return Text("正在识别游戏语言…");
        if (Failed) return Text("暂时无法识别游戏语言，启动时会重新检查。");
        if (Selected is not { } selected || Current is not { } info) return null;
        var chinese = info.BaseLanguage == "zh" && selected.Target.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var source = selected.Source != "auto" ? Text("手动选择") + " · " + Label(selected.Source)
            : info.Source != "auto" ? "AUTO · " + Label(info.Source)
            : chinese ? "AUTO" : "AUTO · " + Text("按文本识别");
        var summary = source + " → " + Label(selected.Target);
        if (chinese) summary += " · " + Text("检测到中文原文");
        if (!string.IsNullOrWhiteSpace(info.TargetName))
            summary += " · " + Text("检测到自带目标语言，将逐项核对");
        return summary;
    }

    internal Task SelectAsync(Selection? selection)
    {
        if (Selected == selection) return _task;
        _pending?.Cancel();
        _pending = null;
        Selected = selection;
        Failed = false;
        Current = null;
        _task = Task.CompletedTask;
        if (selection is null) return _task;
        if (_checked.TryGetValue(selection.Id, out var cached) && cached.Key == selection)
        {
            Current = cached.Value;
            return _task;
        }
        _pending = new CancellationTokenSource();
        return _task = CheckAsync(selection, _pending);
    }

    private async Task CheckAsync(Selection selection, CancellationTokenSource pending)
    {
        try
        {
            // Keyboard navigation can select several large games in one burst.
            // Let it settle, and never have two archive readers active at once.
            await Task.Delay(175, pending.Token);
            await _reader.WaitAsync(pending.Token);
            RenPyAutoLanguageInfo? result;
            try { result = await Task.Run(() => _inspect(selection, pending.Token), pending.Token); }
            finally { _reader.Release(); }
            if (_pending != pending || pending.IsCancellationRequested) return;
            Current = result;
            _checked[selection.Id] = (selection, result);
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (Exception)
        {
            // A missing executable or unreadable archive must not prevent
            // switching projects. The launch preflight owns detailed errors.
            if (_pending == pending) Failed = true;
        }
        finally
        {
            if (_pending == pending) _pending = null;
            pending.Dispose();
        }
    }
}
