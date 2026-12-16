using System.Net;
using System.Net.Sockets;
using EnCn.LiveTranslator.UnityPlugin;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class UnityFixRegressionTests
{
    private sealed class Styles { public string display => "Flex"; public string visibility => "Visible"; }
    private sealed class Button
    {
        public string text { get; set; } = "";
        public object panel { get; } = new();
        public object? parent => null;
        public Styles resolvedStyle { get; } = new();
    }

    [Fact]
    public void ToolkitLookupRetainsMenuRoleForBothCachedAndLateResults()
    {
        var now = DateTime.UtcNow;
        var values = new Dictionary<(string Kind, string Text), string> { [("dialogue", "Back")] = "后背" };
        var captured = new List<(string Kind, string Text)>();
        var adapter = new UiToolkitTextAdapter((kind, text) => values.GetValueOrDefault((kind, text))!,
            text => text.Any(char.IsAsciiLetter), (_, _) => {}, (kind, text, _) => captured.Add((kind, text)), now: () => now);
        var element = new Button(); var source = "Back";
        adapter.Observe(element, ref source); element.text = source;
        now += TimeSpan.FromSeconds(1); adapter.Refresh();
        Assert.Equal("Back", element.text);
        Assert.Equal(("menu", "Back"), Assert.Single(captured));
        values[("menu", "Back")] = "返回";
        adapter.Refresh(); Assert.Equal("返回", element.text);
        var cached = new Button(); source = "Back";
        adapter.Observe(cached, ref source); Assert.Equal("返回", source);
    }

    [Fact]
    public async Task IdleUnityBridgeReconnectsAfterControllerGracefulEof()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var bridge = new NetworkBridge(((IPEndPoint)listener.LocalEndpoint).Port);
        bridge.Start();
        try
        {
            using (var connection = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5)))
            {
                using var reader = new StreamReader(connection.GetStream());
                Assert.Contains("bridge_hello", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
                connection.Client.Shutdown(SocketShutdown.Both);
            }
            using var restored = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            using var resumedReader = new StreamReader(restored.GetStream());
            Assert.Contains("bridge_hello", await resumedReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { bridge.Stop(); }
    }

    [Theory]
    [InlineData("English text", new int[] { })]
    [InlineData("Привет", new[] { 0x41f, 0x432, 0x435, 0x438, 0x440, 0x442 })]
    [InlineData("e\u0301", new[] { 0x301 })]
    [InlineData("中文\ue001", new[] { 0x4e2d, 0x6587 })]
    [InlineData("⬅️", new[] { 0x2b05 })]
    public void FontRoutingUsesRealCharactersAndLeavesPrivateIconsToOriginal(string text, int[] expected)
        => Assert.Equal(expected, UnityFontRouting.RequiredCodePoints(text));

    [Fact]
    public void FontRoutingHandlesMalformedSurrogatesAndSupplementaryPrivateUse()
    {
        Assert.Empty(UnityFontRouting.RequiredCodePoints("\ud800\udc00\ud800".Replace("\ud800\udc00", char.ConvertFromUtf32(0xf0001))));
        Assert.True(UnityFontRouting.HasPrivateUse(char.ConvertFromUtf32(0xf0001)));
        Assert.False(UnityFontRouting.HasPrivateUse("日本語"));
    }

    [Fact]
    public void FontRoutingPreservesWindowsPriorityAndOnlySelectsAvailableFamilies()
    {
        var candidates = UnityFontRouting.CandidateFamilies("[\"Malgun Gothic\",\"missing\",\"segoe ui\"]", "Arial",
            ["Segoe UI", "Arial", "Malgun Gothic"]);
        Assert.Equal(new[] { "Malgun Gothic", "Segoe UI", "Arial" }, candidates);
        var selected = UnityFontRouting.SelectFamilies([0xac00, 0x301, 0x416], candidates,
            (font, point) => font == "Malgun Gothic" ? point == 0xac00 : font == "Segoe UI", out var missing);
        Assert.Equal(new[] { "Malgun Gothic", "Segoe UI" }, selected); Assert.Empty(missing);
    }

    [Fact]
    public void FontRoutingExplicitlyReportsUncoveredGlyphsRatherThanClaimingSuccess()
    {
        Assert.Empty(UnityFontRouting.SelectFamilies([0x20001], ["Arial"], (_, _) => false, out var missing));
        Assert.Equal(new[] { 0x20001 }, missing);
        Assert.NotEmpty(UnityFontRouting.CandidateFamilies("invalid json", "Arial", ["Arial"]));
    }
}
