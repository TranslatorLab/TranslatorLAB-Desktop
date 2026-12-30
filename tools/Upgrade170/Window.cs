using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace TranslatorLab.App;

internal sealed class UpgradeWindow : Form
{
    private const string Target = "1.4.170";
    private static readonly Color Ink = Color.FromArgb(25, 43, 57);
    private static readonly Color Muted = Color.FromArgb(74, 93, 109);
    private static readonly Color Accent = Color.FromArgb(0, 104, 94);
    private static readonly Color Warning = Color.FromArgb(155, 66, 19);

    private readonly FlowLayoutPanel _languages = new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
        Margin = System.Windows.Forms.Padding.Empty
    };
    private int _languageIndex;
    private readonly Label _heading = Caption(19, true);
    private readonly Label _intro = Caption(10, false);
    private readonly Label _folderTitle = Caption(10, true);
    private readonly Label _version = Caption(11, true);
    private readonly Label _instructions = Caption(10, false);
    private readonly Label _status = Caption(10, true);
    private readonly TextBox _folder = Readout(54);
    private readonly TextBox _details = Readout(60);
    private readonly Button _browse = ActionButton(false);
    private readonly Button _secondary = ActionButton(false);
    private readonly Button _primary = ActionButton(true);
    private readonly LinkLabel _backup = new() { AutoSize = true, LinkColor = Accent, VisitedLinkColor = Accent };
    private readonly ProgressBar _progress = new() { Height = 8, Dock = DockStyle.Top, Margin = new Padding(0, 12, 0, 8) };

    private string _root = "", _current = "", _backupPath = "";
    private bool _pending, _complete, _latest, _newer, _scanning, _committing;
    private int _scanId;
    private CancellationTokenSource? _operation;

    internal UpgradeWindow(string? initial)
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10f);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;
        ForeColor = Ink;
        ClientSize = new Size(672, 492);
        MinimumSize = new Size(540, 420);
        MaximizeBox = true;
        AllowDrop = true;

        var canvas = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var page = Stack(new Padding(26, 18, 26, 6));
        foreach (string name in new[] { "简体中文", "繁體中文", "English" })
        {
            int index = _languages.Controls.Count;
            var choice = new Button
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Text = name,
                FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, Padding = new Padding(5, 1, 5, 1),
                Margin = System.Windows.Forms.Padding.Empty, Font = new Font("Microsoft YaHei UI", 9f)
            };
            choice.FlatAppearance.BorderSize = 0;
            choice.FlatAppearance.MouseOverBackColor = Color.FromArgb(224, 239, 237);
            choice.Click += async (_, _) =>
            {
                if (_operation != null || index == _languageIndex) return;
                _languageIndex = index;
                Localize();
                if (!_complete) await InspectAsync(_folder.Text);
                else Finished();
            };
            _languages.Controls.Add(choice);
        }
        var culture = CultureInfo.CurrentUICulture.Name;
        _languageIndex = !culture.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? 2 :
            culture.Contains("Hant", StringComparison.OrdinalIgnoreCase) ||
            culture.Contains("-TW", StringComparison.OrdinalIgnoreCase) ||
            culture.Contains("-HK", StringComparison.OrdinalIgnoreCase) ||
            culture.Contains("-MO", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var brand = Caption(11, true);
        brand.Text = "TranslatorLAB";
        brand.ForeColor = Accent;
        brand.Anchor = AnchorStyles.Left;
        AddRow(page, Pair(brand, _languages));
        _heading.Margin = new Padding(0, 12, 0, 4);
        AddRow(page, _heading);
        _intro.ForeColor = Muted;
        _intro.Margin = new Padding(0, 0, 0, 18);
        AddRow(page, _intro);

        var card = Stack(new Padding(16, 12, 16, 14));
        card.BackColor = Color.FromArgb(241, 246, 247);
        _folderTitle.Margin = new Padding(0, 0, 0, 8);
        AddRow(card, _folderTitle);
        _folder.AccessibleRole = AccessibleRole.Text;
        _folder.Margin = new Padding(0, 0, 10, 0);
        _browse.Anchor = AnchorStyles.Right;
        _folder.BorderStyle = BorderStyle.None;
        _folder.Dock = DockStyle.None;
        var pathBox = new Panel
        {
            BackColor = Color.White, Height = 48, Dock = DockStyle.Top, Margin = _folder.Margin
        };
        pathBox.Controls.Add(_folder);
        AddRow(card, Pair(pathBox, _browse));
        _folder.TextChanged += (_, _) => FitPath();
        pathBox.SizeChanged += (_, _) => FitPath();
        FitPath();
        _version.ForeColor = Accent;
        _version.Margin = new Padding(0, 10, 0, 0);
        AddRow(card, _version);
        AddRow(page, card);

        _instructions.Margin = new Padding(0, 16, 0, 12);
        _instructions.ForeColor = Muted;
        AddRow(page, _instructions);
        AddRow(page, _status);
        AddRow(page, _progress);
        _details.Visible = false;
        _details.Margin = new Padding(0, 0, 0, 6);
        AddRow(page, _details);
        _backup.Visible = false;
        _backup.Margin = new Padding(0, 0, 0, 8);
        AddRow(page, _backup);
        var actions = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 10, 26, 20)
        };
        _secondary.Margin = new Padding(0, 0, 10, 0);
        actions.Controls.Add(_primary);
        actions.Controls.Add(_secondary);

        canvas.Controls.Add(page);
        Controls.Add(canvas);
        Controls.Add(actions);
        Controls.Add(new Panel { BackColor = Accent, Dock = DockStyle.Top, Height = 4 });

        _browse.Click += async (_, _) => await ChooseAsync();
        _primary.Click += async (_, _) => await UpgradeAsync();
        _secondary.Click += (_, _) => { if (_operation == null) Close(); else RequestCancel(); };
        _backup.LinkClicked += (_, _) => OpenFolder(_backupPath);
        DragEnter += (_, e) => e.Effect = _operation == null && DropPath(e) != null
            ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += async (_, e) =>
        {
            if (_operation == null && DropPath(e) is { } path) await InspectAsync(path);
        };
        FormClosing += (_, e) =>
        {
            if (_operation == null) return;
            e.Cancel = true;
            RequestCancel();
        };
        Localize();
        UpdateButtons();
        ResumeLayout(true);
        Shown += async (_, _) =>
        {
            var area = Screen.FromControl(this).WorkingArea;
            if (Height > area.Height || Width > area.Width)
            {
                Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
                CenterToScreen();
            }
            await InspectAsync(initial, suggest: true);
        };
    }

    private void FitPath()
    {
        if (_folder.Parent is not { } box) return;
        int inset = Math.Max(4, _folder.Font.Height / 3);
        int width = Math.Max(1, box.ClientSize.Width - 2 * inset);
        var measured = TextRenderer.MeasureText(_folder.Text, _folder.Font, Size.Empty,
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
        int height = measured > width ? box.ClientSize.Height - 2 : _folder.Font.Height + 2;
        _folder.ScrollBars = measured > width ? ScrollBars.Vertical : ScrollBars.None;
        _folder.SetBounds(inset, (box.ClientSize.Height - height) / 2, width, Math.Max(1, height));
    }

    private static Label Caption(float points, bool bold) => new()
    {
        AutoSize = true, Dock = DockStyle.Top, UseMnemonic = false, Margin = System.Windows.Forms.Padding.Empty,
        Font = new Font("Microsoft YaHei UI", points, bold ? FontStyle.Bold : FontStyle.Regular), ForeColor = Ink
    };

    private static TextBox Readout(int height) => new()
    {
        ReadOnly = true, Multiline = true, WordWrap = true, ScrollBars = ScrollBars.Vertical,
        Height = height, Dock = DockStyle.Top, BackColor = Color.White, ForeColor = Ink,
        BorderStyle = BorderStyle.FixedSingle, Margin = System.Windows.Forms.Padding.Empty
    };

    private static Button ActionButton(bool primary)
    {
        var button = new Button
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(104, 38),
            Padding = new Padding(12, 4, 12, 4), Margin = System.Windows.Forms.Padding.Empty, FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Color.White, ForeColor = primary ? Color.White : Ink,
            UseVisualStyleBackColor = false, Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(167, 185, 194);
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(0, 83, 75) : Color.FromArgb(229, 239, 240);
        return button;
    }

    private static TableLayoutPanel Stack(Padding padding)
    {
        var panel = new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = padding, Margin = System.Windows.Forms.Padding.Empty, Dock = DockStyle.Top
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return panel;
    }

    private static void AddRow(TableLayoutPanel parent, Control item)
    {
        int row = parent.RowCount++;
        parent.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        parent.Controls.Add(item, 0, row);
    }

    private static TableLayoutPanel Pair(Control left, Control right)
    {
        var panel = Stack(System.Windows.Forms.Padding.Empty);
        panel.ColumnCount = 2;
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        AddRow(panel, left);
        panel.Controls.Add(right, 1, 0);
        return panel;
    }

    private string L(string simplified, string traditional, string english) =>
        _languageIndex switch { 0 => simplified, 1 => traditional, _ => english };

    private CultureInfo SelectedCulture => CultureInfo.GetCultureInfo(L("zh-CN", "zh-TW", "en-US"));

    private void Localize()
    {
        CultureInfo.CurrentUICulture = SelectedCulture;
        Text = "TranslatorLAB · " + L("升级助手", "升級助手", "Upgrade assistant");
        _heading.Text = L("升级到 ", "升級至 ", "Upgrade to ") + Target;
        _intro.Text = L("已包含完整升级包，无需再次下载。", "已包含完整升級套件，無需重新下載。",
            "The complete upgrade is included. No additional download is needed.");
        _folderTitle.Text = L("旧版安装目录 · 可拖入文件夹或主程序", "舊版安裝目錄 · 可拖入資料夾或主程式",
            "Current installation · Drop a folder or the launcher here");
        _folder.AccessibleName = _folderTitle.Text;
        _browse.Text = L("浏览…", "瀏覽…", "Browse…");
        _instructions.Text = L(
            "请先退出旧版翻译器和正在翻译的游戏。\n升级会备份程序文件，保留游戏资料库、译文和模型。",
            "請先結束舊版翻譯器及正在翻譯的遊戲。\n升級會備份程式檔案，保留遊戲資料庫、譯文與模型。",
            "Close the previous translator and any games using it first.\nProgram files are backed up. Your library, translations and models stay in place.");
        _backup.Text = L("打开程序备份文件夹", "開啟程式備份資料夾", "Open program backup folder");
        _languages.AccessibleName = L("界面语言", "介面語言", "Language");
        for (int i = 0; i < _languages.Controls.Count; i++)
        {
            var tab = _languages.Controls[i];
            tab.ForeColor = i == _languageIndex ? Accent : Muted;
            tab.BackColor = i == _languageIndex ? Color.FromArgb(220, 242, 237) : Color.White;
        }
    }

    private static string? DropPath(DragEventArgs e) =>
        e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files ? files[0] : null;

    private async Task ChooseAsync()
    {
        using var picker = new FolderBrowserDialog
        {
            Description = L("选择旧版 TranslatorLAB 安装目录", "選擇舊版 TranslatorLAB 安裝目錄",
                "Select the existing TranslatorLAB installation"),
            UseDescriptionForTitle = true, ShowNewFolderButton = false, SelectedPath = _root
        };
        if (picker.ShowDialog(this) == DialogResult.OK) await InspectAsync(picker.SelectedPath);
    }

    private async Task InspectAsync(string? input, bool suggest = false, bool recovered = false)
    {
        if (_operation != null) return;
        CultureInfo.CurrentUICulture = SelectedCulture;
        int id = ++_scanId;
        _scanning = true;
        _pending = _complete = _latest = _newer = false;
        _root = _current = _backupPath = _version.Text = "";
        _folder.Text = input ?? "";
        _progress.Value = 0;
        _progress.Visible = false;
        _details.Visible = _backup.Visible = _version.Visible = false;
        SetStatus(L("正在检查安装目录…", "正在檢查安裝目錄…", "Checking installation…"));
        UpdateButtons();
        try
        {
            // The core validates the local path before opening it. Pass dropped
            // launcher paths intact so an arbitrary file cannot select its parent.
            string? path = suggest ? await Task.Run(() => Migration.Suggest(input)) : input;
            if (IsDisposed || id != _scanId) return;
            _folder.Text = path ?? "";
            if (string.IsNullOrEmpty(path))
            {
                SetStatus(L("请选择旧版翻译器所在的文件夹。", "請選擇舊版翻譯器所在的資料夾。",
                    "Choose the folder containing your current TranslatorLAB installation."));
                return;
            }
            var info = await Task.Run(() => Migration.Inspect(path));
            if (IsDisposed || id != _scanId) return;
            _root = _folder.Text = info.Root;
            _current = info.Version;
            _pending = info.Pending;
            if (!_pending && System.Version.TryParse(_current.TrimStart('v', 'V'), out var version))
            {
                var target = new System.Version(Target);
                var normalized = new System.Version(version.Major, version.Minor, Math.Max(0, version.Build));
                _latest = normalized == target;
                _newer = normalized > target;
            }
            ShowVersion();
            if (_pending)
                SetStatus(L("检测到上次升级中断。请先恢复，再点击升级。", "偵測到上次升級中斷。請先還原，再按升級。",
                    "An upgrade was interrupted. Restore it first, then choose Upgrade."), true);
            else if (recovered && (_latest || _newer))
                SetStatus(L("已恢复上次中断的操作。当前版本无需升级。", "已還原上次中斷的作業。目前版本無需升級。",
                    "The interrupted upgrade was restored. No upgrade is needed."));
            else if (_latest || _newer)
                SetStatus(_latest ? L("已是 1.4.170，无需升级。", "已是 1.4.170，無需升級。", "Already on 1.4.170. No upgrade needed.") :
                    L("当前版本更新，无需降级。", "目前版本較新，無需降級。", "This version is newer. No downgrade is needed."));
            else if (recovered)
                SetStatus(L("已恢复上次中断的操作。现在可以重新升级。", "已還原上次中斷的作業。現在可以重新升級。",
                    "The interrupted upgrade was restored. You can now retry."));
            else
                SetStatus(L("准备就绪，请确认安装目录。", "準備就緒，請確認安裝目錄。", "Ready. Check the installation folder above."));
        }
        catch (Exception ex)
        {
            if (!IsDisposed && id == _scanId) ShowError(ex, false);
        }
        finally
        {
            if (!IsDisposed && id == _scanId) { _scanning = false; UpdateButtons(); }
        }
    }

    private void ShowVersion()
    {
        _version.Visible = true;
        _version.Text = _pending
            ? L("等待恢复", "等待還原", "Recovery required")
            : L("当前版本  ", "目前版本  ", "Current version  ") + _current + (_latest || _newer ? "" : "   →   " + Target);
    }

    private void UpdateButtons()
    {
        bool busy = _operation != null;
        _browse.Enabled = _languages.Enabled = !busy;
        _secondary.Enabled = !busy || (!_committing && !_operation!.IsCancellationRequested);
        _secondary.Text = busy ? L("取消", "取消", "Cancel") : L("关闭", "關閉", "Close");
        _primary.Enabled = !busy && !_scanning && _root.Length > 0;
        _primary.BackColor = _primary.Enabled ? Accent : Color.FromArgb(228, 235, 237);
        _primary.FlatAppearance.BorderColor = _primary.BackColor;
        _primary.Text = _complete || _latest || _newer ? L("打开安装目录", "開啟安裝目錄", "Open folder") :
            _pending ? L("恢复上次中断", "還原上次中斷", "Restore interrupted upgrade") :
            busy ? L("升级中…", "升級中…", "Upgrading…") : L("一键升级", "一鍵升級", "Upgrade");
    }

    private async Task UpgradeAsync()
    {
        if (_operation != null || _scanning || _root.Length == 0) return;
        if (_complete || _latest || _newer) { OpenFolder(_root); return; }
        CultureInfo.CurrentUICulture = SelectedCulture;
        var path = _root;
        bool recovering = _pending;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _committing = false;
        _details.Visible = _backup.Visible = false;
        _progress.Value = 0;
        _progress.Visible = true;
        SetStatus(L("正在准备…", "正在準備…", "Preparing…"));
        UpdateButtons();
        IProgress<Step> progress = new Progress<Step>(step =>
        {
            if (IsDisposed || _operation != operation) return;
            if (step.Committing && !_committing) { _committing = true; UpdateButtons(); }
            _progress.Value = Math.Clamp(step.Percent, 0, 100);
            if (_committing || !operation.IsCancellationRequested) SetStatus(step.Text);
        });
        try
        {
            _backupPath = await Task.Run(() => Migration.Apply(path, progress, operation.Token));
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            _progress.Visible = false;
            SetStatus(L("已取消。可重新开始升级。", "已取消。可重新開始升級。", "Cancelled. You can try again."));
            return;
        }
        catch (Exception ex)
        {
            ShowError(ex, true);
            // A failed operation may have left a journal. Reinspect before retry.
            _root = "";
            return;
        }
        finally
        {
            _operation = null;
            _committing = false;
            UpdateButtons();
        }
        if (recovering)
        {
            await InspectAsync(path, recovered: true);
            return;
        }
        _current = Target;
        _complete = _latest = true;
        Finished();
    }

    private void Finished()
    {
        _progress.Value = 100;
        _progress.Visible = true;
        ShowVersion();
        SetStatus(_backupPath.Length == 0
            ? L("已是 1.4.170，无需更改。", "已是 1.4.170，無需變更。", "Already on 1.4.170. No changes needed.")
            : L("升级完成。请从原目录启动 TranslatorLAB.exe。", "升級完成。請從原目錄啟動 TranslatorLAB.exe。",
                "Upgrade complete. Start TranslatorLAB.exe in the same folder."));
        _backup.Visible = !string.IsNullOrEmpty(_backupPath);
        UpdateButtons();
    }

    private void RequestCancel()
    {
        if (_operation == null || _committing || _operation.IsCancellationRequested) return;
        _operation.Cancel();
        SetStatus(L("正在取消，请稍候…", "正在取消，請稍候…", "Cancelling. Please wait…"));
        UpdateButtons();
    }

    private void SetStatus(string text, bool warning = false)
    {
        _status.Text = text;
        _status.ForeColor = warning ? Warning : Accent;
    }

    private void ShowError(Exception ex, bool upgrading)
    {
        SetStatus(upgrading
            ? L("未完成升级。请排除问题后重新选择目录。", "升級未完成。請排除問題後重新選擇目錄。",
                "Upgrade incomplete. Resolve the issue, then select the folder again.")
            : L("无法打开此目录。", "無法開啟此目錄。", "Unable to open this folder."), true);
        _progress.Visible = false;
        _details.Text = ex.Message;
        _details.Visible = true;
    }

    private void OpenFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" })?.Dispose();
        }
        catch (Exception ex) { ShowError(ex, false); }
    }
}
