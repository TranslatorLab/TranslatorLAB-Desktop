using System.IO.Compression;
using System.Text;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorRenPyTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("creator-renpy-");
    private string Input => root.CreateSubdirectory("game/tl/japanese").FullName;
    private string Zip => Path.Combine(root.FullName, "result.zip");

    [Fact]
    public async Task ReviewShortAndUnchanged()
    {
        Add("translate japanese strings:\n    old \"Stay\"\n    new \"\"\n    old \"Leave\"\n    new \"\"\n");
        Assert.Equal(2, await Run(s=>s=="Stay"?"残る":s));
        var report=Read("TranslatorLAB-report.txt");
        Assert.Contains("review short text | Stay => 残る",report);
        Assert.Contains("review unchanged | Leave => Leave",report);
    }

    public void Dispose() => root.Delete(true);

    private void Add(string text, string name = "script.rpy")
    {
        var path = Path.Combine(Input, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    private Task<int> Run(Func<string,string> translate, CancellationToken token = default) =>
        CreatorRenPy.ExportAsync(Input, Zip, (text, _) => Task.FromResult(translate(text)), token);

    private string Read(string entry = "game/tl/japanese/script.rpy")
    {
        using var archive = ZipFile.OpenRead(Zip);
        using var reader = new StreamReader(archive.GetEntry(entry)!.Open(), new UTF8Encoding(false), false);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task DialogueChoicesCommentsAndHumanEditsAreRetainedInIndependentZip()
    {
        var source = "\uFEFF" + """
            # game/script.rpy:23
            translate japanese start_ab0134:
                # e happy "Hello [player]! {i}Yes{/i}" nointeract
                e happy "" nointeract # review

                # "Night"
                "手動"

            translate japanese strings:
                # game/script.rpy:27
                old "Choose \"left\""
                new ""

                old "Later"
                new "後で"
            """.ReplaceLineEndings("\r\n");
        Add(source);
        Add("""
            translate japanese next_abcdef:
                # "Amy" "Go." with dissolve
                "Amy" "" with dissolve
            """, "chapter/a.rpy");
        Add("do not include", "compiled.rpyc");
        var seen = new List<string>();
        var count = await Run(text =>
        {
            seen.Add(text);
            return text.Replace("Hello", "こんにちは").Replace("Yes", "はい")
                .Replace("Choose \"left\"", "左\"へ\"\n進む").Replace("Go.", "行こう。");
        });
        Assert.Equal(3, count);
        Assert.Equal(3, seen.Count);
        Assert.Contains("Hello __RPT_0000__! __RPT_0001__Yes__RPT_0002__", seen);
        Assert.Equal(source.Replace("e happy \"\"", "e happy \"こんにちは [player]! {i}はい{/i}\"")
            .Replace("new \"\"", "new \"左\\\"へ\\\"\\n進む\""), Read());
        Assert.Contains("\"Amy\" \"行こう。\" with dissolve", Read("game/tl/japanese/chapter/a.rpy"));
        Assert.Contains("preserved existing translation", Read("TranslatorLAB-report.txt"));
        Assert.Equal(source, Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(Input, "script.rpy"))));
        using var archive = ZipFile.OpenRead(Zip);
        Assert.Equal(3, archive.Entries.Count);
    }

    [Theory]
    [InlineData("init python:\n    pass")]
    [InlineData("translate japanese python:\n    pass")]
    [InlineData("translate french start:\n    \"\"")]
    [InlineData("translate japanese start:\n    $ run()")]
    [InlineData("translate japanese start:\n    play music \"bad\"")]
    [InlineData("translate japanese strings:\n    old \"x\"\n    new \"\" + evil()")]
    [InlineData("translate japanese strings:\n    new \"\"")]
    [InlineData("translate japanese strings:\n    old \"go\"")]
    [InlineData("translate japanese test:\n    # \"ok\"\n    \"\"\ninit python:\n    pass")]
    [InlineData("label start:\n    \"Hello\"")]
    public async Task InvalidTemplatesAreRejectedBeforeCallingTranslator(string script)
    {
        Add("translate japanese test:\n    # \"Text\"\n    \"\"");
        Add(script, "other.rpy");
        bool called = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(s => { called = true; return s; }));
        Assert.False(called);
        Assert.False(File.Exists(Zip));
    }

    [Theory]
    [InlineData("lost placeholder")]
    [InlineData("__RPT_0000__ [evil()]")]
    [InlineData("__RPT_0000__ {image=bad}")]
    [InlineData("__RPT_0000____RPT_0000__")]
    public async Task UnsafeProviderResultIsNotInserted(string proposal)
    {
        const string source = "translate japanese test:\n    # \"Hi [player]\"\n    \"\"";
        Add(source);
        Assert.Equal(0, await Run(_ => proposal));
        Assert.Equal(source, Read());
        Assert.Contains("skipped", Read("TranslatorLAB-report.txt"));
    }

    [Fact]
    public async Task QuotedProviderTextCannotBecomeAnotherStatement()
    {
        Add("translate japanese test:\n    # \"Hi\"\n    \"\"");
        Assert.Equal(1, await Run(_ => "Hi\"\n    $ evil() #"));
        Assert.Equal(3, Read().Split('\n').Length);
        Assert.Contains("Hi\\\"\\n", Read());
    }

    [Fact]
    public async Task ArchivesAndOverwriteAreRejected()
    {
        Add("translate japanese test:\n    # \"Hi\"\n    \"\"");
        Add("zip", "bad.zip");
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(s => s));
        Assert.False(File.Exists(Zip));
        File.WriteAllText(Zip,"original");
        await Assert.ThrowsAsync<IOException>(() => Run(s => s));
        Assert.Equal("original", File.ReadAllText(Zip));
    }

    [Fact]
    public async Task MultipleCommentedSourcesPairInSdkOrder()
    {
        Add("translate japanese intro:\n    # e \"First\"\n    # e \"Second\"\n    e \"\"\n    e \"\"\n");
        Assert.Equal(2, await Run(s => s == "First" ? "一" : "二"));
        Assert.EndsWith("    e \"一\"\n    e \"二\"\n", Read());
    }

    [Fact]
    public async Task RejectsOutputInSourceAndInvalidLanguageNames()
    {
        Add("translate japanese intro:\n    # e \"Hi\"\n    e \"\"");
        await Assert.ThrowsAsync<IOException>(() => CreatorRenPy.ExportAsync(Input, Path.Combine(Input, "bad.zip"),
            (s, _) => Task.FromResult(s), default));
        var bad = root.CreateSubdirectory("bad-language");
        await Assert.ThrowsAsync<InvalidDataException>(() => CreatorRenPy.ExportAsync(bad.FullName, Zip,
            (s, _) => Task.FromResult(s), default));
        Assert.False(File.Exists(Zip));
    }

    [Fact]
    public async Task CancellationLeavesNoOutput()
    {
        Add("translate japanese test:\n    # \"Hi\"\n    \"\"");
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Run(s => { stop.Cancel(); return s; }, stop.Token));
        Assert.Empty(root.GetFiles());
    }
}
