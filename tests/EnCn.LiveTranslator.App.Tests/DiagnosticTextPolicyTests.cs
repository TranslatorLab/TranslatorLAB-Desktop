using System.Text;
using Xunit;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class DiagnosticTextPolicyTests
{
    [Theory]
    [InlineData("Traceback (most recent call last):\n  File \"game/script.rpy\", line 42, in script\nException: No idle image.")]
    [InlineData("{{a=edit:{0}:game/script.rpy}}File \"game/script.rpy\", line {1}{{/a}}, in script call\n    call screen map\nException: No idle image.")]
    [InlineData("File \"renpy/display/screen.py\", line 127, in render\nValueError: invalid value")]
    [InlineData("-- Full Traceback ------------------------------------------------\nTypeError: invalid argument")]
    [InlineData("I'm sorry, but an uncaught exception occurred.\nWhile running game code:\nValueError: invalid argument")]
    [InlineData("File \"game/script.rpy\", line 42, in script call\n    call screen map")]
    public void RejectsStructuredEngineReports(string text) => Assert.True(DiagnosticTextPolicy.IsDiagnosticText(text));

    [Theory]
    [InlineData("An error in the map brought us to this restaurant.")]
    [InlineData("There was an exception to every rule.")]
    [InlineData("She said: File \"game/script.rpy\", line 42 is a clue.")]
    [InlineData("Exception: I may be late tonight.")]
    [InlineData("[Rachel.c], [Zoey.c]s best friend, hears mischievous laughter.")]
    [InlineData("I'm sorry, but an uncaught exception occurred.")]
    [InlineData("While running game code is what the engineer called it.")]
    [InlineData("The traceback led us to a surprising error.")]
    [InlineData("{color=#fff}Open map{/color}")]
    public void PreservesStoryAndOrdinaryUi(string text) => Assert.False(DiagnosticTextPolicy.IsDiagnosticText(text));

    [Fact]
    public void RuntimeMissLoadingSkipsOldDiagnosticsWithoutRewritingTheProtocolFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "translator-diagnostic-policy-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "LiveTranslatorData"));
            var path = Path.Combine(root, "LiveTranslatorData", "runtime-misses.tsv");
            var story = "An error in the map brought us to this restaurant.";
            var diagnostic = "File \"game/script.rpy\", line 42, in script\nException: No idle image.";
            var content = "ui\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(diagnostic)) + "\tdebug\n"
                + "dialogue\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes(story)) + "\tgame/story.rpy:1\n";
            File.WriteAllText(path, content, new UTF8Encoding(false));

            var entries = GameTextCatalogScanner.ReadRuntimeMisses(root);

            var entry = Assert.Single(entries);
            Assert.Equal(story, entry.Text);
            Assert.Equal("game/story.rpy:1", entry.Context);
            Assert.Equal(content, File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
