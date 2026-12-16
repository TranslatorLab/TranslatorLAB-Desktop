using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class Dlss5ContinuousRenderingTests
{
    [Theory]
    [InlineData("frame_protocol_invalid")]
    [InlineData("frame_dimensions")]
    [InlineData("frame_source_mismatch")]
    [InlineData("frame_budget")]
    [InlineData("memory_pressure")]
    [InlineData("frame_timeout")]
    [InlineData("frame_capture_failed")]
    [InlineData("frame_upload_failed")]
    [InlineData("frame_size_unsupported")]
    [InlineData("frame_identity_mismatch")]
    [InlineData("frame_protocol_failed")]
    [InlineData("frame_wait_interrupted")]
    public void RenderingFailuresRetainTheirCauseAndSelectedLanguage(string code)
    {
        Assert.Equal(code, Dlss5FailureReason.NormalizeCode(code));
        var chinese = Dlss5FailureReason.Describe(code);
        Assert.Equal(chinese, UiStrings.TranslateDlss5Error(chinese, "zh-CN"));
        var english = UiStrings.TranslateDlss5Error(chinese, "en");
        Assert.NotEqual(chinese, english);
        Assert.DoesNotContain(english, ch => ch >= '\u4e00' && ch <= '\u9fff');
        Assert.Equal(chinese, UiStrings.TranslateDlss5Error(english, "zh-CN"));
    }

    [Fact]
    public void CompleteFrameAcknowledgementDrivesPauseAndResumeWithoutAssetIdentity()
    {
        var display = new Dlss5DisplayStateStore(true);
        for (var revision = 1; revision <= 4; revision++)
        {
            var paused = revision % 2 != 0;
            Assert.True(display.Toggle((value, sequence) => value == paused && sequence == revision));
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                protocolVersion = 2, @event = "display_state", controlRevision = revision,
                displayPaused = paused, applied = true, scope = "frame",
            }));
            Assert.True(Dlss5DisplayAcknowledgement.TryParse(json.RootElement, out var acknowledgement));
            display.Acknowledge(acknowledgement);
            Assert.Equal(paused, display.Snapshot.IsPaused);
            Assert.False(display.Snapshot.IsPending);
            Assert.Empty(display.Snapshot.FailureReason);
        }
        display.Stop();
    }
}
