using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private void ProjectContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (_closingRequested || _windowClosed || _removingProject) return;

        // Right-click and the keyboard context key both target the originating
        // row. The selection can belong to a different running project.
        var origin = args.OriginalSource as DependencyObject;
        while (origin != null && origin is not ListViewItem && !ReferenceEquals(origin, sender))
            origin = VisualTreeHelper.GetParent(origin);
        if (origin is not ListViewItem { Content: GameProjectViewItem item } container) return;
        var target = new ProjectMenuTarget(item.Project, _projects);
        if (target.Current is not { } project) return;

        var menu = new MenuFlyout();
        var service = RequestedService(project);
        MenuFlyoutItem ActionItem(string text, string glyph, bool offline)
        {
            var action = new MenuFlyoutItem
            {
                Text = service == null ? UiText(text) : UiText(offline ? "在线预翻" : text) + " · " + service.Name,
                Icon = new FontIcon { Glyph = glyph },
                IsEnabled = !_previewMode && CanRequestMenuAction(project, offline)
            };
            action.Click += async (_, _) =>
            {
                if (target.Current is not { } current || !ReferenceEquals(service, RequestedService(current))) return;
                try { await target.RequestAsync(offline, CanRequestMenuAction, RequestProjectAsync); }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (!_closingRequested && !_windowClosed) UpdateStatus(UiText("游戏项目操作失败：{0}", ex.Message));
                }
            };
            return action;
        }

        menu.Items.Add(ActionItem("启动游戏", "\uE768", offline: false));
        menu.Items.Add(ActionItem("优先离线翻译", "\uE74A", offline: true));
        var open = new MenuFlyoutItem
        {
            Text = UiText("打开游戏目录"), Icon = new FontIcon { Glyph = "\uE8B7" },
            IsEnabled = !_previewMode
        };
        open.Click += async (_, _) => await OpenProjectFolderAsync(target);
        menu.Items.Add(open);
        menu.Items.Add(new MenuFlyoutSeparator());
        var dlss = new ToggleMenuFlyoutItem
        {
            Text = UiText("为此游戏启用 DLSS5"), IsChecked = project.EnableDlss5,
            IsEnabled = !_previewMode && CanSetProjectDlss5(project)
        };
        dlss.Click += (_, _) =>
        {
            if (!target.TrySetDlss5(dlss.IsChecked, CanSetProjectDlss5, TrySetProjectDlss5))
                dlss.IsChecked = target.Current?.EnableDlss5 ?? false;
        };
        menu.Items.Add(dlss);
        args.Handled = true;
        if (args.TryGetPosition(container, out var position)) menu.ShowAt(container, position);
        else menu.ShowAt(container);
    }

    private async Task OpenProjectFolderAsync(ProjectMenuTarget target)
    {
        if (_previewMode || _windowClosed || _closingRequested || _removingProject) return;
        try
        {
            // An unavailable drive can take time to answer. Never create a
            // directory, start the executable, or substitute a library copy.
            if (target.Folder is { } folder && await Task.Run(() => Directory.Exists(folder)))
            {
                if (_windowClosed || _closingRequested || _removingProject || target.Current == null) return;
                if (await Windows.System.Launcher.LaunchFolderPathAsync(folder)) return;
            }
        }
        catch (Exception) { /* The shell can also throw when a drive goes offline. */ }
        if (!_windowClosed && !_closingRequested) UpdateStatus(UiText("无法打开游戏目录，请检查路径。"));
    }
}
