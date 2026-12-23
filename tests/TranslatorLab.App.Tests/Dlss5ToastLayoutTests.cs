using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class Dlss5ToastLayoutTests
{
    [Theory]
    [InlineData(320, 640, 1)]
    [InlineData(375, 812, 1)]
    [InlineData(568, 320, 1)]
    [InlineData(1080, 2400, 3)]
    [InlineData(640, 1280, 2)]
    public void PhoneSizesKeepCompactReadableIconAndText(int width, int height, double scale)
    {
        var layout = Dlss5ToastLayout.ForViewport(width, height, scale);
        Assert.InRange(layout.Width / scale, 125, 165);
        Assert.True(layout.Width <= width * (width < height ? .44 : .32));
        Assert.Equal(32, layout.Height(0) / scale);
        Assert.Equal(2, layout.Stripe);
        Assert.True(layout.TextWidth >= 83);
        Assert.Equal(Math.Round(.02 * Math.Min(width, height)), layout.Inset);
    }

    [Theory]
    [InlineData(1280, 720, 1)]
    [InlineData(1920, 1080, 1.25)]
    [InlineData(3440, 1440, 1.5)]
    [InlineData(3840, 2160, 2)]
    public void DesktopSizesUseLogicalPixelsAndErrorsCanGrow(int width, int height, double scale)
    {
        var layout = Dlss5ToastLayout.ForViewport(width, height, scale);
        Assert.InRange(layout.Width / scale, 225, 248);
        Assert.InRange(layout.Height(0) / scale, 46, 56);
        Assert.Equal(3, layout.Stripe);
        Assert.True(layout.Height(91) >= 91 * scale);
        Assert.True(layout.Height(500) <= 280 * scale);
        Assert.True(layout.Inset <= 20 * scale);
        Assert.True(layout.Width <= width * .32);
    }

    [Theory]
    [InlineData(110, 80, 2)]
    [InlineData(160, 320, 1)]
    [InlineData(1, 1, 1)]
    [InlineData(320, 180, 2)]
    public void VerySmallWindowsNeverOverflow(int width, int height, double scale)
    {
        var layout = Dlss5ToastLayout.ForViewport(width, height, scale);
        Assert.InRange(layout.Width, 1, width - layout.Inset * 2);
        Assert.InRange(layout.Height(1000), 1, height - layout.Inset * 2);
        Assert.True(layout.TextWidth > 0);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(90)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(240)]
    public void MotionIsMonotoneAndFinishesOnTimeAtAnyRefreshRate(int hz)
    {
        var hidden = Dlss5ToastFrame.Hidden;
        var shown = Dlss5ToastFrame.Shown;
        Assert.Equal(540, hidden.EnterMs);
        Assert.Equal(390, Dlss5ToastFrame.ExitMs);
        foreach (var entering in new[] { true, false })
        {
            var duration = entering ? hidden.EnterMs : Dlss5ToastFrame.ExitMs;
            var previous = entering ? hidden : shown;
            var frames = duration * hz / 1000d;
            for (var frame = 1; frame <= Math.Ceiling(frames); frame++)
            {
                var elapsed = frame * 1000d / hz;
                var current = entering ? hidden.Enter(elapsed) : Dlss5ToastFrame.Exit(elapsed);
                Assert.InRange(current.Reveal, entering ? previous.Reveal : 0, entering ? 1 : previous.Reveal);
                Assert.InRange(current.Band, entering ? 0 : previous.Band, entering ? previous.Band : 1);
                Assert.InRange(current.Opacity, entering ? previous.Opacity : 0, entering ? 1 : previous.Opacity);
                previous = current;
            }
            Assert.Equal(entering ? shown : hidden, previous);
        }
    }

    [Fact]
    public void AccentRevealsBeforeThePanelAndCoversItAgainAfterTextFades()
    {
        var hidden = Dlss5ToastFrame.Hidden;
        Assert.Equal(new Dlss5ToastFrame(.875, 1, 0), hidden.Enter(70));
        Assert.Equal(new Dlss5ToastFrame(1, 1, 0), hidden.Enter(140));
        Assert.Equal(new Dlss5ToastFrame(1, .5, 0), hidden.Enter(265));
        Assert.Equal(new Dlss5ToastFrame(1, 0, .5), hidden.Enter(455));
        Assert.Equal(new Dlss5ToastFrame(1, 0, 0), Dlss5ToastFrame.Exit(70));
        Assert.Equal(new Dlss5ToastFrame(1, .5, 0), Dlss5ToastFrame.Exit(160));
        Assert.Equal(new Dlss5ToastFrame(1, 1, 0), Dlss5ToastFrame.Exit(250));
        Assert.Equal(new Dlss5ToastFrame(.875, 1, 0), Dlss5ToastFrame.Exit(320));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(150)]
    [InlineData(300)]
    [InlineData(385)]
    public void InterruptingExitDoesNotJumpOrFlash(int ms)
    {
        var exiting = Dlss5ToastFrame.Exit(ms);
        Assert.Equal(exiting, exiting.Enter(0));
        Assert.Equal(Dlss5ToastFrame.Shown, exiting.Enter(exiting.EnterMs));
        Assert.True(exiting.EnterMs < Dlss5ToastFrame.Hidden.EnterMs);
    }

    [Theory]
    [InlineData("DLSS5 已启用", "DLSS5 已啟用", "DLSS5 enabled")]
    [InlineData("DLSS5 已暂停", "DLSS5 已暫停", "DLSS5 paused")]
    [InlineData("DLSS5 已恢复", "DLSS5 已恢復", "DLSS5 resumed")]
    [InlineData("DLSS5 已停止", "DLSS5 已停止", "DLSS5 stopped")]
    [InlineData("DLSS5 切换失败", "DLSS5 切換失敗", "DLSS5 switch failed")]
    public void TitlesUseSelectedLanguage(string simplified, string traditional, string english)
    {
        Assert.Equal(simplified, UiStrings.Translate(simplified, "zh-Hans"));
        Assert.Equal(traditional, UiStrings.Translate(simplified, "zh-Hant"));
        Assert.Equal(english, UiStrings.Translate(simplified, "en"));
    }
}
