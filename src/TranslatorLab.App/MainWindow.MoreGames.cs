using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using System.IO;
using Windows.Graphics.Imaging;

namespace TranslatorLab.App;

public partial class MainWindow
{
    internal static readonly Uri GamesListUri = new(
        "https://f95zone.to/sam/latest_alpha/#/cat=games/page=1/prefixes=7,18/noprefixes=22/sort=rating");

    private async void MoreGamesClicked(object sender, RoutedEventArgs args)
    {
        if (_previewMode || _windowClosed || _closingRequested) return;
        try
        {
            if (await Windows.System.Launcher.LaunchUriAsync(GamesListUri)) return;
        }
        catch (Exception) { }
        if (!_windowClosed && !_closingRequested) UpdateStatus(UiText("无法打开默认浏览器。"));
    }

    private async void LoadMoreGamesIcon(object sender, RoutedEventArgs args)
    {
        // Bundle the site's favicon. Rendering the sidebar must not contact the site.
        MoreGamesIcon.Loaded -= LoadMoreGamesIcon;
        try
        {
            using var file = typeof(MainWindow).Assembly.GetManifestResourceStream("TranslatorLab.F95Zone.ico")!;
            using var stream = file.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.IcoDecoderId, stream);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var image = new SoftwareBitmapSource();
            await image.SetBitmapAsync(bitmap);
            if (!_windowClosed) MoreGamesIcon.Source = image;
        }
        catch (Exception)
        {
            if (!_windowClosed) MoreGamesIconTile.Visibility = Visibility.Collapsed;
        }
    }
}
