using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private static readonly Uri SupportPage = new("https://ko-fi.com/translatorlab");

    private async void AboutMenuClicked(object sender, RoutedEventArgs args)
    {
        await CreateAboutDialog().ShowAsync();
    }

    private ContentDialog CreateAboutDialog()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
        var identity = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        identity.Children.Add(new TextBlock { Text = "TranslatorLAB", FontSize = 24, FontWeight = FontWeights.SemiBold });
        identity.Children.Add(new TextBlock { Text = $"{UiText("边玩边译")}  ·  v{version}", Opacity = 0.78 });
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        header.Children.Add(new Image
        {
            Source = new BitmapImage(new Uri("ms-appx:///Assets/Logo.png")),
            Width = 64, Height = 64
        });
        header.Children.Add(identity);

        var body = new StackPanel { Spacing = 12, MaxWidth = 382 };
        body.Children.Add(header);
        body.Children.Add(new HyperlinkButton{Content="Language · GitHub ↗",
            NavigateUri=new Uri("https://github.com/TranslatorLab/Languages")});
        body.Children.Add(new TextBlock
        {
            Text = UiText("游戏对白和选项由本机的 HY 模型实时翻译。支持离线使用，无需登录。"),
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(new TextBlock
        {
            Text = UiText("支持开发"), FontSize = 18, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 8, 0, 0)
        });
        body.Children.Add(new TextBlock
        {
            Text = UiText("软件免费使用。自愿赞助能帮我测试更多游戏、修复问题并改进译文。谢谢你的支持！"),
            TextWrapping = TextWrapping.Wrap
        });
        var support = new HyperlinkButton
        {
            Content = UiText("在 Ko-fi 上赞助") + "  ↗", NavigateUri = SupportPage,
            Padding = new Thickness(14, 8, 14, 8), CornerRadius = new CornerRadius(8),
            FontWeight = FontWeights.SemiBold,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(36, 42, 151, 244)),
            BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(146, 42, 151, 244)),
            BorderThickness = new Thickness(1)
        };
        ToolTipService.SetToolTip(support, UiText("在浏览器中打开") + "  " + SupportPage.AbsoluteUri);
        body.Children.Add(support);
        body.Children.Add(new TextBlock
        {
            Text = SupportPage.AbsoluteUri, IsTextSelectionEnabled = true,
            FontSize = 13, Opacity = 0.78, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, -4, 0, 0)
        });

        body.Children.Add(new TextBlock { Text = UiText("© TranslatorLAB · 免费离线使用，赞助自愿。原包转载须注明官方来源，详见 NOTICE.txt。"), TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        return new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.ActualTheme,
            Content = new ScrollViewer { Content = body, MaxHeight = Math.Max(128, RootGrid.ActualHeight - 180) }, CloseButtonText = UiText("知道了"),
            DefaultButton = ContentDialogButton.Close
        };
    }
}
