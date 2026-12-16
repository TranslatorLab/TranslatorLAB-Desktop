using System.Text.Json;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class Dlss5BufferPlanTests
{
    private static BridgeRuntimeTextObservation Anchor(int position, string occurrence = "") =>
        new(occurrence.Length == 0 ? "capture-" + position : occurrence, "dialogue", "Line " + position,
            "", "game/story.rpy:" + position, "game/story.rpy:" + position, "current", true, "connection");

    private static RouteMediaEntry Media(string name, int position) =>
        new("image:images/" + name + ".png", "images/" + name + ".png", "image",
            "game/story.rpy:" + position + "#media", "current", position);

    private static BridgeRoutePrediction Prediction(int start, params RouteMediaEntry[] media) =>
        new(Anchor(start), Enumerable.Range(start + 1, 30)
            .Select(index => new RoutePredictionEntry("dialogue", "Line " + index, "", "game/story.rpy:" + index)).ToArray(), false, "complete")
        { Media = media };

    [Fact]
    public void MediaUsesAcceptedHorizonAndActualAdvanceRatherThanFreshFarFutureOrCompletions()
    {
        var window = new RuntimeRouteBufferWindow();
        window.Accept(Prediction(0, Media("passed", 1), Media("near", 6), Media("edge", 30)));
        var fresh = Prediction(4, Media("visible", 0), Media("outside-old-window", 30));
        var first = window.MediaAt(fresh);
        Assert.Equal(new[] { "images/visible.png", "images/near.png", "images/edge.png" }, first.Select(item => item.Path));
        Assert.Equal(new[] { 0, 2, 26 }, first.Select(item => item.Position));
        Assert.Equal(first, window.MediaAt(fresh));
        Assert.False(window.NeedsRefill(fresh.Anchor));
        var next = Prediction(5, Media("new-edge", 30));
        Assert.True(window.NeedsRefill(next.Anchor));
        window.Accept(next);
        Assert.Equal("images/new-edge.png", Assert.Single(window.MediaAt(next)).Path);
    }

    [Fact]
    public void ReanchorRequiresNewAcceptedRouteButRevisitingSameResourceCanReactivate()
    {
        var window = new RuntimeRouteBufferWindow();
        var initial = Prediction(0, Media("revisited", 0));
        window.Accept(initial);
        Assert.Single(window.MediaAt(initial));
        window.Reset();
        Assert.Empty(window.MediaAt(initial));
        var revisit = initial with { Anchor = Anchor(0, "capture-revisit") };
        window.Accept(revisit);
        Assert.Single(window.MediaAt(revisit));
        Assert.Empty(window.MediaAt(revisit with { Anchor = revisit.Anchor with { ConnectionId = "other" } }));
    }

    [Theory]
    [InlineData("../outside.png")]
    [InlineData("a/../../outside.png")]
    [InlineData("C:/outside.png")]
    [InlineData("/outside.png")]
    [InlineData("a\\outside.png")]
    [InlineData("a//outside.png")]
    [InlineData("a/./outside.png")]
    [InlineData("a.png:stream")]
    [InlineData("a\0.png")]
    public void OptionalUnsafeMediaCannotGrantAccessOrDisableValidTextPrediction(string path)
    {
        var anchor = Anchor(0);
        var json = JsonSerializer.Serialize(new
        {
            type = "prediction", version = 1, anchorId = anchor.MessageId, anchorKind = anchor.Kind,
            anchorText = anchor.Text, anchorContext = anchor.Context, anchorLocation = anchor.Location,
            entries = new[] { new RoutePredictionEntry("dialogue", "Valid next") },
            media = new[] { Media("good", 1) with { Path = path, AssetKey = "image:" + path } },
            truncated = false, reason = "complete",
        });
        Assert.True(RoutePredictionProtocol.TryParse(json, anchor, out var prediction));
        Assert.Single(prediction.Entries);
        Assert.Empty(prediction.Media);
    }

    [Fact]
    public void OptionalMediaRoundTripsWhileOversizedOrMismatchedIdentitiesFailClosed()
    {
        var anchor = Anchor(0);
        object Envelope(RouteMediaEntry[] media) => new
        {
            type = "prediction", version = 1, anchorId = anchor.MessageId, anchorKind = anchor.Kind,
            anchorText = anchor.Text, anchorContext = anchor.Context, anchorLocation = anchor.Location,
            entries = Array.Empty<RoutePredictionEntry>(), media, truncated = false, reason = "complete",
        };
        var expected = new[] { Media("visible", 0), Media("next", 1) };
        Assert.True(RoutePredictionProtocol.TryParse(JsonSerializer.Serialize(Envelope(expected)), anchor, out var valid));
        Assert.Equal(expected, valid.Media);
        foreach (var rejected in new[]
        {
            new[] { Media("wrong-key", 1) with { AssetKey = "image:different.png" } },
            new[] { Media("outside", 31) },
            Enumerable.Repeat(Media("duplicate", 1), 97).ToArray(),
        })
        {
            Assert.True(RoutePredictionProtocol.TryParse(JsonSerializer.Serialize(Envelope(rejected)), anchor, out var result));
            Assert.Empty(result.Media);
        }
    }

    [Fact]
    public void PlanPublishesAtomicVersionedSnapshotsPausesRevokesAndAllowsRevisit()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "dlss-buffer-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var writer = new Dlss5BufferPlanWriter(directory);
            Assert.True(writer.Update(0, null, true, []));
            Assert.True(writer.Update(1, Anchor(0), false, [Media("scene", 1)]));
            Assert.False(writer.Update(1, Anchor(0), false, [Media("scene", 1)]));
            using (var json = JsonDocument.Parse(File.ReadAllText(writer.PlanPath)))
            {
                Assert.Equal(2, json.RootElement.GetProperty("protocolVersion").GetInt32());
                Assert.Equal(2, json.RootElement.GetProperty("revision").GetInt32());
                Assert.Equal("image:images/scene.png", json.RootElement.GetProperty("media")[0].GetProperty("assetKey").GetString());
            }
            Assert.True(writer.Update(2, null, true, [Media("scene", 1)]));
            using (var paused = JsonDocument.Parse(File.ReadAllText(writer.PlanPath)))
            {
                Assert.True(paused.RootElement.GetProperty("paused").GetBoolean());
                Assert.Empty(paused.RootElement.GetProperty("media").EnumerateArray());
            }
            Assert.False(writer.Update(1, Anchor(0), false, [Media("stale", 1)]));
            Assert.True(writer.Update(2, Anchor(0, "revisit"), false, [Media("scene", 0)]));
            writer.Close();
            Assert.False(writer.Update(3, Anchor(0), false, [Media("late", 0)]));
            using var closed = JsonDocument.Parse(File.ReadAllText(writer.PlanPath));
            Assert.True(closed.RootElement.GetProperty("paused").GetBoolean());
            Assert.Empty(closed.RootElement.GetProperty("media").EnumerateArray());
            Assert.False(File.Exists(writer.PlanPath + ".tmp"));
        }
        finally { Directory.Delete(directory, true); }
    }
}
