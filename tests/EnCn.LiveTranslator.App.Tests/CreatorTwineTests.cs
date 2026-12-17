using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using TranslatorLab.Adapters;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorTwineTests : ITextAdapter
{
    private static string Passage(string text,string name="Start",string tags="") =>
        $"<tw-passagedata name=\"{name}\" pid=\"1\" tags=\"{tags}\">{WebUtility.HtmlEncode(text)}</tw-passagedata>";
    private static string Html(string body) =>
        "<html><body><tw-storydata format=\"SugarCube\" format-version=\"2.37.3\"><script>untouched()</script>"+
        body+"</tw-storydata><script>original()</script></body></html>";
    private readonly List<string> sent=[];
    public Task<string> TranslateAsync(string text,string from,string to,CancellationToken token)
    {
        sent.Add(text);
        return Task.FromResult("译文 </script><script>unexpected()</script>");
    }

    [Fact]
    public void NoScriptsVariablesHiddenParagraphsOrActions()
    {
        var story=Html(Passage("""
            Hello there!
            <<script>>irrelevant("private");<</script>>
            <script>not prose</script><style>private style</style>
            <<if $ready>><span title="private > attribute">Visible label</span><</if>>
            <<set $value to "private">>
            <<silently>>hidden text<</silently>>
            <<widget "hidden">>never<</widget>>
            /* hidden */ /% hidden %/ <!-- hidden -->
            $name
            [img[secret.png]]
            [[ Go north | Room ][ $visits++ ]]
            [[South->Scene]] [[Other<-West]]
            <<button "Apply" "Secret">><<goto "Secret">><</button>>
            <<link "Proceed" "Next">><</link>>
            <<npcDialogue "Speaker code" "Say hello! [[Follow->Other]]" "angry">>
            <<dialogue "Speaker code" "Listen, please." "image.jpg">>
            <<unrelated "one" "two">>
            """)+Passage("never send","StoryInit")+Passage("secret","Custom","widget"));
        var catalog=CreatorTwine.Scan(story,default);
        Assert.Equal(3,catalog.Passages);
        Assert.Equal(2,catalog.Skipped);
        Assert.Equal(new[]{"Hello there!","Visible label","Go north","South","West","Apply","Proceed","Say hello!","Follow","Listen, please."},catalog.Lines.ToArray());
    }

    [Fact]
    public async Task PublicCreatorRouteKeepsOriginalAndEncodesUntrustedOutput()
    {
        var root=Directory.CreateTempSubdirectory("twine-");
        try
        {
            GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"library");
            string file=Path.Combine(root.CreateSubdirectory("project").FullName,"game.html");
            string output=Path.Combine(root.FullName,"translated.zip");
            string html=Html(Passage("Welcome\n[[Welcome|secret]]"));
            File.WriteAllText(file,html);
            var count=await CreatorExport.RunAsync(CreatorFormat.Twine,file,output,
                new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},"fixture",new ApiTranslationProvider(this),null,default);
            Assert.Equal(1,count);
            Assert.Equal("Welcome",Assert.Single(sent));
            Assert.Equal(html,File.ReadAllText(file));
            using var zip=ZipFile.OpenRead(output);
            Assert.Equal(2,zip.Entries.Count);
            using var reader=new StreamReader(zip.GetEntry("TranslatorLAB-zh-CN.html")!.Open());
            string page=reader.ReadToEnd();
            Assert.DoesNotContain("<script>unexpected()",page);
            Assert.StartsWith(html[..html.LastIndexOf("</body>",StringComparison.Ordinal)],page);
            int start=page.IndexOf(CreatorTwine.Marker,StringComparison.Ordinal)+CreatorTwine.Marker.Length;
            using var map=JsonDocument.Parse(page[start..page.IndexOf("</script>",start,StringComparison.Ordinal)]);
            Assert.Equal("译文 </script><script>unexpected()</script>",map.RootElement[0][1].GetString());
            Assert.Throws<InvalidDataException>(()=>CreatorTwine.Scan(page,default));
        }
        finally{root.Delete(true);}
    }

    [Fact]
    public async Task RebuildUsesCurrentStoryOnlyAndNewCaptionsOnly()
    {
        var root=Directory.CreateTempSubdirectory("tw-upgrade-");
        try
        {
            GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"library");
            string file=Path.Combine(root.CreateSubdirectory("v1").FullName,"story.html");
            string next=Path.Combine(root.CreateSubdirectory("v2").FullName,"updated.html");
            string first=Path.Combine(root.FullName,"first.zip"),second=Path.Combine(root.FullName,"second.zip");
            string Id(string text)=>text.Replace("<tw-storydata ","<tw-storydata ifid=\"TEST-7\" ");
            var old=Id(Html(Passage("Welcome\n[[Enter|OldLocation]]\nRemoved text"))).Replace("original()","obsolete()");
            var current=Id(Html(Passage("Welcome\n[[Enter|NewLocation]]\nNew message"))).Replace("original()","current()");
            File.WriteAllText(file,old);
            File.WriteAllText(next,current);
            var settings=new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"};
            Task<int> Export(string path,string dest,string? prior=null)=>CreatorExport.RunAsync(CreatorFormat.Twine,
                path,dest,settings,"fixture",new ApiTranslationProvider(this),null,default,previousPack:prior);
            Assert.Equal(3,await Export(file,first));
            sent.Clear();
            Assert.Equal(3,await Export(next,second,first));
            Assert.Equal("New message",Assert.Single(sent));
            Assert.Equal(current,File.ReadAllText(next));
            using var zip=ZipFile.OpenRead(second);
            using var reader=new StreamReader(zip.GetEntry("TranslatorLAB-zh-CN.html")!.Open());
            var page=reader.ReadToEnd();
            Assert.Contains("NewLocation",page);
            Assert.Contains("current()",page);
            Assert.DoesNotContain("OldLocation",page);
            Assert.DoesNotContain("obsolete()",page);
            Assert.DoesNotContain("Removed text",page);
            Assert.DoesNotContain("<script>unexpected()",page);
            Assert.Contains("KeyL",page);
            using var report=new StreamReader(zip.GetEntry("report.txt")!.Open());
            Assert.Contains("Reused: 2.",report.ReadToEnd());
        }
        finally{root.Delete(true);}
    }

    [Theory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("story")]
    [InlineData("duplicate")]
    [InlineData("duplicate-key")]
    [InlineData("control")]
    public async Task RejectsIncompatibleTwineDataBeforeCallingProvider(string scenario)
    {
        var story=Html(Passage("Hello")).Replace("<tw-storydata ","<tw-storydata ifid=\"A\" ");
        using var bytes=new MemoryStream();
        using(var prior=new ZipArchive(bytes,ZipArchiveMode.Create,true))
        {
            using(var report=new StreamWriter(prior.CreateEntry("report.txt").Open()))
                report.Write("Twine 2 / SugarCube 2 · zh-CN\nSource language: en\n");
            for(int i=0;i<(scenario=="duplicate"?2:1);i++)
            {
                using var page=new StreamWriter(prior.CreateEntry("TranslatorLAB-zh-CN.html").Open());
                var json=scenario switch{
                    "duplicate-key"=>"""[["Hello","One"],["Hello","Two"]]""",
                    "control"=>"""[["Hello","Bad\nline"]]""",
                    _=>"""[["Hello","Hello there"]]"""
                };
                page.Write(story.Replace("</body>",CreatorTwine.Marker+json+"</script></body>"));
            }
        }
        bytes.Position=0;
        using var zip=new ZipArchive(bytes,ZipArchiveMode.Read);
        using var output=new MemoryStream();
        var current=scenario=="story"?story.Replace("ifid=\"A\"","ifid=\"B\""):story;
        await Assert.ThrowsAsync<InvalidDataException>(()=>CreatorTwine.WriteAsync(Encoding.UTF8.GetBytes(current),
            output,scenario=="target"?"ja":"zh-CN",(_,_)=>throw new Exception("provider called"),default,
            source:scenario=="source"?"fr":"en",previous:zip));
        Assert.Equal(0,output.Length);
    }

    [Fact]
    public void UnsupportedPagesAndIncompleteBlocksAreRejected()
    {
        var good=Html(Passage("Hello there"));
        foreach(string html in new[]{good.Replace("SugarCube","Harlowe"),good.Replace("2.37.3","1.0"),
            good.Replace("<body>","<body><meta http-equiv=\"Content-Security-Policy\">"),
            Html(Passage("<<script>>Hidden code")),Html(Passage("<<set $x = 'hidden'")),Html(Passage("/* still a comment"))})
            Assert.Throws<InvalidDataException>(()=>CreatorTwine.Scan(html,default));
        Assert.ThrowsAny<OperationCanceledException>(()=>CreatorTwine.Scan(good,new CancellationToken(true)));
    }
}
