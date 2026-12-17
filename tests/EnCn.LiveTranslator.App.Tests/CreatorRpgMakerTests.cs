using System.IO.Compression;
using System.Text.Json.Nodes;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorRpgMakerTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("rpg-export-");
    private string Root => Path.Combine(_temp.FullName, "project");
    private string Zip => Path.Combine(_temp.FullName, "export.zip");
    public void Dispose() => _temp.Delete(true);

    [Theory]
    [InlineData("data/")]
    [InlineData("www/data/")]
    public async Task QuestJournalOnlyRewritesVisibleFields(string data)
    {
        const string original="""
            [["internal"],{"id":1,"cat":2,"icon":12,"name":"Lost key","desc":"Find \\V[2] keys.",
            "steps":[["Check the door",true,3,4,false,"private()",true],
                     [" <unused> ",true,0,0,false,"internal",true],
                     ["wrong shape",true,0,0,false,123,true]],
            "rewards":[["internal",2,4,"secret"]],"extra":{"name":"private"}},
            {"id":9,"cat":2,"icon":1,"name":"wrong index","desc":"private","steps":[],"rewards":[]},
            {"id":3,"cat":2,"icon":1,"name":"<unused>","desc":"","steps":[],"rewards":[]}]
            """;
        var file=Write(data+"Quests.json",original);
        var calls=new List<string>();
        int changed=await CreatorRpgMaker.ExportAsync(Root,Zip,(text,_)=>{
            calls.Add(text);
            return Task.FromResult(text.ToUpperInvariant());
        },default);
        Assert.Equal(3,changed);
        Assert.Equal(new[]{"Lost key","Find","keys.","Check the door"},calls);
        Assert.Equal(original,File.ReadAllText(file));
        using var archive=ZipFile.OpenRead(Zip);
        var result=Read(archive,data+"Quests.json");
        var expected=JsonNode.Parse(original)!;
        expected[1]!["name"]="LOST KEY";
        expected[1]!["desc"]=@"FIND \V[2] KEYS.";
        expected[1]!["steps"]![0]![0]="CHECK THE DOOR";
        Assert.True(JsonNode.DeepEquals(expected,result));
    }

    [Theory]
    [InlineData("[null,{\"id\":1,\"id\":2}]")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{\"name\":\"Internal\"}")]
    [InlineData("[null,{\"id\":1,\"name\":\"Internal\",\"steps\":[]}]")]
    public async Task UnknownQuestFormatsCannotBlockDatabaseExport(string content)
    {
        Write("data/Quests.json",content);
        Write("data/Items.json","""[null,{"name":"Key"}]""");
        Assert.Equal(1,await CreatorRpgMaker.ExportAsync(Root,Zip,(text,_)=>{
            Assert.Equal("Key",text);
            return Task.FromResult("钥匙");
        },default));
        using var zip=ZipFile.OpenRead(Zip);
        Assert.Equal("data/Items.json",Assert.Single(zip.Entries).FullName);
    }

    [Fact]
    public async Task NarrationKeepsItsWaitAndBracketsInTheExport()
    {
        Write("data/Map001.json","""
            {"events":[{"pages":[{"list":[{"code":401,"parameters":["\\.[ Wait for me! ]"]}]}]}]}
            """);
        await Assert.ThrowsAsync<InvalidDataException>(()=>CreatorRpgMaker.ExportAsync(Root,Zip,
            (_,_)=>Task.FromResult("]新指令["),default));
        Assert.False(File.Exists(Zip));
        await CreatorRpgMaker.ExportAsync(Root,Zip,(input,_)=>{
            Assert.Equal("Wait for me!",input);
            return Task.FromResult("等我");
        },default);
        using var archive=ZipFile.OpenRead(Zip);
        var command=Read(archive,"data/Map001.json")["events"]![0]!["pages"]![0]!["list"]![0]!;
        Assert.Equal(@"\.[ 等我 ]",command["parameters"]![0]!.ToString());
    }

    [Theory]
    [InlineData("N")]
    [InlineData("n1")]
    [InlineData("NDC")]
    [InlineData("NTR")]
    [InlineData("nr")]
    public async Task ExportTranslatesNameAndAttachedFontTextWithoutTouchingParameters(string code)
    {
        string raw=@"\"+code+@"<\C[2]\fbGuard \V[1]\C[0]>\FIHello \N[2] %1 \FRWait!";
        var map=JsonNode.Parse("""{"events":[{"pages":[{"list":[{"code":401,"parameters":[""]}]}]}]}""")!;
        JsonNode Args(JsonNode data)=>data["events"]![0]!["pages"]![0]!["list"]![0]!["parameters"]!;
        Args(map)[0]=raw;
        var original=Write("data/Map001.json",map.ToJsonString());
        var seen=new List<string>();
        var translations=new Dictionary<string,string>{{"Guard","守卫"},{"Hello","你好"},{"Wait!","等一下！"}};
        int count=await CreatorRpgMaker.ExportAsync(Root,Zip,(s,_)=>{
            seen.Add(s);
            return Task.FromResult(translations.GetValueOrDefault(s,s));
        },default);
        Assert.Equal(new[]{"Guard","Hello","Wait!"},seen);
        Assert.Equal(1,count);
        using var zip=ZipFile.OpenRead(Zip);
        var revised=Args(Read(zip,"data/Map001.json"))[0]!.ToString();
        Assert.Equal(@"\"+code+@"<\C[2]\fb守卫 \V[1]\C[0]>\FI你好 \N[2] %1 \FR等一下！",revised);
        Assert.Equal(raw,Args(JsonNode.Parse(File.ReadAllText(original))!)[0]!.ToString());
    }

    [Theory]
    [InlineData("Guard>outside")]
    [InlineData("<Guard")]
    [InlineData(@"Guard\V[9]")]
    [InlineData("portrait.png")]
    public async Task RejectNameBoxDamageWithoutLeavingPartialZip(string target)
    {
        Write("data/Map001.json","""
            {"events":[{"pages":[{"list":[{"code":401,"parameters":["\\NC<Guard>"]}]}]}]}
            """);
        await Assert.ThrowsAsync<InvalidDataException>(()=>CreatorRpgMaker.ExportAsync(Root,Zip,
            (_,_)=>Task.FromResult(target),default));
        Assert.False(File.Exists(Zip));
    }

    [Fact]
    public async Task OpaqueCommandsAndResourceNamesDoNotEnterProvider()
    {
        var input=JsonNode.Parse("""
            {"events":[{"pages":[{"list":[{"code":401,"parameters":["\\N<\\N[2]>\\N<portrait.png>\\FN<fonts/game.ttf>\\FRAME[portrait.png]\\UNKNOWN<Guard>\\N<C:\\Data\\Name>\\N<Guard [role]>"]}]}]}]}
            """)!;
        var calls=new List<string>();
        var worker=new CreatorRpgMaker.Worker((s,_)=>{
            calls.Add(s);
            return Task.FromResult("守卫");
        },default);
        await worker.Process("Map001",input);
        Assert.Equal(new[]{"Guard"},calls);
        Assert.EndsWith(@"\N<守卫 [role]>",input["events"]![0]!["pages"]![0]!["list"]![0]!["parameters"]![0]!.ToString());
    }

    [Fact]
    public async Task LiveAndCreatorMatchAcrossNameBoxAndFontVariants()
    {
        int tested=0;
        foreach(string prefix in new[]{"N","ND","NT"})
        foreach(string suffix in new[]{"","1","2","3","4","5","C","R"})
        foreach(string font in new[]{"FB","FI","FR"})
        foreach(bool lower in new[]{false,true})
        foreach(string target in new[]{"守卫","Wache","Охранник"})
        {
            string code=prefix+suffix;
            string style=lower ? font.ToLowerInvariant() : font;
            if(lower)code=code.ToLowerInvariant();
            string line=$@"\{code}<\C[2]\{style}Guard \V[1]\C[0]>\{style}Guard!";
            var p=RenPyTextProtector.Protect(line,rpgMakerSyntax:true);
            var restored=RenPyTextProtector.Restore(p.Text.Replace("Guard",target),p);
            Assert.Equal(line.Replace("Guard",target),restored);
            var data=new JsonArray(new JsonObject{["list"]=new JsonArray(new JsonObject{
                ["code"]=401,["parameters"]=new JsonArray(JsonValue.Create(line))})});
            var worker=new CreatorRpgMaker.Worker((text,_)=>{
                Assert.True(text is "Guard" or "Guard!");
                return Task.FromResult(text.Replace("Guard",target));
            },default);
            await worker.Process("CommonEvents",data);
            Assert.Equal(restored,data[0]!["list"]![0]!["parameters"]![0]!.ToString());
            tested++;
        }
        Assert.Equal(432,tested);
    }

    private string Write(string file, string json)
    {
        var path = Path.Combine(Root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return path;
    }

    private static JsonNode Read(ZipArchive archive, string path)
    {
        using var stream = archive.GetEntry(path)!.Open();
        return JsonNode.Parse(stream)!;
    }

    [Theory]
    [InlineData("data/")]
    [InlineData("www/data/")]
    public async Task NestedChoicesSpeakersAndControlsAreExportedWithoutTouchingSource(string data)
    {
        const string map = """
            {"displayName":"Town","events":[null,{"name":"Internal","pages":[{"list":[
            {"code":101,"parameters":["Face",1,0,2,"Anne"]},
            {"code":401,"parameters":["  \\C[1]Hello \\N[2]!\\C[0]\\!"]},
            {"code":102,"indent":0,"parameters":[["Accept","Decline"],-2,0,2,0]},
            {"code":402,"indent":0,"parameters":[0,"Accept"]},
            {"code":102,"indent":1,"parameters":[["Leave"]]},
            {"code":402,"indent":1,"parameters":[0,"Leave"]},
            {"code":404,"indent":1,"parameters":[]},
            {"code":402,"indent":0,"parameters":[1,"Decline"]},
            {"code":404,"indent":0,"parameters":[]},
            {"code":355,"parameters":["Internal"]},{"code":655,"parameters":["Internal"]},
            {"code":356,"parameters":["Internal"]},{"code":357,"parameters":["Internal","cmd","Label",{"text":"Internal"}]},
            {"code":108,"parameters":["Internal"]},{"code":111,"parameters":[12,"Internal"]}
            ]}]}]}
            """;
        var original = Write(data + "Map001.json", map);
        Write(data + "MapInfos.json", """[null,{"name":"Internal"}]""");
        Write(data + "Quests.json", """[{"description":"Internal"}]""");
        Write(data + "Map001.backup.json", map);
        Write(data + "Items.json", """[null,{"name":"\\I[5]","note":"Internal"}]""");
        var calls = new List<string>();
        var count = await CreatorRpgMaker.ExportAsync(Root, Zip, (text, _) =>
        {
            calls.Add(text);
            return Task.FromResult(text.ToUpperInvariant());
        }, default);
        Assert.Equal(6, count);
        Assert.Equal(new[] { "Town", "Anne", "Hello", "Accept", "Decline", "Leave" }, calls);
        Assert.Equal(map, File.ReadAllText(original));
        using var zip = ZipFile.OpenRead(Zip);
        Assert.Equal(data + "Map001.json", Assert.Single(zip.Entries).FullName);
        var list = Read(zip, data + "Map001.json")["events"]![1]!["pages"]![0]!["list"]!;
        Assert.Equal("Face", list[0]!["parameters"]![0]!.ToString());
        Assert.Equal(@"  \C[1]HELLO \N[2]!\C[0]\!", list[1]!["parameters"]![0]!.ToString());
        Assert.Equal("ACCEPT", list[3]!["parameters"]![1]!.ToString());
        Assert.Equal("LEAVE", list[5]!["parameters"]![1]!.ToString());
        Assert.Equal("DECLINE", list[7]!["parameters"]![1]!.ToString());
        Assert.Equal("Internal", list[12]!["parameters"]![3]!["text"]!.ToString());
    }

    [Fact]
    public async Task DatabaseMenusAndEventListsKeepTheirStructure()
    {
        Write("data/System.json", """
            {"gameTitle":"Game","currencyUnit":"Gold","variables":["Internal"],"switches":["Internal"],
             "skillTypes":["","Magic"],"terms":{"commands":[null,"Attack"],"messages":{"victory":"%1 won!","pluginInternal":"Internal"}}}
            """);
        Write("data/CommonEvents.json", """[null,{"name":"Internal","list":[{"code":405,"parameters":["Story"]}]}]""");
        Write("data/Troops.json", """[{"name":"Internal","pages":[{"list":[{"code":401,"parameters":["Enemy"]}]}]}]""");
        Write("data/Actors.json", """[null,{"id":1,"name":"Hero","profile":"First\nSecond","note":"Internal","characterName":"Internal"}]""");
        Write("data/Skills.json", """[{"name":"Fire","description":"Burn","damage":{"formula":"Internal"},"message1":" casts %1!"}]""");
        var count = await CreatorRpgMaker.ExportAsync(Root, Zip, (text, _) =>
        {
            Assert.DoesNotContain("Internal", text);
            return Task.FromResult(text.ToUpperInvariant());
        }, default);
        Assert.Equal(12, count);
        using var zip = ZipFile.OpenRead(Zip);
        Assert.Equal(5, zip.Entries.Count);
        Assert.Equal("%1 WON!", Read(zip, "data/System.json")["terms"]!["messages"]!["victory"]!.ToString());
        Assert.Equal("FIRST\nSECOND", Read(zip, "data/Actors.json")[1]!["profile"]!.ToString());
        Assert.Equal(" CASTS %1!", Read(zip, "data/Skills.json")[0]!["message1"]!.ToString());
    }

    [Fact]
    public async Task AvoidsOverwritingUnrelatedBranchMetadataAndUnchangedFiles()
    {
        Write("data/CommonEvents.json", """
            [{"list":[{"code":102,"parameters":[["Accept"]]},
                      {"code":402,"parameters":[0,"pluginInternal"]},
                      {"code":404,"parameters":[]},
                      {"code":402,"parameters":[0,"Accept"]}]}]
            """);
        Write("data/Actors.json", """[null,{"name":"Already translated"}]""");
        Assert.Equal(1, await CreatorRpgMaker.ExportAsync(Root, Zip, (text, _) =>
            Task.FromResult(text == "Accept" ? "Yes" : text), default));
        using var zip = ZipFile.OpenRead(Zip);
        Assert.Single(zip.Entries);
        var list = Read(zip, "data/CommonEvents.json")[0]!["list"]!;
        Assert.Equal("Yes", list[0]!["parameters"]![0]![0]!.ToString());
        Assert.Equal("pluginInternal", list[1]!["parameters"]![1]!.ToString());
        Assert.Equal("Accept", list[3]!["parameters"]![1]!.ToString());
    }

    [Fact]
    public async Task RefusesOverwriteAndCleansPartialOutputOnCancellationOrControlInjection()
    {
        var input = Write("data/Actors.json", """[{"name":"Anne"}]""");
        static Task<string> Inject(string _, CancellationToken token) => Task.FromResult(@"\V[8]Anne");
        await Assert.ThrowsAsync<IOException>(() => CreatorRpgMaker.ExportAsync(Root, input, Inject, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => CreatorRpgMaker.ExportAsync(Root, Zip, Inject, default));
        Assert.False(File.Exists(Zip));
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreatorRpgMaker.ExportAsync(Root, Zip,
            (text, _) => { cancel.Cancel(); return Task.FromResult(text); }, cancel.Token));
        Assert.False(File.Exists(Zip));
        File.WriteAllText(Zip, "existing");
        await Assert.ThrowsAsync<IOException>(() => CreatorRpgMaker.ExportAsync(Root, Zip, Inject, default));
        Assert.Equal("existing", File.ReadAllText(Zip));
    }
}
