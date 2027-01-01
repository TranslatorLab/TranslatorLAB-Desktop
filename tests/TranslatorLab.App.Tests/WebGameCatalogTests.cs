using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class WebGameCatalogTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("TranslatorLab.WebCatalog-");

    private string FileAt(string name, string value)
    {
        var path = Path.Combine(_folder.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
        return path;
    }

    private WebGameCatalog ReadPage(string html) => WebGameCatalog.Read(FileAt("index.html", html), default);
    public void Dispose() => _folder.Delete(true);

    private const string TavernPage = """
        <!doctype html><html lang="zh-CN">
        <head><title>Old Inn</title></head><body>
        <button title="Open inventory">Items &amp; gold</button>
        <input placeholder='Player name' value='Do not read me'>
        <textarea placeholder="Notes">Private chat contents</textarea>
        <script src="./game.js"></script><script src="content.js"></script>
        <script src="business.js"></script><script src="events.js"></script>
        <script src="zh-data.js"></script><script src="zh-render.js"></script>
        <script src="server.js"></script><script src="lib/content.js"></script>
        </body></html>
        """;

    [Fact]
    public void InlineReactReadsVisibleFieldsAndReplacesOnlyTopLevelInterpolations()
    {
        var catalog = ReadPage("""
            <html><body><div id="root"></div>
            <script type="module">
            const shop={name:"Ferry", 'choiceLabel':"Go", description:'It\'s \x41\u0042\u{43}.',
                        hint:"pay before boarding",words:"take a seat", line:"Welcome, {player}."};
            const page = h.jsxs("main",{children:[
                h.jsx("button", {title:'Ticket', 'aria-label':'Buy a ticket', children:"Go"}),
                h.jsx("p", {children:`Pay ${price} gold for ${n ? make({name: `${user}`}) : "}"} tickets.`}),
                h.jsx("p", {children:`Cost: ${test(/}/, amount)} gold.`})
            ]});
            </script>
            </body></html>
            """);
        Assert.False(catalog.Tavern);
        Assert.Empty(catalog.Chinese);
        Assert.Equal(new[] { "Ferry", "Go", "It's ABC.", "pay before boarding", "take a seat", "Welcome, {player}.",
            "Ticket", "Buy a ticket", "Pay {#0} gold for {#1} tickets.", "Cost: {#0} gold." }, catalog.Texts);
    }

    [Fact]
    public void ExcludesNonDisplayFieldsAssetsAndPrivateData()
    {
        var catalog = ReadPage("""
            <html><head><style>.hidden { color: red }</style></head><body>
            <script src="remote.js"></script><script>const label = "Other bootstrap text.";</script>
            <script type="module">
            const page=h.jsx("div",{className:"text-gold", children:"Inventory"});
            // const label = "A line comment.";
            /* {title:"A block comment."} */
            const r=/{name:"Not a name."}/;
            const x = { image:"Picture of a horse.", video:"A horse running fast.", prompt:"Close-up of a horse.",
                response:"internal", id:"responseId", code:"foo", name:"assets/cards/ace.webp",
                password:"Don't share this sentence.", config:{title:"Private configuration."},
                inputs:{text:"Only for a visual workflow."}, camera:{description:'Pan left.'},
                label:"https://example.invalid/token", text:"api_key=not-a-key", title:"user@example.invalid",
                description:"C:\\folder\\configuration.json", name:"event_alpha", log:"Already 中文",
                words:"{#0} {#1}", prompt:{name:"Nested prompt"}, label:"{#0}px" };
            const sketch = "(painted room:1.3), portrait";
            const angled = { lastFrame: "Return to an empty hall.", promptData: { text: "Muted colors." } };
            const labels = { text: "(max-width:1599px)" };
            console.log("Diagnostic information.");
            localStorage.setItem("private", "This is a private note.");
            fetch("https://example.invalid",{body:"A private request message."});
            </script><noscript>Enable JavaScript</noscript><!-- Internal comment --></body></html>
            """);
        Assert.Equal(new[] { "Inventory" }, catalog.Texts);
    }

    [Fact]
    public void TavernReadsOnlyLinkedGameFilesAndPermittedEventAreas()
    {
        FileAt("game.js", "node.textContent = 'Return home';");
        FileAt("content.js", "const options=[{label:'Invest', description:'Add a room.'}];");
        FileAt("business.js", "node.innerText = 'Sell goods';");
        FileAt("events/jobs/delivery.js", "const line = {them: 'Hello there!', you:'Welcome back!'};");
        FileAt("events/characters/mia.js", "const line = {say: 'Are you free?'};");
        FileAt("events/patrons/visitor.js", "const line = {bard: 'Let us sing!'};");
        FileAt("events/intro.js", "const line = {log: 'The room goes quiet.'};");
        foreach (var other in new[] { "zh-render.js", "patrons.js", "events/_unused.js", "events/old.bak.js",
                     "lib/content.js", "server.js", "events/backup.js", "events/jobs/delivery_copy.js",
                     "events/server.js", "events/patrons/config.js", "backup/game.js", "events/backup/temp.js", "ComfyUI/events.js" })
            FileAt(other, "{text:'Not part of the game.'}");
        var catalog = ReadPage(TavernPage);
        Assert.True(catalog.Tavern);
        Assert.Empty(catalog.Chinese);
        Assert.Equal(new[] { "Old Inn", "Open inventory", "Items & gold", "Player name", "Notes", "Invest",
            "Add a room.", "Sell goods", "Return home", "The room goes quiet.", "Are you free?", "Hello there!",
            "Welcome back!", "Let us sing!" }, catalog.Texts);
    }

    [Fact]
    public void TavernReusesOnlyChineseWithTheSamePlaceholders()
    {
        FileAt("content.js", "const label = 'Invest';");
        FileAt("zh-data.js", """
            window.TavernWords = {
              "Invest": "投资", "Unknown event": "未知事件",
              "Pay {#0} for {#1}": "为{#1}支付{#0}", "A {name}": "{name}的物品",
              "Missing {#0} {#1}": "缺少{#1}", "Duplicate {#0}": "重复{#0}{#0}",
              "Lost {name}": "丢失", "Untranslated": "Untranslated",
              "已有中文": "Existing Chinese", "key_{#0}_id":"编号", "asset.png":"图片",
              "position:fixed;inset:0;": "样式", "wide shot,": "镜头"
            };
            """);
        var catalog = ReadPage(TavernPage);
        Assert.Equal(4, catalog.Chinese.Count);
        Assert.Equal("为{#1}支付{#0}", catalog.Chinese["Pay {#0} for {#1}"]);
        Assert.Equal("{name}的物品", catalog.Chinese["A {name}"]);
        Assert.Equal("未知事件", catalog.Chinese["Unknown event"]);
        Assert.Equal("投资", catalog.Chinese["Invest"]);
        Assert.Single(catalog.Texts, text => text == "Invest");
        foreach (var key in new[] { "Missing {#0} {#1}", "Duplicate {#0}", "Lost {name}", "Untranslated" })
            Assert.Contains(key, catalog.Texts);
        foreach (var key in new[] { "已有中文", "key_{#0}_id", "asset.png", "position:fixed;inset:0;", "wide shot," })
            Assert.DoesNotContain(key, catalog.Texts);
    }

    [Theory]
    [InlineData("window.TavernWords = {broken};")]
    [InlineData("window.TavernWords = {\"Inject\":\"注入\"}; doSomething();")]
    [InlineData("readPassword(); window.TavernWords = {\"Inject\":\"注入\"};")]
    public void InvalidOptionalDictionaryDoesNotRunScriptOrPreventEnglishScan(string script)
    {
        FileAt("zh-data.js", script);
        var catalog = ReadPage(TavernPage);
        Assert.Empty(catalog.Chinese);
        Assert.Contains("Open inventory", catalog.Texts);
        Assert.DoesNotContain("Inject", catalog.Texts);
    }

    [Fact]
    public void CancelsBeforeOpeningEntry()
    {
        Assert.Throws<OperationCanceledException>(() => WebGameCatalog.Read("unused.html", new CancellationToken(true)));
    }
}
