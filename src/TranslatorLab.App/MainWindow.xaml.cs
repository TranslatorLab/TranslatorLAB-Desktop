using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;

namespace TranslatorLab.App;

public partial class MainWindow : Window
{
    private enum RuntimeUiState
    {
        Idle,
        Starting,
        Running,
        Stopping,
        Closing,
    }

    private readonly AppSettingsStore _settingsStore = new();
    
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherQueue _uiDispatcherQueue;
    private readonly bool _previewMode;
    private readonly SemaphoreSlim _runtimeGate = new(1, 1);
    private readonly Queue<string> _debugLines = new();
    private readonly Queue<string> _statusHistoryLines = new();
    private TranslationRuntime? _runtime;
    private CancellationTokenSource? _startupCancellation;
    private Task<TranslationRuntime>? _startupTask;
    private Task<string>? _stopTask;
    private Action<string>? _runtimeStatusSubscription;
    private Action<string>? _runtimeDebugSubscription;
    private Action<TranslationRuntime>? _runtimeExitSubscription;
    private string? _lastStatusPhaseKey;
    private string? _runningLanguageSummary;
    private long _lifecycleGeneration;
    private RuntimeUiState _uiState;
    private bool _closingRequested;
    private bool _allowClose;
    
    private bool _ready;
    private bool _componentsReady;
    private bool _windowClosed;
    
    private bool _filePickerOpen;
    private bool _windowBoundsLoaded;
    private XamlRoot? _layoutXamlRoot;
    private double _lastWindowScale;
    private Windows.Graphics.RectInt32 _lastWindowWorkArea;
    
    

    public MainWindow(bool previewMode = false)
    {
        _previewMode = previewMode;
        InitializeComponent();
        InitializeTranslationLanguages();
        _componentsReady = true;
        _uiDispatcherQueue = DispatcherQueue;
        Title = "TranslatorLAB";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Logo.ico");
        if (System.IO.File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        RootGrid.ActualThemeChanged += WorkspaceThemeChanged;
        UpdateCaptionTheme();
        ApplyWindowBounds(initialPlacement: true);
        RootGrid.Loaded += RootGridLoaded;
        if (!_previewMode) RootGrid.Loaded += UpdateLoaded;
        RootGrid.Loaded += (_,_) => InspectHyModel();
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveTimer.Tick += SaveTimerTick;
        InitializeActivityWorkspace();

        if (_previewMode)
        {
            InitializePreview();
            SessionHintTextBlock.Text = UiText("预览模式 · 不连接游戏或翻译服务");
            ToolTipService.SetToolTip(SessionHintTextBlock, SessionHintTextBlock.Text);
        }
        else
        {
            var initialSettings = _settingsStore.Load();
            LoadSettings(initialSettings);

            SettingsPathTextBlock.Text = "固定配置：" + _settingsStore.SettingsPath;
        }

        InitializeProjects();
        if (_previewMode) SeedPreviewActivity();
        _ready = true;

        UpdateShellSummary();
        AppWindow.Closing += WindowClosing;
        Closed += (_, _) =>
        {
            _windowClosed = true;
            _usageStop?.Cancel();
            _inspectHy?.Cancel();
            CancelDlss5CapabilityCheck();
            DetachChapterOverlay();
            DisposeDlss5Notifications();
            DisposeDlss5Hotkey();

            _ = ShutdownActivityAsync();
            _saveTimer.Stop();
            _saveTimer.Tick -= SaveTimerTick;
            DetachWindowLayoutEvents();
            AppWindow.Closing -= WindowClosing;
            RootGrid.ActualThemeChanged -= WorkspaceThemeChanged;
        };
        InitializeDlss5Support();
    }

    private void RootGridLoaded(object sender, RoutedEventArgs eventArgs)
    {
        var xamlRoot = RootGrid.XamlRoot;
        if (!ReferenceEquals(_layoutXamlRoot, xamlRoot))
        {
            if (_layoutXamlRoot is not null)
            {
                _layoutXamlRoot.Changed -= WindowXamlRootChanged;
            }

            _layoutXamlRoot = xamlRoot;
            if (_layoutXamlRoot is not null)
            {
                _layoutXamlRoot.Changed += WindowXamlRootChanged;
            }
        }

        ApplyWindowBounds(initialPlacement: !_windowBoundsLoaded);
        _windowBoundsLoaded = true;
    }

    private void WorkspaceThemeChanged(FrameworkElement sender, object eventArgs) => UpdateCaptionTheme();

    private void UpdateCaptionTheme()
    {
        var dark = RootGrid.ActualTheme == ElementTheme.Dark;
        var highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        var themeKey = highContrast ? "HighContrast" : dark ? "Dark" : "Light";
        var palette = Application.Current.Resources.ThemeDictionaries[themeKey] as ResourceDictionary;
        Windows.UI.Color PaletteColor(string key, Windows.UI.Color fallback) =>
            palette is not null && palette.TryGetValue(key, out var value) && value is Microsoft.UI.Xaml.Media.SolidColorBrush brush
                ? brush.Color : fallback;

        var foreground = PaletteColor("WorkspaceText", dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black);
        var background = (AppTitleBar.Background as Microsoft.UI.Xaml.Media.SolidColorBrush)?.Color
            ?? PaletteColor("SidebarBackground", dark
                ? Windows.UI.Color.FromArgb(255, 33, 33, 33) : Windows.UI.Color.FromArgb(255, 245, 245, 245));
        var interactionForeground = highContrast ? PaletteColor("WorkspaceOnPrimary", foreground) : foreground;
        var hoverBackground = PaletteColor(highContrast ? "WorkspacePrimary" : "WorkspaceStroke", background);
        var pressedBackground = highContrast ? hoverBackground : PaletteColor("ComposerBackground", background);
        var titleBar = AppWindow.TitleBar;
        // Use the same opaque surface across the menu, drag region and native caption inset.
        titleBar.BackgroundColor = background;
        titleBar.InactiveBackgroundColor = background;
        titleBar.ForegroundColor = foreground;
        titleBar.InactiveForegroundColor = PaletteColor("WorkspaceMuted", foreground);
        titleBar.ButtonBackgroundColor = background;
        titleBar.ButtonInactiveBackgroundColor = background;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = PaletteColor("WorkspaceMuted", foreground);
        titleBar.ButtonHoverForegroundColor = interactionForeground;
        titleBar.ButtonHoverBackgroundColor = hoverBackground;
        titleBar.ButtonPressedForegroundColor = interactionForeground;
        titleBar.ButtonPressedBackgroundColor = pressedBackground;
    }

    private void WindowXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs eventArgs) =>
        ApplyWindowBounds(initialPlacement: false);

    private void ApplyWindowBounds(bool initialPlacement)
    {
        if (_windowClosed || _closingRequested)
        {
            return;
        }

        var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
        if (!double.IsFinite(scale) || scale <= 0)
        {
            scale = 1.0;
        }

        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        if (workArea.Width <= 0 || workArea.Height <= 0
            || (!initialPlacement
                && Math.Abs(_lastWindowScale - scale) < 0.001
                && _lastWindowWorkArea.Equals(workArea)))
        {
            return;
        }

        // Store the observed geometry before resizing: XamlRoot.Changed can be
        // raised again by this layout operation, but identical geometry is a no-op.
        _lastWindowScale = scale;
        _lastWindowWorkArea = workArea;
        var minimumWidth = Math.Min(workArea.Width, (int)Math.Ceiling(720 * scale));
        var minimumHeight = Math.Min(workArea.Height, (int)Math.Ceiling(640 * scale));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = minimumWidth;
            presenter.PreferredMinimumHeight = minimumHeight;
            if (!initialPlacement && presenter.State != OverlappedPresenterState.Restored)
            {
                return;
            }
        }

        var width = initialPlacement
            ? Math.Min(workArea.Width, (int)Math.Ceiling(1280 * scale))
            : Math.Clamp(AppWindow.Size.Width, minimumWidth, workArea.Width);
        var height = initialPlacement
            ? Math.Min(workArea.Height, (int)Math.Ceiling(860 * scale))
            : Math.Clamp(AppWindow.Size.Height, minimumHeight, workArea.Height);
        var x = initialPlacement
            ? workArea.X + (workArea.Width - width) / 2
            : Math.Clamp(AppWindow.Position.X, workArea.X, workArea.X + workArea.Width - width);
        var y = initialPlacement
            ? workArea.Y + (workArea.Height - height) / 2
            : Math.Clamp(AppWindow.Position.Y, workArea.Y, workArea.Y + workArea.Height - height);
        if (AppWindow.Size.Width != width || AppWindow.Size.Height != height
            || AppWindow.Position.X != x || AppWindow.Position.Y != y)
        {
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, width, height));
        }
    }

    private void DetachWindowLayoutEvents()
    {
        RootGrid.Loaded -= RootGridLoaded;
        if (_layoutXamlRoot is not null)
        {
            _layoutXamlRoot.Changed -= WindowXamlRootChanged;
            _layoutXamlRoot = null;
        }
    }

    private void LoadSettings(AppSettings settings)
    {
        _languageConfirmed=settings.UiLanguageConfirmed;
        CheckUpdatesOnStartup.IsChecked=settings.AutoCheckUpdates;
        SequentialTranslationCheckBox.IsChecked = settings.SequentialTranslation;
        InitializeLocalization(settings.UiLanguage);
        SelectByTag(AppearanceComboBox, settings.Appearance, "dark");
        RootGrid.RequestedTheme = settings.Appearance switch
        {
            "light" => ElementTheme.Light, "system" => ElementTheme.Default, _ => ElementTheme.Dark,
        };
        GamePathTextBox.Text = settings.GameExecutable;
        SelectByTag(OfflineDeviceComboBox, settings.OfflineTranslationDevice, "auto");
        _dlss5Preference = false; // Applied from the selected project after loading the list.
        _dlss5HardwareAccelerationPreference = settings.UseDlss5HardwareAcceleration;
        InitializeDlss5Hotkey(settings.Dlss5ToggleHotkey, ToggleDlss5DisplayRequested);
        SelectProjectLanguage(SourceLanguageComboBox, settings.SourceLanguage, "en");
        SelectProjectLanguage(TargetLanguageComboBox, settings.TargetLanguage, "zh-CN");
        UpdateTranslationEngineUi();
        RefreshLocalizedUi();
    }

    private AppSettings ReadSettings() => new()
    {
        Appearance = SelectedTag(AppearanceComboBox, "dark"),
        UiLanguage = _uiLanguagePreference,
        UiLanguageConfirmed = _languageConfirmed,
        AutoCheckUpdates = CheckUpdatesOnStartup.IsChecked==true,
        SequentialTranslation = SequentialTranslationCheckBox.IsChecked == true,
        ResolvedUiLanguage = _effectiveUiLanguage,
        GameExecutable = GamePathTextBox.Text.Trim(),
        SourceLanguage = SelectedTag(SourceLanguageComboBox, "en"),
        TargetLanguage = SelectedTag(TargetLanguageComboBox, "zh-CN"),
        OfflineTranslationDevice = SelectedTag(OfflineDeviceComboBox, "auto"),
        EnableDlss5 = _selectedProject?.EnableDlss5 == true,
        UseDlss5HardwareAcceleration = _dlss5HardwareAccelerationPreference,
        Dlss5ToggleHotkey = GetDlss5HotkeySetting(),
    };

    

    

    

    

    private void SettingsChanged(object sender, object eventArgs)
    {
        if (!_ready || _applyingProjectSelection || _localizationApplying) return;
        if (ReferenceEquals(sender, SourceLanguageComboBox) || ReferenceEquals(sender, TargetLanguageComboBox))
            CheckProjectLanguage();
        UpdateTranslationEngineUi();
        UpdateShellSummary();
        if (_previewMode || _closingRequested) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveTimerTick(object? sender, object eventArgs)
    {
        _saveTimer.Stop();
        SaveSettings();
    }

    private void SaveSettings()
    {
        if (_previewMode) return;
        CommitSelectedProjectSettings();
        try { _settingsStore.Save(ReadSettings()); }
        catch (Exception exception) { UpdateStatus("保存配置失败：" + exception.Message); }
    }

    

    

    

    

    

    

    

    private void UpdateTranslationEngineUi()
    {
        var editable = _uiState == RuntimeUiState.Idle && !_closingRequested && _setupCancellation is null;
        OfflineDeviceComboBox.IsEnabled = editable;
        RenderHyStatus();
        RefreshDlss5Ui();
    }

    

    private async void BrowseClicked(object sender, RoutedEventArgs eventArgs)
    {
        if (_previewMode)
        {
            UpdateStatus("界面预览：请运行正式程序 TranslatorLab.App.exe 添加真实游戏项目。");
            return;
        }

        if (_windowClosed || _closingRequested || _filePickerOpen)
        {
            return;
        }

        if (_projectStoreBlocked || _gameProjectStore is null)
        {
            ShowProjectStoreError("项目文件尚未成功载入，修复后重新打开翻译器即可添加游戏。");
            return;
        }

        _filePickerOpen = true;
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
                ViewMode = PickerViewMode.List,
                CommitButtonText = UiText("添加游戏项目"),
            };
            picker.FileTypeFilter.Add(".exe");
            picker.FileTypeFilter.Add(".html");
            picker.FileTypeFilter.Add(".htm");
            var file = await picker.PickSingleFileAsync();
            if (file is not null
                && !_windowClosed
                && !_closingRequested)
            {
                await AddProjectFromPathAsync(file.Path, checkVersion: !WebGameFiles.IsPage(file.Path));
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelling the picker leaves the existing project selection intact.
        }
        catch (Exception exception)
        {
            if (!_windowClosed && !_closingRequested)
            {
                ShowProjectStoreError("选择游戏失败：" + exception.Message);
            }
        }
        finally
        {
            _filePickerOpen = false;
        }
    }

    private void DetectClicked(object sender, RoutedEventArgs eventArgs) => DetectGame();

    private bool DetectGame()=>DetectGame(out _);

    private bool DetectGame(out CaptionRoute? captions)
    {
        captions=null;
        if (_previewMode)
        {
            UpdateStatus("界面预览：示例引擎信息不代表已检测真实游戏。");
            return false;
        }

        try
        {
            var game = GameDetector.Detect(GamePathTextBox.Text);
            if (_selectedProject is { } project &&
                string.Equals(project.ExecutablePath, game.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                _projectEngines[project.Id] = ProjectEngineClassifier.FromKind(game.Engine);
                RefreshProjectList();
            }
            var engine = game.Engine switch
            {
                GameEngineKind.RenPy => "Ren'Py",
                GameEngineKind.UnityMono => "Unity Mono",
                GameEngineKind.UnityIl2Cpp => "Unity IL2CPP",
                GameEngineKind.RpgMakerMv => "RPG Maker MV",
                GameEngineKind.RpgMakerMz => "RPG Maker MZ",
                GameEngineKind.Godot => "Godot",
                _ => "未知引擎",
            };
            DetectionTextBlock.Text = UiText($"已识别 {engine} {game.Version}；数据目录：{game.DataDirectory}");
            _projectEngineLabel = engine;
            RenderProjectLanguage();
            UpdateShellSummary();
            return true;
        }
        catch (Exception exception)
        {
            _ = _projectLanguages.SelectAsync(null);
            if(exception is InvalidOperationException && CaptionRoute.Find(GamePathTextBox.Text) is {} source)
            {
                captions=source;
                DetectionTextBlock.Text=UiText("没有匹配的文字桥。可自行打开游戏，再选择游戏窗口使用区域字幕。");
                _projectEngineLabel = source.Label + " · OCR";
                RenderProjectLanguage();
                UpdateStatus(DetectionTextBlock.Text);
                return false;
            }
            DetectionTextBlock.Text = UiText(exception.Message);
            _projectEngineLabel = UiText("尚未识别");
            RenderProjectLanguage();
            UpdateStatus("无法识别游戏：" + exception.Message);
            return false;
        }
    }

    private void BindForegroundRuntime(TranslationRuntime attachedRuntime,long generation)
    {
        Action<string> statusSubscription = status =>
            RuntimeStatusChanged(attachedRuntime, generation, status);
        Action<string> debugSubscription = message =>
            RuntimeDebugMessage(attachedRuntime, generation, message);
        Action<TranslationRuntime> exitSubscription = source =>
            RuntimeGameExited(source, generation);
        attachedRuntime.StatusChanged += statusSubscription;
        attachedRuntime.DebugMessage += debugSubscription;
        attachedRuntime.GameExited += exitSubscription;
        _runtimeStatusSubscription = statusSubscription;
        _runtimeDebugSubscription = debugSubscription;
        _runtimeExitSubscription = exitSubscription;
        _runtime = attachedRuntime;
        attachedRuntime.SetSequentialTranslation(SequentialTranslationCheckBox.IsChecked == true);
        _uiState = RuntimeUiState.Running;
        AttachChapterOverlay(attachedRuntime);
        AttachDlss5Notifications(attachedRuntime, generation);
        _ = ReadAttachedTitleAsync(attachedRuntime, generation);
    }

    private async Task StartSessionAsync(bool offline, TranslatorLab.Adapters.ITextAdapter? adapter=null)
    {
        if (_previewMode)
        {
            UpdateStatus("界面预览：开始按钮仅供展示，不会启动游戏或调用翻译服务。");
            return;
        }

        CancellationTokenSource? startupCancellation = null;
        Task<TranslationRuntime>? startupTask = null;
        long generation = 0;
        await _runtimeGate.WaitAsync();
        try
        {
            // An offline export owns a separate cache instance. Finish that
            // snapshot before starting another writer for the same project.
            if (_exportingLanguagePack && _selectedProject?.Id == _languagePackExportProjectId)
            {
                UpdateStatus(UiText("该游戏正在导出语言包，请等待导出完成后再开始翻译。"));
                return;
            }
            if (_retryProjectId != null && _retryProjectId == _selectedProject?.Id || AllOfflineActive && (offline || adapter != null || _queuedProject?.Id == _selectedProject?.Id) || _removingProject || _uiState != RuntimeUiState.Idle
                || _setupCancellation is not null
                || _runtime is not null
                || _startupTask is not null
                || _stopTask is not null
                || _selectedProject is null)
            {
                return;
            }
            if(!DetectGame(out var captions))
            {
                if(!offline && adapter==null && captions!=null)
                {
                    var projectId=_selectedProject.Id;
                    // The modal caption session must run outside the runtime gate.
                    DispatcherQueue.TryEnqueue(async ()=>
                    {
                        if(_selectedProject?.Id==projectId && CanUpdate)
                            await RunScreenTextAsync(captions);
                    });
                }
                return;
            }

            generation = ++_lifecycleGeneration;
            _startingOffline = offline;
            _uiState = RuntimeUiState.Starting;

            ClearPendingRuntimeUi();
            _runningProjectId = _selectedProject.Id;
            _runningProjectName = _selectedProject.Title;
            ResetTranslationProgress();
            _runningLanguageSummary = SelectedLabel(SourceLanguageComboBox, "英语")
                + " → " + SelectedLabel(TargetLanguageComboBox, "简体中文");
            CommitSelectedProjectSettings();
            _saveTimer.Stop();

            var settings = ReadSettings();

            _settingsStore.Save(settings);
            // Never start another full VRAM pool alongside an existing game.
            // This affects only the second session, after preferences were saved.
            if (Volatile.Read(ref _queueAcceleratorOwners) != 0) settings.OfflineTranslationDevice = "cpu";
            settings.SessionAdapter=adapter;
            _statusHistoryLines.Clear();
            _lastStatusPhaseKey = null;
            StatusHistoryTextBox.Text = "尚无请求记录。";
            _debugLines.Clear();
            DebugTextBox.Text = offline ? UiText("正在扫描全项目文本；已有译文优先载入，不启动游戏。") : "正在快速扫描游戏目录、封包与程序集；扫描完成即启动游戏，剩余译文在游玩时后台继续…";
            SetRunningState(true, offline ? UiText("正在扫描全项目文本；已有译文优先载入，不启动游戏。") : "正在快速扫描目录与封包；完成后立即启动游戏，不等待全量翻译…");
            StopButton.Content = UiText("取消启动");

            startupCancellation = new CancellationTokenSource();
            var progress = new StartupUiProgress(this, generation);
            async Task<TranslationRuntime> StartWithModelAsync(CancellationToken token)
            {
                if(adapter==null)await PrepareHyModelAsync(progress.Report,token,HyModels.Read(HyRoot));
                token.ThrowIfCancellationRequested();
                return await (offline
                    ? TranslationRuntime.StartOfflineAsync(settings, progress, token)
                    : TranslationRuntime.StartAsync(settings, progress, token));
            }
            startupTask = StartWithModelAsync(startupCancellation.Token);
            _startupCancellation = startupCancellation;
            _startupTask = startupTask;
        }
        catch (Exception exception)
        {
            startupCancellation?.Dispose();
            _startingOffline = false;
            _uiState = RuntimeUiState.Idle;

            _lifecycleGeneration++;
            SetRunningState(false, "启动失败：" + exception.Message);
            ClearRunningProject();
            StopButton.Content = UiText("停止");
        }
        finally
        {
            _runtimeGate.Release();
        }

        if (startupTask is null || startupCancellation is null)
        {
            return;
        }

        TranslationRuntime? candidateRuntime = null;
        string? failureStatus = null;
        try
        {
            candidateRuntime = await startupTask;
        }
        catch (OperationCanceledException) when (startupCancellation.IsCancellationRequested)
        {
            failureStatus = "启动准备已取消；已经运行的游戏不会因此被强制关闭。";
        }
        catch (Exception exception)
        {
            failureStatus = "启动失败：" + exception.Message;
        }

        var ownsStartup = false;
        var attached = false;
        var terminalGameExited = false;
        await _runtimeGate.WaitAsync();
        try
        {
            ownsStartup = ReferenceEquals(_startupTask, startupTask)
                           && _uiState == RuntimeUiState.Starting
                           && _lifecycleGeneration == generation;
            if (ownsStartup)
            {
                _startupTask = null;
                _startupCancellation = null;
                _startingOffline = false;
                if (candidateRuntime is not null
                    && failureStatus is null
                    && !startupCancellation.IsCancellationRequested)
                {
                    var attachedRuntime = candidateRuntime;
                    BindForegroundRuntime(attachedRuntime,generation);

                    candidateRuntime = null;
                    attached = true;
                    terminalGameExited = attachedRuntime.HasTerminalGameExited;
                    if (!terminalGameExited)
                    {
                        attachedRuntime.TryStartBackgroundWork();
                    }
                }
                else
                {
                    _uiState = RuntimeUiState.Idle;

                    _lifecycleGeneration++;
                }
            }
        }
        finally
        {
            _runtimeGate.Release();
        }

        // StopRuntimeAsync takes ownership of a startup task after clearing it.
        // In that case it also owns and disposes any runtime returned by the task.
        if (!ownsStartup)
        {
            return;
        }

        startupCancellation.Dispose();
        if (candidateRuntime is not null)
        {
            try
            {
                await candidateRuntime.DisposeAsync();
            }
            catch (Exception exception)
            {
                failureStatus = (failureStatus ?? "启动已取消。")
                                + " 清理失败："
                                + exception.Message;
            }
        }

        if (!attached)
        {
            SetProjectIndicator(_runningProjectId, failureStatus?.Contains("失败", StringComparison.Ordinal) == true ? ProjectIndicatorState.Failed : ProjectIndicatorState.Stopped);
            SetRunningState(false, failureStatus ?? "启动已取消。");
            ClearRunningProject();
            StopButton.Content = UiText("停止");
            return;
        }

        var runtime = _runtime!;
        if (_selectedProject is { } current && current.Id == _runningProjectId)
            _ = OpenSelectedProjectActivityAsync(current, _projectSelectionGeneration);
        _debugLines.Enqueue("调试日志：" + runtime.DebugLogPath);
        _debugLines.Enqueue("逐句时间线：" + runtime.TimelinePath);
        DebugTextBox.Text = string.Join(Environment.NewLine, _debugLines);
        StopButton.Content = UiText("停止翻译");
        ToolTipService.SetToolTip(StopButton, UiText("停止翻译，游戏继续运行"));
        UpdateStatus(runtime.SessionMode == TranslationSessionMode.OfflineOnly
            ? UiText("离线翻译已开始；全项目持续预翻，可随时启动游戏，当前文本会优先处理。")
            : runtime.AttachedToExistingGame
            ? "已重新连接现有游戏；已有译文立即使用，剩余目录与新缺口继续后台翻译并热载。"
            : "游戏与文字桥已启动；已有译文立即使用，未译内容先显示原文，后台译好后会安全热载到当前画面。");

        if (terminalGameExited)
        {
            RuntimeGameExited(runtime, generation);
        }
    }

    private async void StopClicked(object sender, RoutedEventArgs eventArgs)
    {
        if (_previewMode)
        {
            UpdateStatus("界面预览：当前没有真实翻译会话。");
            return;
        }

        if (_webStop != null)
        {
            _webStop.Cancel();
            return;
        }
        if (_chapterRetryTask is { } retry && (_retryRuntime == null || _retryRuntime == _runtime))
        {
            _chapterRetryCancellation?.Cancel();
            if (_runtime == null && !AllOfflineActive && _startupTask == null)
            {
                await retry;
                return;
            }
        }
        if (AllOfflineActive && _runtime == null && _startupTask == null)
        {
            await StopAllOfflineAsync();
            return;
        }
        // Cancel the online queue before releasing a shared foreground lease.
        var queueStop = _queueOnline != null && _runtime != null && _queuedSession?.Runtime == _runtime
            ? StopAllOfflineAsync() : Task.CompletedTask;
        await StopRuntimeAsync(
            "后台翻译与文字桥已停止；已经运行的游戏不会被强制关闭，已载入译文仍可继续使用。");
        await queueStop;
    }

    private void RuntimeStatusChanged(
        TranslationRuntime source,
        long generation,
        string status) => QueueRuntimeUiMessage(source, generation, status, debug: false);

    private void RuntimeDebugMessage(
        TranslationRuntime source,
        long generation,
        string message) => QueueRuntimeUiMessage(source, generation, message, debug: true);

    private void RuntimeGameExited(
        TranslationRuntime runtime,
        long generation) => TryQueueUi(async () =>
    {
        if (!ReferenceEquals(_runtime, runtime)
            || _lifecycleGeneration != generation)
        {
            return;
        }

        if (_queuedSession?.Runtime == runtime && runtime.SessionMode == TranslationSessionMode.OfflineOnly
            && !runtime.HasTerminalGameExited)
        {
            ReturnForegroundToQueue(runtime);
            return;
        }
        if (runtime.SessionMode == TranslationSessionMode.OfflineOnly && !runtime.HasTerminalGameExited)
        {
            if (_liveAttachmentTask != null) return; // The attach continuation releases this lease.
        }

        await StopRuntimeAsync("游戏已退出，翻译会话已结束。");
    }, DispatcherQueuePriority.High);

    private async Task StopRuntimeAsync(string finalStatus)
    {
        Task<string> stopTask;
        await _runtimeGate.WaitAsync();
        try
        {
            if (_stopTask is null)
            {
                _uiState = _closingRequested
                    ? RuntimeUiState.Closing
                    : RuntimeUiState.Stopping;
                _dlss5ToastWindow?.Hide();
                UpdateDlss5HotkeyActivation(false, 0);

                ClearPendingRuntimeUi();
                CompleteActivityReveals();
                SetStoppingState(_closingRequested
                    ? "正在安全保存最后一批译文并关闭翻译器…"
                    : "正在停止后台翻译并安全保存最后一批译文；游戏会继续运行…");
                _stopTask = StopRuntimeCoreAsync(finalStatus);
            }

            stopTask = _stopTask;
        }
        finally
        {
            _runtimeGate.Release();
        }

        var resolvedStatus = await stopTask;
        await _runtimeGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_stopTask, stopTask))
            {
                return;
            }

            _stopTask = null;
            if (_closingRequested)
            {
                _uiState = RuntimeUiState.Closing;
                SetStoppingState(resolvedStatus);
            }
            else
            {
                _uiState = RuntimeUiState.Idle;
                StopButton.Content = UiText("停止");
                SetRunningState(false, resolvedStatus);
            }
            // Idle is explicitly stopped in the renderer; keep the owner until
            // its final activity row is appended, even when browsing another game.
            SetProjectIndicator(_runningProjectId, resolvedStatus.Contains("失败", StringComparison.Ordinal) ? ProjectIndicatorState.Failed : ProjectIndicatorState.Stopped);
            ClearRunningProject();
        }
        finally
        {
            _runtimeGate.Release();
        }
    }

    private async Task<string> StopRuntimeCoreAsync(string finalStatus)
    {
        TranslationRuntime? runtime;
        Task<TranslationRuntime>? startupTask;
        CancellationTokenSource? startupCancellation;
        CancellationTokenSource? liveCancellation;
        Task? liveTask;
        Action<string>? statusSubscription;
        Action<string>? debugSubscription;
        Action<TranslationRuntime>? exitSubscription;
        await _runtimeGate.WaitAsync();
        try
        {
            runtime = _runtime;
            if (_queuedSession is { } shared && shared.Runtime == runtime)
            {
                shared.OwnerStopping = true;
                _manuallyPaused = false;
            }
            if (runtime is not null) RememberTranslationProgress(runtime);
            DetachChapterOverlay();
            DetachDlss5Notifications(runtime);
            _runtime = null;
            startupTask = _startupTask;
            _startupTask = null;
            startupCancellation = _startupCancellation;
            _startupCancellation = null;
            _startingOffline = false;
            liveCancellation = _liveAttachmentCancellation;
            liveTask = _liveAttachmentTask;
            _liveAttachmentCancellation = null;
            _liveAttachmentTask = null;
            statusSubscription = _runtimeStatusSubscription;
            debugSubscription = _runtimeDebugSubscription;
            exitSubscription = _runtimeExitSubscription;
            _runtimeStatusSubscription = null;
            _runtimeDebugSubscription = null;
            _runtimeExitSubscription = null;
            _lifecycleGeneration++;
        }
        finally
        {
            _runtimeGate.Release();
        }

        if (runtime is not null)
        {
            if (statusSubscription is not null)
            {
                runtime.StatusChanged -= statusSubscription;
            }

            if (debugSubscription is not null)
            {
                runtime.DebugMessage -= debugSubscription;
            }

            if (exitSubscription is not null)
            {
                runtime.GameExited -= exitSubscription;
            }
        }

        // Cancellation callbacks and the synchronous prefix of disposal can do
        // substantial work. Await all of it without doing that work on XAML's thread.
        if (startupCancellation is not null) await Task.Run(() => startupCancellation.Cancel());
        if (liveCancellation is not null) await Task.Run(() => liveCancellation.Cancel());
        try
        {
            if (liveTask is not null) await liveTask;
        }
        catch (OperationCanceledException) when (liveCancellation?.IsCancellationRequested == true) { }
        catch (Exception exception) { finalStatus += UiText(" 游戏连接结束信息：{0}", exception.Message); }
        finally { liveCancellation?.Dispose(); }
        TranslationRuntime? startupRuntime = null;
        try
        {
            if (startupTask is not null)
            {
                startupRuntime = await startupTask;
            }
        }
        catch (OperationCanceledException) when (startupCancellation?.IsCancellationRequested == true)
        {
        }
        catch (Exception exception)
        {
            finalStatus += " 启动清理信息：" + exception.Message;
        }
        finally
        {
            startupCancellation?.Dispose();
        }

        if (startupRuntime is not null)
        {
            try
            {
                await Task.Run(async () => await startupRuntime.DisposeAsync());
            }
            catch (Exception exception)
            {
                finalStatus += " 启动会话清理失败：" + exception.Message;
            }
        }

        if (runtime is not null)
        {
            try
            {
                await Task.Run(async () => await runtime.DisposeAsync());
            }
            catch (Exception exception)
            {
                finalStatus += " 翻译会话清理失败：" + exception.Message;
            }
            finally
            {
                RememberTranslationProgress(runtime);
            }
        }

        return finalStatus;
    }

    private async void WindowClosing(AppWindow sender, AppWindowClosingEventArgs eventArgs)
    {
        if (_allowClose || _previewMode)
        {
            _allowClose = true;
            _saveTimer.Stop();
            DetachWindowLayoutEvents();
            return;
        }

        eventArgs.Cancel = true;
        if (_removingProject) return;
        if (_closingRequested)
        {
            return;
        }

        _closingRequested = true;
        _chapterRetryCancellation?.Cancel();
        CancelDlss5CapabilityCheck();

        _setupCancellation?.Cancel();
        DetachWindowLayoutEvents();
        _uiState = RuntimeUiState.Closing;
        _saveTimer.Stop();
        SaveSettings();
        try
        {
            if (_webTask is { } webTask) await webTask;
            if (_chapterRetryTask is { } retryTask) await retryTask;
            if (AllOfflineActive) await StopAllOfflineAsync();
            if (_dlss5InstallTask is { } install) await install;
            await CancelLanguagePackageExportAsync();
            await StopRuntimeAsync("翻译器已安全关闭；已经运行的游戏不会被强制关闭。");
            await ShutdownActivityAsync();

        }
        finally
        {
            _allowClose = true;
            Close();
        }
    }

    private void SetRunningState(bool running, string status)
    {
        LaunchButton.IsEnabled = !running;
        StopButton.IsEnabled = running;
        BrowseButton.IsEnabled = DetectButton.IsEnabled = GamePathTextBox.IsEnabled = !running;
        SourceLanguageComboBox.IsEnabled = TargetLanguageComboBox.IsEnabled = !running;
        UpdateTranslationEngineUi();
        UpdateStatus(status);
    }

    private void SetStoppingState(string status)
    {
        LaunchButton.IsEnabled = StopButton.IsEnabled = false;
        BrowseButton.IsEnabled = DetectButton.IsEnabled = GamePathTextBox.IsEnabled = false;
        SourceLanguageComboBox.IsEnabled = TargetLanguageComboBox.IsEnabled = false;
        StopButton.Content = UiText("正在停止…");
        UpdateTranslationEngineUi();
        UpdateStatus(status);
    }

    private void UpdateStatus(string status, bool refreshShell = true, bool appendActivity = true)
    {
        StatusTextBlock.Text = status;
        if (refreshShell) UpdateShellSummary();

        var phaseKey = StatusPhaseKey(status);
        if (string.Equals(phaseKey, _lastStatusPhaseKey, StringComparison.Ordinal))
        {
            return;
        }

        _lastStatusPhaseKey = phaseKey;
        if (appendActivity) AppendSessionActivity(status);
        var summary = StatusSummary(status);
        _statusHistoryLines.Enqueue($"[{DateTime.Now:HH:mm:ss}] {summary}");
        while (_statusHistoryLines.Count > TranslationTimeline.DefaultMaximumEntries)
        {
            _statusHistoryLines.Dequeue();
        }

        _diagnosticsDirty = true;
    }

    private void UpdateShellSummary()
    {
        if (!_componentsReady)
        {
            return;
        }

        GameNameTextBlock.Text = _selectedProject?.Title ?? UiText("选择一个游戏项目");
        if (_removalRunningId != _runningProjectId) RefreshRemovalButtons();
        LanguageSummaryTextBlock.Text = _runningLanguageSummary ?? (SelectedLabel(SourceLanguageComboBox, "英语")
                                        + " → "
                                        + SelectedLabel(TargetLanguageComboBox, "简体中文"));
        TranslationModeSummaryTextBlock.Text = VisibleOnline?.Label ?? UiText("HY-MT3 · 本地翻译");
        var state = UiText(_uiState switch
        {
            RuntimeUiState.Running when _liveAttachmentTask is not null => "正在连接游戏",
            RuntimeUiState.Running when _runtime?.SessionMode == TranslationSessionMode.OfflineOnly
                && !_runtime.OfflineTranslationEnabled => "离线已暂停",
            RuntimeUiState.Running when _runtime?.SessionMode == TranslationSessionMode.OfflineOnly => "离线翻译中",
            RuntimeUiState.Starting => "正在准备",
            RuntimeUiState.Running when _runtime?.WaitingForBridge == true => "等待游戏连接",
            RuntimeUiState.Running when _runtime?.NativeLanguagePaused == true => "等待文字桥更新",
            RuntimeUiState.Running => "翻译进行中",
            RuntimeUiState.Stopping => "正在停止",
            RuntimeUiState.Closing => "正在安全关闭",
            _ => "准备翻译",
        });
        SessionStateTextBlock.Text = _previewMode
            ? UiText("界面预览 · 示例记录")
            : _uiState == RuntimeUiState.Idle && _runtime == null && AllOfflineActive && _queuedProject != null
                ? QueueStatus
            : _runningProjectName is not null
                ? state + " · " + _runningProjectName
                : _selectedProject is not null ? state + " · " + _selectedProject.Title : UiText("先添加一个游戏项目");
        LaunchButton.IsEnabled = _selectedProject is not null && !_closingRequested && _setupCancellation is null
            && (_uiState == RuntimeUiState.Idle || _uiState == RuntimeUiState.Running
                && _runtime?.SessionMode == TranslationSessionMode.OfflineOnly
                && _selectedProject.Id == _runningProjectId && _liveAttachmentTask is null);
        ToolTipService.SetToolTip(LaunchButton, _runningProjectName is null
            ? UiText("开始当前项目翻译") : UiText("当前正在翻译 {0}", _runningProjectName));
        // The progress renderer owns the hint; provider status must not overwrite
        // it on one callback and then be replaced again on the next timer tick.
        ToolTipService.SetToolTip(StopButton, _runningProjectName is null
            ? UiText("停止翻译，游戏继续运行") : UiText("停止 {0} 的翻译，游戏继续运行", _runningProjectName));
        SyncCommandBarSettings();
        UpdateCurrentWorkAndServices();
    }

    private void ClearRunningProject()
    {
        _runningProjectId = null;
        _runningProjectName = null;
        _runningLanguageSummary = null;
        UpdateShellSummary();
    }

    private static string SelectedLabel(ComboBox comboBox, string fallback) =>
        (comboBox.SelectedItem as ComboBoxItem)?.Content as string ?? fallback;

    private bool TryQueueUi(Action action, DispatcherQueuePriority priority = DispatcherQueuePriority.Normal)
    {
        if (_windowClosed || _allowClose)
        {
            return false;
        }

        // Closing can start after a producer schedules a callback. Each runtime
        // callback also checks its own instance and generation after dispatch.
        var queued = _uiDispatcherQueue.TryEnqueue(priority, () =>
        {
            if (!_windowClosed && !_allowClose && !_closingRequested)
            {
                action();
            }
        });
        if (!queued)
        {
            // A shutting-down dispatcher owns no further UI work. Session
            // cleanup is awaited by WindowClosing, never queued behind this.
            System.Diagnostics.Debug.WriteLine("窗口调度队列已关闭，已丢弃过期界面更新。");
        }

        return queued;
    }

    private static void ScrollTextToEnd(TextBox textBox)
    {
        var viewer = FindScrollViewer(textBox);
        viewer?.ChangeView(null, viewer.ScrollableHeight, null, disableAnimation: true);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            var nested = FindScrollViewer(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static string StatusPhaseKey(string status)
    {
        var lines = status.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var header = lines.FirstOrDefault() ?? status;
        var state = lines.FirstOrDefault(line => line.StartsWith("状态：", StringComparison.Ordinal))
                    ?? header;
        if (state.StartsWith("状态：正在等待请求间隔", StringComparison.Ordinal))
        {
            state = "状态：正在等待请求间隔";
        }

        return header + "|" + state;
    }

    private static string StatusSummary(string status)
    {
        var lines = status.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length <= 1)
        {
            return status;
        }

        var state = lines.FirstOrDefault(line => line.StartsWith("状态：", StringComparison.Ordinal));
        return state is null ? lines[0] : lines[0] + "｜" + state;
    }

    private static string SelectedTag(ComboBox comboBox, string fallback) =>
        (comboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private static int SelectedIntTag(ComboBox comboBox, int fallback) =>
        int.TryParse(
            SelectedTag(
                comboBox,
                fallback.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            out var value)
            ? value
            : fallback;

    private static void SelectByTag(ComboBox comboBox, string value, string fallback)
    {
        foreach (ComboBoxItem item in comboBox.Items)
        {
            if (string.Equals(item.Tag as string, value, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }

        foreach (ComboBoxItem item in comboBox.Items)
        {
            if (string.Equals(item.Tag as string, fallback, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }
    }
}
