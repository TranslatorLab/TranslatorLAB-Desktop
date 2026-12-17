namespace EnCn.LiveTranslator.App.Tests;

public class CreatorRenPySentenceTests
{
    private static ProtectedText Protect(string text)=>RenPyTextProtector.Protect(text,renPySyntax:true);

    [Theory]
    [InlineData("Wait{w=0.5} for [player]")]
    [InlineData("Press {b}Enter{/b} now")]
    [InlineData("Hello [[player] [player]")]
    [InlineData("[a] [b] [c] [d] [e] hello")]
    [InlineData("Hi [a]\nthere")]
    [InlineData("[name]!")]
    [InlineData("Hi ⟦0⟧ [a]")]
    public void ExcludesComplexLines(string text)=>Assert.False(CreatorRenPySentence.Eligible(Protect(text)));

    [Theory]
    [InlineData("你好⟦0⟧")]
    [InlineData("你好⟦1⟧⟦0⟧")]
    [InlineData("你好⟦0⟧⟦1⟧⟦1⟧")]
    [InlineData("你好⟦0⟧⟦1⟧{w}")]
    [InlineData("你好⟦0⟧⟦1⟧[unknown]")]
    [InlineData("⟦0⟧ ⟦1⟧")]
    public void RejectsDamagedResults(string value)
    {
        var p=Protect("[name] has [bag['key']!q] keys.");
        Assert.True(CreatorRenPySentence.Eligible(p));
        var sentence=CreatorRenPySentence.Create(p.Text);
        Assert.Equal(p.Text,sentence.Restore(sentence.Masked));
        Assert.Null(sentence.Restore(value));
    }

    private class Model:ITranslationProvider,ITranslationProviderCapacity
    {
        public string DisplayName=>"fixture";
        public int MaximumBatchItems=>30;
        public long MaximumBatchUtf8Bytes=>12000;
        public List<string[]> Calls{get;}=[];
        public TimeSpan MinimumRequestInterval(AppSettings settings)=>TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token)
        {
            Calls.Add(items.Select(x=>x.Text).ToArray());
            return Task.FromResult<IReadOnlyDictionary<string,string>>(items.ToDictionary(x=>x.Id,x=>x.Text switch{
                "Hello ⟦0⟧"=>"你好⟦0⟧",
                "Goodbye ⟦0⟧"=>"再见",
                "Goodbye __RPT_0000__"=>"再见 __RPT_0000__",
                _=>throw new InvalidOperationException()
            }));
        }
    }
    private sealed class Local:Model,ILocalRenPySentenceProvider { }

    [Fact]
    public async Task OnlyRetryDamagedSentenceAndCacheRestoredResults()
    {
        var model=new Local();
        var cache=new Dictionary<string,string>();
        var batch=new CreatorBatch(CreatorFormat.RenPyProject,new(),model,cache,TextWriter.Null,null);
        var remote=new CreatorBatch(CreatorFormat.RenPyProject,new(),new Model(),cache,TextWriter.Null,null);
        string[] lines=["Hello [player]","Goodbye [player]"];
        Assert.Equal("Hello __RPT_0000__",remote.ProjectInput(Protect(lines[0])));
        await batch.PrepareAsync(lines.Select(s=>batch.ProjectInput(Protect(s))),default);
        Assert.Equal("你好[player]",await batch.TranslateProjectAsync(lines[0],default));
        Assert.Equal("再见 [player]",await batch.TranslateProjectAsync(lines[1],default));
        Assert.Equal(2,cache.Count);
        Assert.Equal(2,model.Calls.Count);
        Assert.Equal("Goodbye __RPT_0000__",Assert.Single(model.Calls[1]));
    }
}
