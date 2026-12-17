using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using TranslatorLab.Adapters;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorRenPyProjectTests : IDisposable, ITextAdapter
{
    [Fact]
    public async Task ScreenBranchesReachLiveAnchorsAndStandalonePackWithoutPrivateValues()
    {
        File.WriteAllText(script,"""
            screen navigation():
                text"Account status" style "secret"
                textbutton ("Lock the door" if state.mode == "internal" else "Unlock the door") action Function(callback, "private")
                label (_("Morning news") if not night else
                    _("Evening news"))
                textbutton ("English" if ready else "German") action Language("hidden")
                text"Bad fragment" + other
                text "Bad branch" if ready else "Bad fallback"
                text ("Prefix" + who if ready else "Other")
                text ("Incomplete" if check("hidden") else "Fallback")
                textbutton ("Save" if flag else "Load") action ShowMenu("save")
            """);
        string[] expected=["Account status","Lock the door","Unlock the door","Morning news","Evening news","Save","Load"];
        var rows=new List<CatalogEntry>();
        new GameTextCatalogScanner().ScanRenPy(project,game,rows,default);
        Assert.Equal(expected,rows.Select(r=>r.Text));
        Assert.Equal(new[]{"ui","menu","menu","ui","ui","menu","menu"},rows.Select(r=>r.Kind));
        Assert.Equal("line:5",rows[4].Node);
        Assert.Equal(expected.Length,await Run());
        Assert.Equal(expected.Order(),CreatorReview.Load(output,default).Rows.Select(r=>r.Original).Order());
        Assert.Contains(sent,s=>s.Contains("Save"));
        Assert.Contains(sent,s=>s.Contains("Load"));
    }

    [Fact]
    public void OnlyScreenKeywordsCanTouchQuotesAndTabsInLiteralsArePreserved()
    {
        using var reader=new StringReader("screen\tpanel():\n    text\t\"Your\tname\"\n    tooltip\"More details\"\n    textbutton\"Try again\"action Return()\n    text\"Score\" + value\n    text_other\"Hidden\"\nlabel demo:\n    text\"Hidden\"");
        var rows=new List<string>();
        RenPySourceReader.Scan(reader.ReadLine,"fixture",default,(s,_,_,_)=>rows.Add(s));
        Assert.Equal(new[]{"Your\tname","More details","Try again"},rows);
    }

    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("creator-project-");
    private readonly string project, game, script, output, fonts;
    private readonly List<string> sent=[];
    public CreatorRenPyProjectTests()
    {
        project=root.CreateSubdirectory("work").FullName;
        game=root.CreateSubdirectory("work/game").FullName;
        script=Path.Combine(game,"script.rpy");
        output=Path.Combine(root.FullName,"result.zip");
        fonts=root.CreateSubdirectory("fonts").FullName;
        File.WriteAllText(Path.Combine(fonts,"NotoSansCJKsc-Regular.otf"),"OTTO-synthetic-font-fixture");
        File.WriteAllText(Path.Combine(fonts,"OFL.txt"),"SIL OPEN FONT LICENSE\nSynthetic test license fixture, not a real font distribution.\n");
    }
    [Fact]
    public async Task AnimationFilesAndExpressionsStayOutWhileInlineImagesSurviveTheZip()
    {
        File.WriteAllText(script,""""
            image rain:
                "rain01.png"
                pause 0.1
                "rain02.png"
            transform slide:
                "unused.png"
            screen status():
                text "Score: " + str(points)
                text _("Balance") + currency
            label start:
                show hero:
                    "animation.png"
                e """Your reward:
                    {image=coins.png} [amount]"""
            """");
        Assert.Equal(1,await Run());
        var request=Assert.Single(sent);
        Assert.DoesNotContain("coins.png",request);
        Assert.DoesNotContain("amount",request);
        var row=Assert.Single(CreatorReview.Load(output,default).Rows);
        Assert.Equal("Your reward: {image=coins.png} [amount]",row.Original);
        Assert.Contains("{image=coins.png} [amount]",row.Value);
    }

    [Fact]
    public async Task UnclosedBlockDoesNotExposeItsQuotedContents()
    {
        File.WriteAllText(script,"label start:\n    \"Good morning.\"\n    $ x = (\n        \"internal\"\n");
        var scan=await CreatorRenPy.ScanProjectAsync(project,default);
        Assert.Equal("Good morning.",Assert.Single(scan.Lines.Keys));
    }

    [Fact]
    public async Task MonologuesRespectParagraphsEscapesAndNestedModes()
    {
        File.WriteAllText(script,""""
            label start:
                e happy """
                    First   sentence
                    continues here.

                    Second [name]!
                """ with dissolve
                if ready:
                    rpy monologue single
                    '''One
                    Two'''
                """Three
                Four"""
                rpy monologue none
                """Five
                Six"""
                r"""Seven  raw\n"""
            """");
        var scan=await CreatorRenPy.ScanProjectAsync(project,default);
        Assert.Equal(new[]{"First sentence continues here.","Second [name]!","One","Two","Three Four","Five\nSix",@"Seven  raw\n"},scan.Lines.Keys);
        Assert.EndsWith(":2",scan.Lines["Second [name]!"]);
    }

    [Fact]
    public async Task ContinuationsAndCommentsDoNotLeakConfigOrHideFollowingLines()
    {
        File.WriteAllText(script,""""
            define assets = (
                "private.png",  # ''' [
                "private secret"
            )
            default options = {
                "private_key":
                    "private value"
            }
            label start:
                $ token = (
                    "private password"
                )
                python:
                    code = """
            "private multiline"
            """
                e "First # ]    line
                    second line."  # """
                "He said \"Hi\"." # (
                "A speaker" "Welcome."
                `Backtick text`
                r"Literal  backslash\n"
                "Still visible."
            screen controls():
                textbutton _("Go") action ShowMenu(
                    "internal"
                )
                textbutton "Deutsch" action Language(
                    "german"
                )
            """");
        var scan=await CreatorRenPy.ScanProjectAsync(project,default);
        Assert.Equal(new[]{"First # ] line second line.","He said \"Hi\".","Welcome.","Backtick text",@"Literal  backslash\n","Still visible.","Go"},scan.Lines.Keys);
    }

    [Fact]
    public async Task WhitespaceDialogueDoesNotEnterTheProject()
    {
        File.WriteAllText(script,"label start:\n    \" \"\n    \"Welcome home!\"\n");
        var scan=await CreatorRenPy.ScanProjectAsync(project,default);
        Assert.Equal("Welcome home!",Assert.Single(scan.Lines.Keys));
    }
    public void Dispose()=>root.Delete(true);
    public Task<string> TranslateAsync(string text,string from,string to,CancellationToken token)
    {
        sent.Add(text);
        return Task.FromResult(text.Contains("__RPT_")?"译文"+text:"译文"+sent.Count);
    }
    [Fact]
    public async Task ExactNativeKeysSurviveDraftAndReview()
    {
        File.WriteAllText(script,"""
            label start:
                "Continue"
                " Continue"
                "Continue "
                "  Continue  "
                "Go  home"
                "Go \ home"
                "Hello \[player\] \{test} \% done."
                "Play \u0041gain"
            """);
        Assert.Equal(8,await Run());
        var first=CreatorReview.Load(output,default);
        var originals=first.Rows.Select(row=>row.Original).ToArray();
        foreach(var text in new[]{"Continue"," Continue","Continue "," Continue ","Go home","Go  home","Hello [[player] {{test} %% done.","Play Again"})
            Assert.Contains(text,originals);
        Assert.All(first.Rows,row=>Assert.Equal(row.Original.StartsWith(' '),row.Value.StartsWith(' ')));
        Assert.All(first.Rows,row=>Assert.Equal(row.Original.EndsWith(' '),row.Value.EndsWith(' ')));
        first.Rows.Single(row=>row.Original=="Continue ").Value="再  来 ";
        var edited=Path.Combine(root.FullName,"edited.zip");
        await first.SaveAsync(edited,default,fonts);
        var reviewed=CreatorReview.Load(edited,default);
        Assert.Equal(originals,reviewed.Rows.Select(row=>row.Original));
        Assert.Equal("再  来 ",reviewed.Rows.Single(row=>row.Original=="Continue ").Value);
        using var zip=ZipFile.OpenRead(edited);
        using var reader=new StreamReader(zip.Entries.Single(x=>x.Name=="strings.rpy").Open());
        Assert.DoesNotContain("Go  home",reader.ReadToEnd());
    }
    [Theory]
    [InlineData(@"A    B", "A B")]
    [InlineData(@"A \ \ B", "A   B")]
    [InlineData(@"A\u0009B", "A\tB")]
    [InlineData(@"A\\tB", @"A\tB")]
    [InlineData(@"A\% \[x] \{y}", "A%% [[x] {{y}")]
    [InlineData(@"A\u0000B",null)]
    [InlineData(@"A\ud800B",null)]
    [InlineData(@"A\u",null)]
    public void ProjectLiteralMatchesRenPyWhitespaceAndEscapeRules(string literal,string? expected) =>
        Assert.Equal(expected,CreatorRenPy.Unquote(literal));

    [Fact]
    public void ExactTablePreservesLiteralBackslashesAndActualTab()
    {
        // A literal backslash command must never be substituted for a tab.
        Assert.Throws<InvalidDataException>(()=>RenPyNativeTranslationStore.CreatorTable("en","zh-CN",
            "live_translator_schinese",new Dictionary<string,string>{{"a\tb",@"a\tb"}},default));
        var pairs=new Dictionary<string,string>{{"a\tb","甲\t乙  😀"},{"a\\tb",@"甲\tb"}};
        var bytes=RenPyNativeTranslationStore.CreatorTable("en","zh-CN","live_translator_schinese",pairs,default);
        var lines=Encoding.UTF8.GetString(bytes).Split('\n').Where(x=>x.StartsWith("    ")).ToArray();
        Assert.Equal(4,lines.Length);
        for(int i=0;i<4;i+=2)
        {
            var k=CreatorRenPy.Unquote(lines[i][9..^1])!;
            var v=CreatorRenPy.Unquote(lines[i+1][9..^1]);
            Assert.Equal(pairs[k],v);
            Assert.Equal(k,RenPyNativeTranslationStore.ReadString(lines[i][8..],i));
            Assert.Equal(v,RenPyNativeTranslationStore.ReadString(lines[i+1][8..],i+1));
        }
    }
    [Fact]
    public async Task OnlyProvenSystemButtonsBypassModelAndKeepFormatting()
    {
        File.WriteAllText(script,"""
            screen navigation():
                textbutton _("Load") action ShowMenu("load")
                textbutton "{b}Save{/b}" action ShowMenu("save")
                textbutton "Settings" action ShowMenu("preferences")
                textbutton "Continue" action Jump("chapter")
            screen inventory():
                textbutton "Back" action Return()
            label start:
                "Load the wagon before sunset."
                menu:
                    "New Game":
                        pass
            """);
        Assert.Equal(7,await Run());
        Assert.Equal(new[]{"Continue","Back","Load the wagon before sunset.","New Game"},sent);
        var rows=CreatorReview.Load(output,default).Rows.ToDictionary(row=>row.Original,row=>row.Value);
        Assert.Equal("读取存档",rows["Load"]);
        Assert.Equal("{b}存档{/b}",rows["{b}Save{/b}"]);
        Assert.Equal("设置",rows["Settings"]);
    }

    [Fact]
    public async Task MixedStoryAndButtonKeysNeverReceiveFixedTranslationsInEitherOrder()
    {
        File.WriteAllText(script,"""
            label before:
                "Save"
            screen quick_menu():
                textbutton "Save" action QuickSave()
                textbutton "Load" action QuickLoad()
            label after:
                "Load"
            """);
        Assert.Equal(2,await Run());
        Assert.Equal(new[]{"Save","Load"},sent);
    }

    [Fact]
    public async Task RebuildingKeepsReviewedButtonOverBuiltInDictionary()
    {
        File.WriteAllText(script,"screen navigation():\n    textbutton \"Load\" action ShowMenu(\"load\")\n");
        Assert.Equal(1,await Run());
        Assert.Empty(sent);
        var review=CreatorReview.Load(output,default);
        review.Rows[0].Value="载入进度";
        string edited=Path.Combine(root.FullName,"edited.zip");
        await review.SaveAsync(edited,default,fonts);
        string updated=Path.Combine(root.FullName,"updated.zip");
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"Library");
        await CreatorExport.RunAsync(CreatorFormat.RenPyProject,project,updated,
            new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},"test",new ApiTranslationProvider(this),null,default,fonts,edited);
        Assert.Equal("载入进度",CreatorReview.Load(updated,default).Rows[0].Value);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task PreviouslyAutomaticButtonCannotLeakIntoNewStoryAfterReviewRoundTrip()
    {
        File.WriteAllText(script,"screen navigation():\n    textbutton \"Save\" action ShowMenu(\"save\")\n");
        Assert.Equal(1,await Run());
        Assert.Empty(sent);
        var review=CreatorReview.Load(output,default);
        Assert.True(Assert.Single(review.Rows).AutomaticMenu);
        string previous=Path.Combine(root.FullName,"previous.zip");
        await review.SaveAsync(previous,default,fonts);
        File.AppendAllText(script,"label story:\n    \"Save\"\n");
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"Library");
        var updated=Path.Combine(root.FullName,"new.zip");
        await CreatorExport.RunAsync(CreatorFormat.RenPyProject,project,updated,
            new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},"test",new ApiTranslationProvider(this),null,default,fonts,previous);
        Assert.Equal("Save",Assert.Single(sent));
        Assert.False(Assert.Single(CreatorReview.Load(updated,default).Rows).AutomaticMenu);
    }

    [Fact]
    public async Task CompactSayStatementsReachLiveAnchorsAndOfflineLanguageTable()
    {
        File.WriteAllText(script,""""
            label intro:
                mc"Open the gate."
                b sad"Not yet."with flash
                friend @ happy"Look at the sky!" (image="Private art") with Fade(.2, .1, .2)
                if possible:
                    npc.voice"Meet me tomorrow."
                f"Good morning."
                narrator "Wait."with dissolve
                hero"Keep [name] here."
                hero"Incomplete" + secret
                show expression"Hidden sprite"
                voice"private.mp3"
                $ user = f"Private {secret}"
                python:
                    b"private bytes"
                    f"private value"
            screen preferences():
                secret"Private setting"
                textbutton"Load" action ShowMenu("load")
            init python:
                title"Private code"
            """");
        string[] expected=["Open the gate.","Not yet.","Look at the sky!","Meet me tomorrow.",
            "Good morning.","Wait.","Keep [name] here.","Load"];
        var live=new List<CatalogEntry>();
        new GameTextCatalogScanner().ScanRenPy(project,game,live,default);
        Assert.Equal(expected,live.Select(r=>r.Text));
        Assert.All(live.Take(7),r=>Assert.Equal("dialogue",r.Kind));
        Assert.Equal("line:6",live[3].Node);
        var scan=await CreatorRenPy.ScanProjectAsync(project,default);
        Assert.Equal(expected,scan.Lines.Keys);
        Assert.Equal(expected.Length,await Run());
        var rows=CreatorReview.Load(output,default).Rows;
        Assert.Equal(expected.Order(),rows.Select(r=>r.Original).Order());
        Assert.DoesNotContain(sent,s=>s.Contains("Private") || s.Contains("secret"));
    }

    [Fact]
    public void CompactSaySupportsFlatAndNestedLabelsWithoutReadingPythonOrAssets()
    {
        using var reader=new StringReader("""
            unknown"global"
            label start:
                image sprite:
                    anchor"asset"
                if test:
                    e"Welcome"
                play music"track.ogg"
                call screen"private"
                $ x = "private"
                text"style"
                n"bad"with code + arg
                label nested:
                e"After the nested label"
            b"After the outer label"
            init python:
                f"not a story"
            unrelated"after initialization"
            """);
        var rows=new List<string>();
        RenPySourceReader.Scan(reader.ReadLine,"test",default,(s,_,_,_)=>rows.Add(s));
        Assert.Equal(new[]{"Welcome","After the nested label","After the outer label"},rows);
    }

    private const string TabHeader="Identifier\tCharacter\tDialogue\tFilename\tLine Number\tRen'Py Script\n";
    private Task<int> ImportTable(string path,string zip,string? previous=null)
    {
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"Library");
        return CreatorExport.RunAsync(CreatorFormat.RenPyDialogue,path,zip,
            new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},Guid.NewGuid().ToString(),
            new ApiTranslationProvider(this),null,default,fonts,previous);
    }

    [Fact]
    public async Task SdkTabOnlyUsesDialogueAndReusesPreviousNativeZip()
    {
        string path=Path.Combine(project,"dialogue.tab");
        File.WriteAllText(path,TabHeader+
            "secret\tsecret\tWelcome [name]!\tsecret.rpy\t3\tsecret\n"+
            "\t\tSave\tsecret.rpy\t4\n"+
            "<menu caption>\t\tWhich road?\tsecret.rpy\t5\tsecret\n"+
            "secret\tsecret\tWhich road?\tsecret.rpy\t7\tsecret\n",Encoding.UTF8);
        Assert.Equal(3,await ImportTable(path,output));
        Assert.Contains("Save",sent);
        Assert.DoesNotContain(sent,v=>v.Contains("secret") || v.Contains("name"));
        var table=CreatorReview.Load(output,default);
        Assert.Equal(3,table.Rows.Count);
        Assert.Contains(table.Rows,r=>r.Original=="Welcome [name]!" && r.Value.Contains("[name]"));
        Assert.DoesNotContain(table.Rows,r=>r.AutomaticMenu);
        sent.Clear();
        Assert.Equal(3,await ImportTable(path,Path.Combine(root.FullName,"again.zip"),output));
        Assert.Empty(sent);
    }

    [Fact]
    public async Task OlderSdkFiveColumnTableContainsDialogueAndStrings()
    {
        string path=Path.Combine(project,"dialogue.tab");
        File.WriteAllText(path,"Identifier\tCharacter\tDialogue\tFilename\tLine Number\r\n"+
            "id\twho\tOpen the door\tfile\t1\r\n\t\tLeave\tfile\t2\r\n");
        var scan=await CreatorRenPy.ScanDialogueAsync(path,default);
        Assert.Equal(new[]{"Open the door","Leave"},scan.Lines.Keys);
    }

    [Fact]
    public async Task SdkTabDecodesEscapedLinesOnceAndLeavesRawCaptionsAlone()
    {
        string path=Path.Combine(project,"dialogue.tab");
        File.WriteAllText(path,TabHeader+"id\t\tFirst\\nNext\\tEnd\\\\new\tfile\t3\tcode\n"+
            "<menu caption>\t\tPath\\new\tfile\t5\tcode\n");
        var scan=await CreatorRenPy.ScanDialogueAsync(path,default);
        Assert.Contains("First\nNext\tEnd\\new",scan.Lines.Keys);
        Assert.Contains("Path\\new",scan.Lines.Keys);
    }

    [Theory]
    [InlineData("bad")]
    [InlineData("id\twho\tInvalid\\z\tfile\t1")]
    [InlineData("id\twho\tHello\tfile\tbad")]
    public async Task InvalidSdkRowAbortsBeforeFirstRequest(string bad)
    {
        string path=Path.Combine(project,"dialogue.tab");
        File.WriteAllText(path,TabHeader+"id\tname\tHello\tfile\t12\tcode\n"+bad);
        await Assert.ThrowsAsync<InvalidDataException>(()=>ImportTable(path,output));
        Assert.Empty(sent);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void ReusePickerIncludesBothOfflineUnityModesAndSdkTable()
    {
        Assert.True(CreatorExport.SupportsReuse(CreatorFormat.UnityCaptions));
        Assert.True(CreatorExport.SupportsReuse(CreatorFormat.UnityMono));
        Assert.True(CreatorExport.SupportsReuse(CreatorFormat.RenPyDialogue));
        Assert.False(CreatorExport.SupportsReuse(CreatorFormat.RenPy));
    }

    private Task<int> Run(CancellationToken token=default)
    {
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"Library");
        return CreatorExport.RunAsync(CreatorFormat.RenPyProject,project,output,
            new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},"test",new ApiTranslationProvider(this),null,token,fonts);
    }
    [Fact]
    public async Task DirectSourceIncludesDialogueChoiceAndScreenButNeverPythonOrSaves()
    {
        const string content="""
            define e = Character("Private")
            init -2 python:
                value = (
                    "Private token"
                )
            label start:
                $ token = "hidden"
                e happy "Welcome!"
                "Amy" "Good morning."
                'Good morning.'
                menu:
                    "Leave" if ready:
                        return
            screen controls():
                textbutton _("Options") action ShowMenu("Private menu")
                text "Preferences" style "private_style"
                id "window"
                style_prefix "navigation"
                variant "small"
                textbutton "Deutsch" action Language("german")
            style button:
                font "special.ttf"
            testcase intro:
                click "Invisible test step"
            testsuite global:
                before testcase:
                    assert "internal assertion"
            """;
        File.WriteAllText(script,content);
        foreach(var dir in new[]{"tl/old","saves","cache"})
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(game,dir)).FullName,"skip.rpy"),"\"private\"");
        string[] Files()=>Directory.GetFiles(project,"*",SearchOption.AllDirectories).Order().ToArray();
        var files=Files();
        Assert.Equal(5,await Run());
        Assert.Equal(new[]{"Welcome!","Good morning.","Leave","Options","Preferences"},sent);
        Assert.Equal(files,Files());
        Assert.Equal(content,File.ReadAllText(script));
        using var zip=ZipFile.OpenRead(output);
        string Read(string name)
        {
            using var reader=new StreamReader(zip.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }
        Assert.Contains("ctrl_shift_K_l",Read("game/zz_translatorlab_switch.rpy"));
        Assert.Contains("Leave",Read("TranslatorLAB-report.txt"));
        Assert.Contains("译文",Read("game/tl/live_translator_schinese/live_translator/strings.rpy"));
        Assert.DoesNotContain(zip.Entries,e=>e.Name=="script.rpy");
        var sums=Read("SHA256SUMS.txt");
        foreach(var entry in zip.Entries.Where(e=>e.Name!="SHA256SUMS.txt"))
        {
            using var stream=entry.Open();
            Assert.Contains(Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()+"  "+entry.FullName,sums);
        }
    }
    [Fact]
    public async Task NoExecutableOrArchiveFallback()
    {
        File.WriteAllText(Path.Combine(game,"archive.rpa"),"not a script");
        File.WriteAllText(script,"init python:\n    \"never\"\n");
        await Assert.ThrowsAsync<InvalidDataException>(()=>Run());
        Assert.Empty(sent);
        Assert.False(File.Exists(output));
    }
    [Fact]
    public async Task CancelLeavesNoPackage()
    {
        File.WriteAllText(script,"\"Welcome!\"");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Run(new CancellationToken(true)));
        Assert.Empty(sent);
        Assert.False(File.Exists(output));
    }
}
