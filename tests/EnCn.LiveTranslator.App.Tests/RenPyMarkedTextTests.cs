using System.IO.Compression;
using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RenPyMarkedTextTests
{
    [Fact]
    public void ScreenOverlaysRowsAndInitScreensIgnoreActionData()
    {
        using var input=new StringReader("""
            init 1 screen gallery():
                imagebutton:
                    idle Fixed(Solid("private image"),
                        Text(_("Play again"), style="hidden style"))
                    action Confirm(
                        "Try again?\nCheck your progress.", Jump("internal"))
                on "show" action [Function(notify, message=msg, title=_("Quest log"), token=_("Private token"))]
                for cat, heat in ((_("First label"), 2), (_("Next label"), 3)):
                    text cat
                for line in ((_("Only label"),), (_("Last label"), _("Internal value"))):
                    text line
                for line in (call(secret, (_("Private callback"), 2)),):
                    text line
                textbutton "English" action Language(None)
                text _("A  B\nC")
            image notice:
                contains:
                    Text(_("No preview"), style="internal")
            label start:
                "A  B"
            """);
        var rows=new List<(string Text,int Line)>();
        RenPySourceReader.Scan(input.ReadLine,"test",default,(text,_,_,line)=>rows.Add((text,line)));
        Assert.Equal(new[]{"Play again","Try again?\nCheck your progress.","Quest log","First label","Next label",
            "Only label","Last label","A  B\nC","No preview","A B"},rows.Select(x=>x.Text));
        Assert.Equal(new[]{4,6,7,8,8,10,10,15,18,20},rows.Select(x=>x.Line));
    }

    private const string Code = """"
        # title=_("Comment only")
        state = """title=_("Quoted program")"""
        create(title=_("Hidden garden"), description=__("Find the key."),
            password=_("Private field"), path=_("image.png"),callback="Private function")
        renpy.notify(_("Welcome home!"))
        options = [(_("Start again"), "restart"), (_("Take a break"), private_function)]
        message = _("Partial phrase") + secret
        text = _(f"Not static {name}")
        title = _("https://example.com/")
        unused = _("Do not translate")
        caption = _("Line one\nLine two")
        """";
    private static readonly string[] Expected=["Hidden garden","Find the key.","Welcome home!","Start again","Take a break","Line one\nLine two"];

    private const string Prompts = """
        renpy.notify("Your map has been updated.")
        name = renpy.input(
            "What is your name?", default="Private player name")
        Confirm(_("Leave this area?"), Jump("Internal destination"))
        Notify ("Found the key!")
        renpy.notify("Partial message " + secret)
        renpy.input(f"Enter {name}", "Private data")
        renpy.input(prompt_variable, default="Private default name")
        Confirm(question, Function(callback, title=_("Private callback title")))
        renpy.input(_("Incomplete prompt") % user)
        other.Confirm("Not an engine action")
        foo . Notify("Not an engine notification")
        myNotify("Not an engine message")
        # Notify("Disabled alert")
        """;
    private static readonly string[] Alerts=["Your map has been updated.","What is your name?","Leave this area?","Found the key!"];

    [Fact]
    public void DisplayCallsPreserveArgumentLinesAndExcludeControlData()
    {
        using var input=new StringReader("init python:\n    "+Prompts.Replace("\n","\n    "));
        var rows=new List<(string Text,int Line)>();
        RenPySourceReader.Scan(input.ReadLine,"test",default,(text,kind,_,line)=>{
            Assert.Equal("ui",kind);
            rows.Add((text,line));
        });
        Assert.Equal(Alerts,rows.Select(r=>r.Text));
        Assert.Equal(new[]{2,4,5,6},rows.Select(r=>r.Line));
    }

    [Fact]
    public void ScreenActionAndLabelBothSurvive()
    {
        using var input=new StringReader("""
            screen map():
                textbutton "Open map" action [Notify(_("Loading map")), Function(test, "Internal function data")]
                imagebutton action Confirm("Return home?", Jump("Private label"))
            label start:
                $ renpy.notify("The journey begins.")
            """);
        var rows=new List<string>();
        RenPySourceReader.Scan(input.ReadLine,"test",default,(text,_,_,_)=>rows.Add(text));
        Assert.Equal(new[]{"Loading map","Open map","Return home?","The journey begins."},rows);
    }

    [Theory]
    [InlineData(88)]
    [InlineData(141)]
    public void CompiledDisplayCallsDoNotLeakDefaultsOrActions(int opcode)
    {
        var data=Payload(Prompts,(byte)opcode);
        Assert.Equal(Alerts,RenPyCompiledDialogue.Read(data,default));
        var root=Directory.CreateTempSubdirectory("prompts-");
        try
        {
            var game=root.CreateSubdirectory("game");
            using(var file=File.Create(Path.Combine(game.FullName,"example.rpyc")))
            using(var zip=new ZLibStream(file,CompressionLevel.Fastest))zip.Write(data);
            var entries=new List<CatalogEntry>();
            new GameTextCatalogScanner().ScanRenPy(root.FullName,game.FullName,entries,default);
            Assert.Equal(Alerts,entries.Select(e=>e.Text));
        }
        finally{root.Delete(true);}
    }

    [Theory]
    [InlineData("renpy.input(variable, default=\"Private player name\")", "")]
    [InlineData("renpy.input(\"Choose a name.\", \"Private player name\")", "Choose a name.")]
    [InlineData("Confirm(\"Go?\", Function(callback, title=_(\"Private title\")))", "Go?")]
    [InlineData("entry(text=\"Bring a map.\", action=Notify(\"Found the key!\"))", "Bring a map.|Found the key!")]
    [InlineData("Notify(\"Prefix \" + private_variable)", "")]
    public void ShortCompiledPromptsKeepSiblingsButNotDefaults(string code,string expected)
    {
        var root=Directory.CreateTempSubdirectory("alerts-");
        try
        {
            var game=root.CreateSubdirectory("game");
            using(var file=File.Create(Path.Combine(game.FullName,"example.rpyc")))
            using(var zip=new ZLibStream(file,CompressionLevel.Fastest))zip.Write(Payload(code,(byte)'X'));
            var entries=new List<CatalogEntry>();
            new GameTextCatalogScanner().ScanRenPy(root.FullName,game.FullName,entries,default);
            Assert.Equal(expected,string.Join("|",entries.Select(e=>e.Text).Order()));
        }
        finally{root.Delete(true);}
    }

    [Fact]
    public void KeywordPromptAfterActionsSurvivesWithoutTheirPrivateMessages()
    {
        const string code="""
            Confirm(yes=[Function(test, prompt=_("Private action argument")), Return()], prompt=_("Really leave?"))
            renpy.input(default="Private name", prompt="Enter a name.")
            Notify(message="Completed!")
            renpy.notify(message=__("New mail."))
            Confirm(yes=test, prompt="Incomplete " + value)
            renpy.input(message="Wrong parameter")
            """;
        string[] expected=["Really leave?","Enter a name.","Completed!","New mail."];
        Assert.Equal(expected,RenPyCompiledDialogue.Read(Payload(code,(byte)'X'),default));
        using var reader=new StringReader("init python:\n    "+code.Replace("\n","\n    "));
        var rows=new List<string>();
        RenPySourceReader.Scan(reader.ReadLine,"test",default,(text,_,_,_)=>rows.Add(text));
        Assert.Equal(expected,rows);
    }

    [Fact]
    public void SayOnlyTakesTheStaticSpokenArgument()
    {
        const string code="""
            renpy.say(None, _("Wait for me!"), callback="private")
            renpy.say(store.alice, "Here I am.")
            renpy.say("Hidden speaker", "Open the door.")
            renpy.say(what=_("Please hurry!"), who="Hidden speaker")
            renpy.say(None, "Partial " + name)
            renpy.say(None, _("Partial %s") % name)
            renpy.say(None, f"Welcome {name}")
            renpy.say(None, dynamic, _("Private extra"))
            foo.renpy.say(None, "Wrong receiver")
            """;
        string[] expected=["Wait for me!","Here I am.","Open the door.","Please hurry!"];
        Assert.Equal(expected,RenPyCompiledDialogue.Read(Payload(code,(byte)'X'),default));
        using var reader=new StringReader("init python:\n    "+code.Replace("\n","\n    ")+"\n$renpy.say(None, \"Save\")");
        var rows=new List<string>();
        RenPySourceReader.Scan(reader.ReadLine,"fixture",default,(s,kind,_,_)=>{
            Assert.Equal("dialogue",kind);
            rows.Add(s);
        });
        Assert.Equal(expected.Append("Save"),rows);
    }

    [Fact]
    public void DisplayKeysNeverIncludeTransitionOrChoiceParameters()
    {
        using var reader=new StringReader("""
            e "See you tomorrow." (what_color="#ffff00", data={"a": [f(")")]}) with Dissolve(0.3)
            "The room went dark." with store.Fade(1, 2, 3, color="#000")
            menu:
                "Go home" (hint="private") if ready:
                    pass
            e "Broken brackets." (data=[1,2})
            e "Invalid suffix." (x) extra
            e "Arithmetic." with Fade(1) + other
            """);
        var rows=new List<string>();
        RenPySourceReader.Scan(reader.ReadLine,"fixture",default,(s,kind,_,_)=>rows.Add(kind+" "+s));
        Assert.Equal(new[]{"dialogue See you tomorrow.","dialogue The room went dark.","menu Go home"},rows);
    }

    [Fact]
    public void LiveCompiledSayIsDialogueEvenWhenItMatchesAMenuKey()
    {
        const string code="""
            renpy.say("Hidden speaker", _("Save"), callback="Private callback")
            renpy.say(None, "Wait for me!")
            renpy.notify("Mail arrived.")
            """;
        var root=Directory.CreateTempSubdirectory("spoken-");
        try
        {
            var game=root.CreateSubdirectory("game");
            using(var file=File.Create(Path.Combine(game.FullName,"example.rpyc")))
            using(var zip=new ZLibStream(file,CompressionLevel.Fastest))zip.Write(Payload(code,(byte)'X'));
            var entries=new List<CatalogEntry>();
            new GameTextCatalogScanner().ScanRenPy(root.FullName,game.FullName,entries,default);
            Assert.Equal(new[]{"dialogue Save","dialogue Wait for me!","ui Mail arrived."},
                entries.Select(e=>e.Kind+" "+e.Text));
        }
        finally{root.Delete(true);}
    }

    private static byte[] Payload(string code, byte op)
    {
        using var bytes=new MemoryStream();
        using var writer=new BinaryWriter(bytes);
        var encoded=Encoding.UTF8.GetBytes(code);
        writer.Write(new byte[]{0x80,4,op});
        if(op is 0x8d or 0x8e)writer.Write((long)encoded.Length);
        else writer.Write(encoded.Length);
        writer.Write(encoded);
        writer.Write((byte)'.');
        return bytes.ToArray();
    }

    [Fact]
    public void SourceStatementsRetainOnlyMarkedDisplayArguments()
    {
        using var reader=new StringReader("init python:\n    "+Code.Replace("\n","\n    "));
        var rows=new List<string>();
        RenPySourceReader.Scan(reader.ReadLine,"test",default,(text,kind,_,_)=>{
            Assert.Equal("ui",kind);
            rows.Add(text);
        });
        Assert.Equal(Expected,rows);
    }

    [Theory]
    [InlineData(88,0)]
    [InlineData(88,70000)]
    [InlineData(141,70000)]
    public void CompiledMarkersStayBoundedAndNeverSubmitCode(int op,int padding)
    {
        var data=Payload("#"+new string('a',padding)+"\n"+Code,(byte)op);
        Assert.Equal(Expected,RenPyCompiledDialogue.Read(data,default));
        var root=Directory.CreateTempSubdirectory("marked-");
        try
        {
            var game=root.CreateSubdirectory("game");
            using(var file=File.Create(Path.Combine(game.FullName,"example.rpyc")))
            using(var zip=new ZLibStream(file,CompressionLevel.Fastest))zip.Write(data);
            var scanner=new GameTextCatalogScanner();
            var entries=new List<CatalogEntry>();
            scanner.ScanRenPy(root.FullName,game.FullName,entries,default);
            Assert.Equal(Expected,entries.Select(e=>e.Text));
            Assert.All(entries,e=>Assert.Equal("compiled-marked",e.Context));
            Assert.Equal(padding>0?1:0,scanner.SkippedItemCount);
        }
        finally{root.Delete(true);}
    }

    [Fact]
    public void OpaqueOrOversizedDataCannotSupplyMarkers()
    {
        var code=new string(' ',70000)+Code;
        foreach(byte op in new byte[]{(byte)'T',(byte)'B',0x8e})
            Assert.Empty(RenPyCompiledDialogue.Read(Payload(code,op),default));
        Assert.Empty(RenPyCompiledDialogue.Read(Payload(new string(' ',1048576)+Code,(byte)'X'),default));
    }

    [Fact]
    public void RepeatedFieldsKeepPhysicalLineNumbersAndCollapseOnlySameLineDuplicates()
    {
        var rows=new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines([
            "init python:",
            "    items = [",
            "        Row(title=_(\"Try again\"), description=_(\"Try again\")),",
            "        Row(title=_(\"Try again\"))",
            "    ]"],"game/panel.rpy","test",rows,default);
        Assert.Equal(new[]{"line:3","line:4"},rows.Select(row=>row.Node));
        var index=new CatalogSourceBatchIndex(rows);
        Assert.True(index.TryResolveAnchor("ui","Try again","panel.rpy:4",out var anchor));
        Assert.Equal(1,anchor.Ordinal);
    }

    [Fact]
    public void ShortCompiledRecordRetainsPlainDisplayFieldsAlongsideMarkedFields()
    {
        const string code="""
            entry(name=_("North tower"), hint=_("Ring the bell."), text="Keep this sentence.",
                  password=_("Secret phrase"), callback="Private function")
            """;
        var root=Directory.CreateTempSubdirectory("mixed-");
        try
        {
            var game=root.CreateSubdirectory("game");
            using(var file=File.Create(Path.Combine(game.FullName,"example.rpyc")))
            using(var zip=new ZLibStream(file,CompressionLevel.Fastest))zip.Write(Payload(code,(byte)'X'));
            var entries=new List<CatalogEntry>();
            new GameTextCatalogScanner().ScanRenPy(root.FullName,game.FullName,entries,default);
            Assert.Equal(new[]{"Keep this sentence.","North tower","Ring the bell."},entries.Select(e=>e.Text).Order());
        }
        finally{root.Delete(true);}
    }

    [Fact]
    public void CompiledContainerHasAFiniteOutputLimit()
    {
        var lines=Enumerable.Range(1,5000).Select(i=>$"row(title=_(\"Quest {i}\"))");
        var rows=new List<string>();
        RenPySourceReader.ReadMarkedContainer(string.Join("\n",lines),default,rows.Add);
        Assert.Equal(4096,rows.Count);
        Assert.Equal("Quest 4096",rows.Last());
    }

    [Fact]
    public void ExtractionCanBeCancelled()
    {
        using var stop=new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(()=>RenPySourceReader.ReadMarkedContainer(Code,stop.Token,_=>{}));
    }
}
