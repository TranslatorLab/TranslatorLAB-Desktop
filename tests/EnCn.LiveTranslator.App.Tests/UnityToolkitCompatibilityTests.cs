using EnCn.LiveTranslator.Shared;
using EnCn.LiveTranslator.UnityPlugin;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class UnityToolkitCompatibilityTests
{
    private DateTime _now = new(2026, 10, 3, 0, 0, 0, DateTimeKind.Utc);
    private readonly Dictionary<string, string> _cache = new();
    private readonly List<(string Kind, string Text, string Node)> _captures = new();
    private readonly List<string> _fonts = new();
    private UiToolkitTextAdapter Adapter(Func<object, bool>? excluded = null) => new(
        text => _cache.GetValueOrDefault(text)!, text => text.Any(char.IsAsciiLetter),
        (_, text) => _fonts.Add(text), (kind, text, node) => _captures.Add((kind, text, node)), excluded!, () => _now);
    private void Observe(UiToolkitTextAdapter adapter, Element element, string text)
    { adapter.Observe(element, ref text); element.text = text; }
    private void Tick(UiToolkitTextAdapter adapter) { _now += TimeSpan.FromSeconds(1); adapter.Refresh(); }

    [Fact]
    public void KnownTranslationAppearsOnInitialSetterAndCapturesOriginalOnce()
    {
        _cache["Start game"] = "开始游戏";
        var adapter = Adapter(); var element = new Button();
        Observe(adapter, element, "Start game"); Tick(adapter); Tick(adapter);
        Assert.Equal("开始游戏", element.text);
        Assert.Equal("Start game", Assert.Single(_captures).Text);
        Assert.Equal("menu", _captures[0].Kind);
        Assert.Contains("开始游戏", _fonts);
    }

    [Fact]
    public void NewlyAttachedUxmlTextIsObservedWithoutSceneScanning()
    {
        var adapter = Adapter(); var element = new Element { text = "Load game", panel = null };
        adapter.Attached(element); Tick(adapter); Assert.Empty(_captures);
        element.panel = new object(); adapter.Attached(element); Tick(adapter);
        Assert.Equal("Load game", Assert.Single(_captures).Text);
    }

    [Fact]
    public void CompletionChangesOnlyStillCurrentElementWithoutGameChangeCallback()
    {
        var adapter = Adapter(); var element = new Element();
        Observe(adapter, element, "Open settings"); Tick(adapter);
        _cache["Open settings"] = "打开设置"; Tick(adapter);
        Assert.Equal("打开设置", element.text);
        Assert.Equal(1, element.SilentWrites);
        Assert.Equal(1, element.SetterWrites);
    }

    [Fact]
    public void RecycledElementCannotReceiveOldTranslation()
    {
        var adapter = Adapter(); var element = new Element();
        Observe(adapter, element, "Old content"); Tick(adapter);
        Observe(adapter, element, "New content"); _cache["Old content"] = "旧内容"; Tick(adapter);
        Assert.Equal("New content", element.text);
        _cache["New content"] = "新内容"; Tick(adapter);
        Assert.Equal("新内容", element.text);
    }

    [Fact]
    public void UnobservedRewriteAndDetachedNodeRejectLateApply()
    {
        var adapter = Adapter(); var element = new Element();
        Observe(adapter, element, "Old content"); Tick(adapter);
        element.text = "Other application content"; _cache["Old content"] = "旧内容"; Tick(adapter);
        Assert.Equal("Other application content", element.text);
        Observe(adapter, element, "Detached content"); element.panel = null;
        _cache["Detached content"] = "分离内容"; Tick(adapter);
        Assert.Equal("Detached content", element.text);
    }

    [Fact]
    public void EditableInputsAndTheirLabelsRemainOriginal()
    {
        var adapter = Adapter(); var input = new TextField(); var child = new Element { parent = input };
        _cache["Player name"] = "角色名称";
        Observe(adapter, child, "Player name"); Tick(adapter);
        Assert.Equal("Player name", child.text); Assert.Empty(_captures);
    }

    [Fact]
    public void HiddenMenusWaitUntilVisible()
    {
        var adapter = Adapter(); var parent = new Element { resolvedStyle = new Styles { display = "None" } };
        var label = new Element { parent = parent }; Observe(adapter, label, "Secret menu"); Tick(adapter);
        Assert.Empty(_captures); parent.resolvedStyle.display = "Flex"; Tick(adapter);
        Assert.Single(_captures);
    }

    [Fact]
    public void RapidTypewriterPrefixesSettleToOnlyCompleteText()
    {
        var adapter = Adapter(); var element = new Element();
        foreach (var text in new[] { "H", "He", "Hel", "Hello" })
        { Observe(adapter, element, text); _now += TimeSpan.FromMilliseconds(20); adapter.Refresh(); }
        Assert.Empty(_captures); Tick(adapter);
        Assert.Equal("Hello", Assert.Single(_captures).Text);
    }

    [Fact]
    public void KnownWholeLineTypewriterElementsDoNotEmitPartialCaptures()
    {
        var element = new Element(); var adapter = Adapter(target => ReferenceEquals(target, element));
        Observe(adapter, element, "An unfinished"); Tick(adapter); Assert.Empty(_captures);
        Observe(adapter, element, "已翻译的整句");
        Assert.Contains("已翻译的整句", _fonts); Assert.Empty(_captures);
    }

    [Fact]
    public void LargeObservedUiPopulationIsBounded()
    {
        var adapter = Adapter(); var nodes = Enumerable.Range(0, UiToolkitTextAdapter.MaximumBindings + 20)
            .Select(index => new Element()).ToList();
        foreach (var node in nodes) Observe(adapter, node, "Visible text");
        Tick(adapter); Assert.Equal(UiToolkitTextAdapter.MaximumBindings, _captures.Count);
        GC.KeepAlive(nodes);
    }

    [Fact]
    public void ScriptPagesContinueWithoutGapsOrCommands()
    {
        var source = Enumerable.Range(0, 95).Select(index => $"hero: Line number {index}.").ToArray();
        var route = Route(source);
        var pages = new List<ResonanceRouteLine>();
        while (route.CanContinue) pages.AddRange(route.ReadPage());
        Assert.Equal(94, pages.Count);
        Assert.Equal(Enumerable.Range(1, 94), pages.Select(line => line.Index));
        Assert.All(pages, line => Assert.Equal("hero", line.Speaker));
        Assert.Equal("script_end", route.Reason);
    }

    [Theory]
    [InlineData("choice: Go -> left | Stay -> right")]
    [InlineData("check_stat: agility 5")]
    [InlineData("hero: [player_name] waits here.")]
    [InlineData("jump -> elsewhere")]
    [InlineData("end_dialogue")]
    [InlineData("unknown_command: private_value")]
    public void ConditionalStateAndUnknownRoutesAreNotGuessed(string barrier)
    {
        var route = Route(new[] { "Current line.", "hero: Safe next line.", barrier, "Unreachable content." });
        Assert.Equal("Safe next line.", Assert.Single(route.ReadPage()).Text);
        Assert.False(route.CanContinue); Assert.Empty(route.ReadPage());
    }

    [Fact]
    public void PresentationCommandsAndLabelsAreSkippedWithoutExecution()
    {
        var route = Route(new[] { "Current.", "bg: image-id", "play music file.ogg", ":label", "wait: 0.5", "hero: Welcome." });
        Assert.Equal("Welcome.", Assert.Single(route.ReadPage()).Text);
    }

    [Fact]
    public void RouteIsAnImmutableSnapshotAndHasByteAndTraversalBounds()
    {
        var lines = new[] { "Current.", "hero: Safe." }; var route = Route(lines); lines[1] = "hero: Mutated.";
        Assert.Equal("Safe.", Assert.Single(route.ReadPage()).Text);
        var longLines = Enumerable.Repeat(new string('你', 7000), 6).ToArray(); var bounded = Route(longLines);
        Assert.Single(bounded.ReadPage()); Assert.True(bounded.CanContinue); Assert.Single(bounded.ReadPage());
        var commands = Route(Enumerable.Repeat("bg: image", 300).ToArray());
        Assert.Empty(commands.ReadPage()); Assert.Equal("traversal_limit", commands.Reason);
    }

    private static ResonanceScriptRoute Route(string[] source) => new(source, 0, new[] { "hero" }, new[] { "end_dialogue" },
        new[] { "choice:", "check_stat:", "bg:", "play music ", "wait:", "jump ->", ":" });

    [Fact]
    public void WireBudgetDeferralDoesNotLoseTheNextLine()
    {
        var route = Route(new[] { "Current.", "First.", "Second.", "Third." });
        var accepted = 0;
        Assert.Equal("First.", Assert.Single(route.ReadPage(admit: _ => ++accepted <= 1)).Text);
        Assert.Equal(new[] { "Second.", "Third." }, route.ReadPage().Select(line => line.Text));
        Assert.False(route.CanContinue);
    }

    [Fact]
    public void OversizedWireEntryStopsRatherThanCreatingInfiniteEmptyPages()
    {
        var route = Route(new[] { "Current.", "Next line." });
        Assert.Empty(route.ReadPage(admit: _ => false));
        Assert.False(route.CanContinue); Assert.Equal("message_limit", route.Reason);
    }

    [Fact]
    public void ManagedComponentIdentityIsStableAndDistinctWithoutNativeApi()
    {
        var first = new object(); var second = new object();
        Assert.Equal(UnityComponentIdentity.Get(first), UnityComponentIdentity.Get(first));
        Assert.NotEqual(UnityComponentIdentity.Get(first), UnityComponentIdentity.Get(second));
    }

    [Fact]
    public void ManagedComponentIdentityStaysConsistentAcrossThreads()
    {
        var target = new object(); var ids = new int[100];
        Parallel.For(0, ids.Length, index => ids[index] = UnityComponentIdentity.Get(target));
        Assert.Single(ids.Distinct());
    }

    private interface ISilentText { void SetValueWithoutNotify(string value); }
    private class Element : ISilentText
    {
        private string _text = "";
        public string text { get => _text; set { _text = value; SetterWrites++; } }
        public object? parent { get; set; }
        public object? panel { get; set; } = new object();
        public Styles resolvedStyle { get; set; } = new();
        public int SilentWrites, SetterWrites;
        void ISilentText.SetValueWithoutNotify(string value) { _text = value; SilentWrites++; }
    }
    private sealed class Button : Element { }
    private sealed class TextField : Element { }
    private sealed class Styles { public string display { get; set; } = "Flex"; public string visibility { get; set; } = "Visible"; }
}
