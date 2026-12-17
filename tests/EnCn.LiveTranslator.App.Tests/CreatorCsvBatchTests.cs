using System.IO.Compression;
using TranslatorLab.Adapters;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorCsvBatchTests:IDisposable,ITextAdapter
{
    private async Task<string> Upgrade(string old,string current,int expected,string target="zh-CN")
    {
        GameLibrary.IsolatedRoot.Value=root.CreateSubdirectory("library").FullName;
        var prior=Path.Combine(root.FullName,"old.zip");
        var next=Path.Combine(root.FullName,"next.zip");
        var file=Path.Combine(root.CreateSubdirectory("v2").FullName,"game.csv");
        File.WriteAllText(file,current);
        using(var zip=ZipFile.Open(prior,ZipArchiveMode.Create))
        {
            using(var writer=new StreamWriter(zip.CreateEntry("game.csv").Open()))writer.Write(old);
            using(var writer=new StreamWriter(zip.CreateEntry("Godot/Portable/override.cfg").Open()))writer.Write("obsolete");
        }
        var settings=new AppSettings{SourceLanguage="en",TargetLanguage=target};
        int count=await CreatorExport.RunAsync(CreatorFormat.Csv,file,next,settings,"test",new ApiTranslationProvider(this),
            null,default,previousPack:prior);
        Assert.Equal(expected,count);
        Assert.Equal(current,File.ReadAllText(file));
        using var result=ZipFile.OpenRead(next);
        Assert.Null(result.GetEntry("Godot/Portable/override.cfg"));
        using var reader=new StreamReader(result.GetEntry("game.csv")!.Open());
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task UnityRetainsNewMetadataAndRequiresSameIdKeyAndSource()
    {
        const string old="Key,Id,English(en),Chinese(zh-CN),Comment\nA,1,Welcome,旧欢迎,private\nB,2,Continue,旧继续,x\nC,3,Continue,旧丙,x\nD,4,Continue,旧丁,x\nE,5,Welcome,旧戊,x\n";
        const string current="Id;Key;Comment;Chinese(zh-CN);English(en)\n5;E;new;人工;Welcome\n4;D;new;;Welcome\n3;Other;new;;Continue\n22;B;new;;Continue\n1;A;new;;Welcome\n";
        var result=await Upgrade(old,current,4);
        Assert.Equal("Id;Key;Comment;Chinese(zh-CN);English(en)\n5;E;new;人工;Welcome\n4;D;new;欢迎;Welcome\n3;Other;new;继续;Continue\n22;B;new;继续;Continue\n1;A;new;旧欢迎;Welcome\n",result);
        Assert.Equal(new[]{"Welcome","Continue"},sent);
    }

    [Fact]
    public async Task GodotMatchesWholeCellAndRejectsFormulaAndBrokenTokens()
    {
        const string old="keys,en,zh_CN\nA,Welcome {player},你好 {player}\nB,Welcome {old},你好 {old}\nC,Continue,=BAD()\nD,Continue %s,遗漏变量\nE,Continue,重复\nE,Continue,重复2\nF,Deleted,旧文\n";
        var result=await Upgrade(old,"keys,en\nB,Welcome {new}\nA,Welcome {player}\nC,Continue\nD,Continue %s\nE,Continue\n",5);
        Assert.Equal("keys,en,zh_CN\nB,Welcome {new},欢迎 {new}\nA,Welcome {player},你好 {player}\nC,Continue,继续\nD,Continue %s,继续 %s\nE,Continue,继续\n",result);
        Assert.DoesNotContain("BAD",result);
    }

    [Fact]
    public async Task UnityDuplicatePriorIdsCannotSupplyText()
    {
        string result=await Upgrade("Key,Id,English(en),Chinese(zh-CN)\nA,7,Welcome,重复\nB,7,Continue,重复\n",
            "Key,Id,English(en)\nA,7,Welcome\n",1);
        Assert.Contains("A,7,Welcome,欢迎",result);
        Assert.Equal("Welcome",Assert.Single(sent));
    }

    [Theory]
    [InlineData("keys,en,fr\nA,Welcome,Bienvenue\n")]
    [InlineData("Key,Id,English(en),Chinese(zh-CN)\nA,1,Welcome,欢迎\n")]
    [InlineData("keys,en,zh_CN,zh-CN\nA,Welcome,你好,欢迎\n")]
    public async Task WrongLanguageOrSchemaStopsBeforeProvider(string old)
    {
        await Assert.ThrowsAsync<InvalidDataException>(()=>Upgrade(old,"keys,en\nA,Welcome\n",1));
        Assert.Empty(sent);
        Assert.False(File.Exists(Path.Combine(root.FullName,"next.zip")));
    }

    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("csv-batch-");
    private readonly List<string> sent=[];
    public void Dispose()=>root.Delete(true);
    public Task<string> TranslateAsync(string text,string from,string to,CancellationToken token)
    {
        sent.Add(text);
        return Task.FromResult(text=="Welcome"?"欢迎":"继续");
    }

    private sealed class Model:ITranslationProvider,ITranslationProviderCapacity
    {
        public string DisplayName=>"simulated";
        public int MaximumBatchItems=>3;
        public long MaximumBatchUtf8Bytes=>12000;
        public readonly List<int> Calls=[];
        public TimeSpan MinimumRequestInterval(AppSettings settings)=>TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token)
        {
            Calls.Add(items.Count);
            var plan=OfflineTextPlan.Create(items,sourceLanguage:"en",targetLanguage:"zh-CN");
            Assert.All(plan.Texts,t=>Assert.Contains(t,new[]{"Welcome","Continue","Open","Close","Exit"}));
            return Task.FromResult(plan.Restore(plan.Texts.Select(t=>"译"+t).ToArray()));
        }
    }

    private async Task<string> Run(string content,ITranslationProvider provider,int expected,string output="pack.zip")
    {
        var source=Path.Combine(root.CreateSubdirectory("src").FullName,"game.csv");
        var zip=Path.Combine(root.FullName,output);
        File.WriteAllText(source,content);
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"cache");
        Assert.Equal(expected,await CreatorExport.RunAsync(CreatorFormat.Csv,source,zip,
            new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},"sim",provider,null,default));
        Assert.Equal(content,File.ReadAllText(source));
        using var archive=ZipFile.OpenRead(zip);
        using var reader=new StreamReader(archive.GetEntry("game.csv")!.Open());
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public void PercentBeforeWordsDoesNotConsumeTheirFirstLetter()
    {
        var draft=CreatorCsv.Prepare("You have a 50% chance to win %d coins.")!;
        Assert.Equal("You have a 50__RPT_0000__ chance to win __RPT_0001__ coins.",draft.Text);
        Assert.Equal(new[]{"%","%d"},draft.Tokens.Values);
        Assert.Equal("% 05d",Assert.Single(CreatorCsv.Prepare("Points: % 05d")!.Tokens.Values));
        Assert.True(CreatorCsv.CanResume(draft.Text,"概率50__RPT_0000__可获得__RPT_0001__金币"));
    }

    [Fact]
    public async Task GodotApiReceivesOnlyProseAndResumeRestoresDifferentVariables()
    {
        const string content="keys,en,zh_CN\nA,[b]Welcome[/b] {player},\nB,<i>Welcome</i> %s,\nC,Continue $hero,\nD,Private,人工\n";
        var output=await Run(content,new ApiTranslationProvider(this),3);
        Assert.Equal(new[]{"Welcome","Continue"},sent);
        Assert.Contains(",[b]欢迎[/b] {player}",output);
        Assert.Contains(",<i>欢迎</i> %s",output);
        Assert.Contains(",继续 $hero",output);
        Assert.Contains("D,Private,人工",output);
        var next=await Run(content.Replace("{player}","{username}"),new ApiTranslationProvider(this),3,"again.zip");
        Assert.Contains(",[b]欢迎[/b] {username}",next);
        Assert.Equal(2,sent.Count);
    }

    [Fact]
    public async Task UnityBatchesOmitDuplicatesExistingIdsAndSmartStringBranches()
    {
        var model=new Model();
        var output=await Run("""
            Key,Id,English(en),Chinese(zh-CN),Shared Comments
            a,1,<color=#fff>Welcome</color> {user},,secret
            b,2,<b>Welcome</b> {other},,secret
            c,3,Continue,,secret
            d,4,Open,,secret
            e,5,Close,,secret
            f,6,Exit,,secret
            g,7,Private,已译,secret
            h,8,Private,,secret
            i,8,Private,,secret
            j,9,{n:plural:One|Many} left,,secret
            k,10,=Private,,secret
            l,11,Private {unclosed,,secret
            """,model,6);
        Assert.Equal(new[]{3,2},model.Calls);
        Assert.Contains(",<color=#fff>译Welcome</color> {user},secret",output);
        Assert.Contains(",<b>译Welcome</b> {other},secret",output);
        Assert.Contains("g,7,Private,已译,secret",output);
        Assert.DoesNotContain(",8,",output);
        Assert.DoesNotContain("__RPT_",output);
    }

    [Theory]
    [InlineData("译__RPT_0001____RPT_0000__")]
    [InlineData("译__RPT_0000____RPT_0001____RPT_0001__")]
    [InlineData("译__RPT_0000__")]
    [InlineData("译__RPT_0000____RPT_0001__{extra}")]
    [InlineData("=译__RPT_0000____RPT_0001__")]
    public async Task RejectBrokenCells(string bad)
    {
        Assert.False(CreatorCsv.CanResume("Welcome __RPT_0000__ __RPT_0001__",bad));
        var csv=Path.Combine(root.FullName,"test.csv");
        File.WriteAllText(csv,"keys,en\nA,Welcome {player} %d");
        using var stream=new MemoryStream();
        Assert.Equal(0,await CreatorCsv.ExportToStreamAsync(csv,stream,"en","zh-CN",(_,_)=>Task.FromResult(bad),default));
        stream.Position=0;
        using var zip=new ZipArchive(stream);
        using var reader=new StreamReader(zip.GetEntry("test.csv")!.Open());
        Assert.Equal("keys,en,zh_CN\nA,Welcome {player} %d,",await reader.ReadToEndAsync());
    }
}
