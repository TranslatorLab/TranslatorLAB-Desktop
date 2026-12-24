using Microsoft.UI.Xaml.Controls;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private readonly ProjectLanguageProbe _projectLanguages = new();
    private string? _projectEngineLabel;

    private async void CheckProjectLanguage()
    {
        if (_previewMode || _windowClosed || _closingRequested) return;
        var selection = _selectedProject is { } project
            ? new ProjectLanguageProbe.Selection(project.Id, project.ExecutablePath,
                SelectedTag(SourceLanguageComboBox, project.SourceLanguage),
                SelectedTag(TargetLanguageComboBox, project.TargetLanguage))
            : null;
        var check = _projectLanguages.SelectAsync(selection);
        RenderProjectLanguage();
        if (check.IsCompletedSuccessfully) return;
        await check;
        if (selection == _projectLanguages.Selected) RenderProjectLanguage();
    }

    private void RenderProjectLanguage()
    {
        if (_previewMode || !_projectsInitialized || _windowClosed || _closingRequested) return;
        var summary = _projectLanguages.Summary(_effectiveUiLanguage);
        var engine = _projectEngineLabel ?? (_projectLanguages.Current is null ? null : "Ren'Py");
        var label = summary is null ? engine ?? UiText("已有译文优先载入")
            : engine is null ? summary : engine + " · " + summary;
        GameEngineBadgeTextBlock.Text = label;
        ToolTipService.SetToolTip(GameEngineBadgeTextBlock, label);
    }
}
