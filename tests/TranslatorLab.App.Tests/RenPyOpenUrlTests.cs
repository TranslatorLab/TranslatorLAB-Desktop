using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyOpenUrlTests : IDisposable
{
    private const string Address = "https://example.invalid/help?topic=map&lang=en#intro";
    private const string Action = "OpenURL (\"" + Address + "\")";
    private const string Caption = "Read the {a=" + Address + "}guide{/a}.";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("renpy-url-");
    public void Dispose() => _root.Delete(true);

    private static CatalogEntry Script(string text) =>
        new("script",text,"compiled:links.rpyc","game/scripts/links.rpyc","pickle@0x2B");

    [Theory]
    [InlineData(Action)]
    [InlineData("OpenURL(\t'http://example.invalid/docs/topic%20one'\t)")]
    [InlineData("OpenURL('https://example.invalid')")]
    public void RequiresCompleteUnboundScriptAction(string text)
    {
        var action=Script(text);
        Assert.True(RenPyCompiledMetadata.IsControl(action));
        Assert.True(RenPyCompiledMetadata.IsUnboundScriptCode(text));
        Assert.True(RenPyCompiledMetadata.IsControl(action with
            {Source="game/archive.rpa!links.rpyc",Context="compiled:archive.rpa!links.rpyc"}));
        foreach(var kind in new[]{"ui","menu","dialogue","name","text"})
            Assert.False(RenPyCompiledMetadata.IsControl(action with {Kind=kind}));
        foreach(var visible in new[]
        {
            action with {Context="compiled-marked"}, action with {Context="compiled-literal:links.rpyc:text"},
            action with {Node="pickle@0x2B/literal:1"}, action with {Node="pickle@0x2B/marked:1"},
            action with {Source="game/tl/english/links.rpyc"}, action with {Source="game/other.rpyc"},
            action with {StoryChapter=2}, action with {StorySequence=1}, action with {ChoiceFlow=1},
            action with {ChoiceMenu=2}, action with {Context="compiled-ast",Node="line:12"}
        }) Assert.False(RenPyCompiledMetadata.IsControl(visible));
    }

    [Theory]
    [InlineData(Address)]
    [InlineData(Caption)]
    [InlineData("See " + Action)]
    [InlineData(Action + " or try again")]
    [InlineData("OpenURL(target)")]
    [InlineData("OpenURL()")]
    [InlineData("OpenURL('')")]
    [InlineData("OpenURL(('https://example.invalid'))")]
    [InlineData("OpenURL('https://example.invalid/path(item)')")]
    [InlineData("OpenURL('https://example.invalid/test\"inner\"')")]
    [InlineData("OpenURL('https://example.invalid/path/%s')")]
    [InlineData("OpenURL(f'https://example.invalid/{route}')")]
    [InlineData("OpenURL('https://example.invalid/' + slug)")]
    [InlineData("OpenURL('https://example.invalid/[name]')")]
    [InlineData("OpenURL('https://example.invalid/{name}')")]
    [InlineData("OpenURL('https://example.invalid', 'Continue')")]
    [InlineData("OpenURL('https://example.invalid\")")]
    [InlineData("OpenURL('https://example.invalid/with space')")]
    [InlineData("OpenURL('https://')")]
    [InlineData("OpenURL('file:///manual')")]
    [InlineData("OpenURL('Open the guide')")]
    public void DoesNotGuessFromAddressesOrDynamicCalls(string text)
    {
        Assert.False(RenPyCompiledMetadata.IsControl(Script(text)));
        Assert.False(RenPyCompiledMetadata.IsUnboundScriptCode(text));
    }

    [Fact]
    public async Task FreshAndLegacyCatalogKeepVisibleLinksAndDropTheAction()
    {
        var game=_root.CreateSubdirectory("game");
        using(var writer=new BinaryWriter(new ZLibStream(File.Create(
            Path.Combine(game.FullName,"links.rpyc")),CompressionLevel.Fastest)))
        {
            writer.Write(new byte[]{0x80,4,(byte)']',(byte)'('});
            foreach(var text in new[]{Action,"\""+Caption+"\""})
            {
                var bytes=Encoding.UTF8.GetBytes(text);
                writer.Write((byte)'X');
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            writer.Write(new byte[]{(byte)'e',(byte)'.'});
        }
        var scanner=new GameTextCatalogScanner();
        var fresh=scanner.ScanDirectory(_root.FullName,GameEngineKind.RenPy);
        Assert.DoesNotContain(fresh,e=>e.Text==Action);
        Assert.Contains(fresh,e=>e.Text==Caption && e.Kind=="ui");
        var button=Script(Action) with {Kind="ui",Context="compiled-ast",Node="line:8"};
        var label=button with {Text=Caption,Node="line:9"};
        CatalogEntry[] entries=[Script(Action),button,label];
        var file=Path.Combine(_root.FullName,"catalog.json");
        var raw=JsonSerializer.SerializeToUtf8Bytes(new{schemaVersion=1,entries},new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllBytes(file,raw);
        var loaded=await scanner.LoadCatalogAsync(file);
        Assert.Equal(2,loaded.Count);
        Assert.Contains(button,loaded);
        Assert.Contains(label,loaded);
        Assert.Equal(raw,File.ReadAllBytes(file));
    }

    [Fact]
    public async Task BacksUpOnlyTheUnboundNativeScriptDraftAndPreservesEdits()
    {
        var path=Path.Combine(_root.FullName,"translations.json");
        string layer=RenPyNativeLanguageContext.Scope("","");
        string bound=RenPyNativeLanguageContext.Scope("","label:help");
        string edited=RenPyNativeLanguageContext.Scope("english","");
        string Key(string kind,string scope)=>TranslationCache.Key("auto","zh-CN",kind,scope,Action);
        var entries=new Dictionary<string,string>
        {
            [Key("script",layer)]="机器草稿 "+Address, [Key("script",bound)]="章节中的示例 "+Address,
            [Key("script",edited)]="人工注释 "+Address, [Key("ui",layer)]="按钮示例 "+Address,
            [Key("script","")]="其他引擎 "+Address
        };
        var qualities=entries.Keys.ToDictionary(k=>k,k=>k==Key("script",edited)?(int)TranslationResultQuality.Curated:0);
        var raw=JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=1,entries,qualities});
        File.WriteAllBytes(path,raw);
        var cache=new TranslationCache(path);
        Assert.Equal(1,cache.RejectedDraftErrorCount);
        Assert.Equal(raw,File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(_root.FullName,"language-repairs")))));
        Assert.False(cache.CanPublishChapterLine("auto","zh-CN","script",layer,Action,"机器草稿 "+Address));
        await cache.SavePendingAsync(default);
        cache=new TranslationCache(path);
        Assert.Equal(0,cache.RejectedDraftErrorCount);
        Assert.False(cache.TryGet("auto","zh-CN","script",layer,Action,out _));
        foreach(var (kind,scope) in new[]{("script",bound),("script",edited),("script",""),("ui",layer)})
        {
            Assert.True(cache.TryGet("auto","zh-CN",kind,scope,Action,out var value));
            Assert.Equal(entries[Key(kind,scope)],value);
        }
    }
}
