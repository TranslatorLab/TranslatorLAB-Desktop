using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class GroupedUiIsolationTests
{
    private static CatalogEntry Entry(string text, string context = "compiled:screens.rpyc", string kind = "ui") =>
        new(kind, text, context, "game/fake.rpa!screens.rpyc", "pickle@0xAABB");

    [Theory]
    [InlineData("choice_button_text")]
    [InlineData("input_name_field")]
    [InlineData("night_event_%d")]
    [InlineData("#A0ffB2")]
    [InlineData("#0ac2e1ff")]
    [InlineData("{u}")]
    [InlineData("[Skip()]")]
    [InlineData("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZçğ")]
    public void RemoveOnlyUnmarkedMetadata(string text)
    {
        var entry = Entry(text);
        Assert.True(RenPyCompiledMetadata.IsControl(entry));
        Assert.True(RenPyCompiledMetadata.IsControl(entry with { Context="compiled-literal:demo.rpyc:" }));
        foreach (var context in new[] { "compiled-ast", "compiled-marked", "compiled-literal:demo.rpyc:title",
            "compiled-literal:demo.rpyc:tooltip", "runtime" })
            Assert.False(RenPyCompiledMetadata.IsControl(entry with { Context=context }));
        Assert.False(RenPyCompiledMetadata.IsControl(entry with { Kind="dialogue" }));
        Assert.False(RenPyCompiledMetadata.IsControl(entry with { Kind="menu" }));
        Assert.False(RenPyCompiledMetadata.IsControl(entry with { StoryChapter=1 }));
        Assert.False(RenPyCompiledMetadata.IsControl(entry with { Node="line:3" }));
        Assert.False(RenPyCompiledMetadata.IsControl(entry with { Source="game/story.rpy" }));
    }

    [Theory]
    [InlineData("dismiss")]
    [InlineData("choice")]
    [InlineData("touch")]
    [InlineData("auto-forward")]
    [InlineData("CHOICE_BUTTON")]
    [InlineData("#1 Player")]
    [InlineData("#GameDay")]
    [InlineData("Hello [Skip()]")]
    [InlineData("Title {u}here{/u}")]
    [InlineData("[player_name()]")]
    [InlineData("DAY {} · {}")]
    [InlineData("Page {}")]
    [InlineData("PHONE LOG")]
    [InlineData("This is an entire sentence about the phone log.")]
    public void KeepVisibleOrAmbiguousText(string text) => Assert.False(RenPyCompiledMetadata.IsControl(Entry(text)));

    [Fact]
    public async Task FilterOldCatalogOnlyAtProvenMetadataLocations()
    {
        var tmp = Directory.CreateTempSubdirectory("catalog-reload-");
        try
        {
            var path = Path.Combine(tmp.FullName,"catalog.json");
            var rows = new[] {
                Entry("_sprite_{}_{}_{}","compiled-literal:demo.rpyc:img"),
                Entry("quick-{}","compiled-literal:demo.rpyc:slot"),
                Entry("version-{}-auto","compiled-literal:demo.rpyc:_save_name"),
                Entry("_n, (_first, _next) = _sl2_i",kind:"script"),
                Entry("#aabbcc"), Entry("quick-{}","compiled-literal:demo.rpyc:label_text"),
                Entry("#aabbcc","compiled-marked"), Entry("BACK"), Entry("Turn back.") };
            var raw = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion=1, entries=rows },new JsonSerializerOptions(JsonSerializerDefaults.Web));
            File.WriteAllBytes(path,raw);
            var loaded = await new GameTextCatalogScanner().LoadCatalogAsync(path);
            Assert.Equal(rows[5..].OrderBy(r=>r.Text),loaded.OrderBy(r=>r.Text));
            Assert.Equal(raw,File.ReadAllBytes(path));
        }
        finally { tmp.Delete(true); }
    }

    private const string Done = """{"id":"g","type":"complete","cancelled":false}""";
    private static string Result(int index, params string?[] texts) =>
        JsonSerializer.Serialize(new { id="g", type="chapter", index, texts });
    private static Func<Task<JsonDocument>> Read(params string[] frames)
    {
        var queue = new Queue<string>(frames);
        return () => Task.FromResult(JsonDocument.Parse(queue.Dequeue()));
    }

    [Fact]
    public async Task NullRequiresUiOptInAndExactCount()
    {
        var ui = new OfflineChapterInput(["Help","Back"],"",[new(Kind:"ui"),new(Kind:"ui")]);
        var chapter = new OfflineChapterInput(["Story"],"");
        using var wire = JsonDocument.Parse(OfflineWorkerClient.EncodeChapters("g",[ui,chapter],new(),false));
        var jobs = wire.RootElement.GetProperty("chapters");
        Assert.True(jobs[0].GetProperty("isolate_ui").GetBoolean());
        Assert.False(jobs[1].TryGetProperty("isolate_ui", out _));
        var calls = 0;
        await OfflineWorkerClient.ReadChaptersAsync("g",[2,1],
            Read(Result(0,"帮助",null),Result(1,"故事"),Done),(i,t,_) =>
            {
                calls++;
                Assert.Equal(i==0 ? new[] {"帮助",""} : new[] {"故事"},t);
            },default,uiSlots:[true,false]);
        Assert.Equal(2,calls);
        foreach(var bad in new[] {Result(0,"帮助",""),Result(0,null,null),Result(0,"帮助"," \t"),Result(0,"帮助"),Result(0,"帮助","退\n出")})
            await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadChaptersAsync("g",[2],
                Read(bad,Done),(_,_,_)=>Assert.Fail("Invalid UI result"),default,uiSlots:[true]));
        await Assert.ThrowsAsync<TranslationProviderException>(() => OfflineWorkerClient.ReadChaptersAsync("g",[2],
            Read(Result(0,"章节",null),Done),(_,_,_)=>Assert.Fail("Invalid story result"),default));
    }

    [Fact]
    public async Task RollingSlotDoesNotRetainItsPreviousUiPermission()
    {
        int refill=0, callbacks=0;
        await Assert.ThrowsAsync<TranslationProviderException>(()=> OfflineWorkerClient.ReadChaptersAsync("g",[2],
            Read(Result(0,"第一","第二"),Result(1,"帮助",null),Result(2,"第一",null),Done),
            (_,_,_)=>callbacks++,default,capacity:1,uiSlots:[false],write:_=>Task.CompletedTask,
            refill:_=> ++refill==1 ? new(["Help","Back"],"",[new(Kind:"ui"),new(Kind:"ui")]) : new(["First","Second"],"")));
        Assert.Equal(2,callbacks);
    }

    [Fact]
    public void MissingFragmentRejectsAllDependentsButNoUnrelatedLabels()
    {
        var line=RenPyTextProtector.Protect("Call [who] now.",renPySyntax:true);
        var whole=OfflineVariableSentence.Create("menu",line)!;
        var plan=OfflineTranslationProvider.PrepareOfflineUi([
            new("a","ui","Gate I.\nHelp"), new("b","ui","Gate I.\nHelp"),
            new("c","menu",line.Text) { WholeSentence=whole },new("d","ui","Return")],new(),isolateRejected:true);
        Assert.Equal(4,plan.Input.Texts.Count);
        foreach (var reply in new[] {new[] {"QX71号门","","现在打电话","返回"},new[] {"门","帮助","","返回"}})
        {
            var result=plan.Restore(reply);
            Assert.Equal("返回",Assert.Single(result).Value);
        }
        Assert.Throws<TranslationProviderException>(()=>plan.Restore(["QX71号门","帮助"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneCompleteBatchOfTwentyFourPublishesTwentyThreeValidItems(bool sequential)
    {
        var dir=Directory.CreateTempSubdirectory("ui-isolation-");
        try
        {
            var rows=Enumerable.Range(0,24).Select(i=>Entry($"Switch {i}","compiled-marked") with { Node=$"pickle@0x{i:X}" }).ToArray();
            var settings=new AppSettings { WorkerParallelism=1,SequentialTranslation=sequential };
            var cache=new TranslationCache(Path.Combine(dir.FullName,"cache.json"),new RenPyNativeTranslationStore(dir.FullName,"en","zh-CN"));
            await using var coordinator=new TranslationCoordinator(cache,new ResilientTranslationProvider(
                new OfflineTranslationProvider(Path.Combine(dir.FullName,"no-runtime"))),settings);
            int calls=0;
            coordinator.AttachChapters(rows,dir.FullName,GameEngineKind.RenPy,submitGroup:(inputs,_,finish,_,_,_)=>
            {
                calls++;
                var batch=Assert.Single(inputs);
                if (calls==1) Assert.Equal(24,batch.Texts.Count);
                else Assert.Equal("Switch 8",Assert.Single(batch.Texts));
                finish(0,batch.Texts.Select(t=>t=="Switch 8" ? "" : t.Replace("Switch","开关")).ToArray(),null);
                return Task.CompletedTask;
            });
            await TranslationRuntime.PretranslateProjectAsync(rows,coordinator,cache,settings,null,default);
            Assert.Equal(sequential ? 2 : 1,calls);
            Assert.Equal(23,cache.Count);
            foreach(var row in rows)
                Assert.Equal(row.Text!="Switch 8",cache.TryGet("en","zh-CN","ui","",row.Text,out _));
        }
        finally { ChapterProgress.Clear(dir.FullName); dir.Delete(true); }
    }
}
