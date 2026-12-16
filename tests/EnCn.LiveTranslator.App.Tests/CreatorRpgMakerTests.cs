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
