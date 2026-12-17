namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorRenPyContextTests
{
    private sealed class Local:ILocalRenPySentenceProvider,ITranslationProviderCapacity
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
                "Press ⟦0⟧ or ⟦1⟧."=>"按⟦0⟧或⟦1⟧。",
                "Press ⟦0⟧."=>"丢了",
                "Press __RPT_0000__."=>"按__RPT_0000__。",
                "Wait… for me!"=>"等等……等我！",
                "Stay… here!"=>"留在这里！",
                "Stay__RPT_0000__ here!"=>"留在__RPT_0000__这里！",
                _=>throw new InvalidOperationException(x.Text)
            }));
        }
    }

    [Theory]
    [InlineData("Press Enter to continue.", "Enter")]
    [InlineData("Press 'ESC' to quit.", "ESC")]
    [InlineData("Hold the Shift key to run.", "Shift")]
    [InlineData("Please tap F12.", "F12")]
    public void UnstyledKeyboardInstructions(string line,string key)
    {
        var p=CreatorRenPy.PrepareForTranslation(line)!;
        var context=CreatorRenPyContext.TryCreate(p)!;
        Assert.Equal(key,Assert.Single(context.Keys));
        Assert.Equal(line,context.Expand(context.Input[CreatorRenPyContext.KeyPrefix.Length..]));
    }

    [Fact]
    public async Task ReusesContextButRestoresEachOriginalAndOnlyRetriesBrokenItems()
    {
        string[] sources=["Press {b}Enter{/b} or {i}Tab{/i}.","Press {color=#abc}Esc{/color} or {u}F12{/u}.",
            "Wait{w=0.5} for me!","Wait{w} for me!","Stay{w=.4} here!","Press {b}End{/b}."];
        string[] expected=["按{b}Enter{/b}或{i}Tab{/i}。","按{color=#abc}Esc{/color}或{u}F12{/u}。",
            "等等{w=0.5}等我！","等等{w}等我！","留在{w=.4}这里！","按{b}End{/b}。"];
        var model=new Local();
        var cache=new Dictionary<string,string>();
        var batch=new CreatorBatch(CreatorFormat.RenPyProject,new(),model,cache,TextWriter.Null,null);
        await batch.PrepareAsync(sources.Select(s=>batch.ProjectInput(CreatorRenPy.PrepareForTranslation(s)!)),default);
        for(int i=0;i<sources.Length;i++)
            Assert.Equal(expected[i],await batch.TranslateProjectAsync(sources[i],default));
        Assert.Equal(4,cache.Count);
        Assert.Equal(2,model.Calls.Count);
        Assert.Equal(4,model.Calls[0].Length);
        Assert.Equal(2,model.Calls[1].Length);
    }

    [Theory]
    [InlineData("Go...{w}... now!")]
    [InlineData("Go...{w} now!")]
    [InlineData("Go{w=.5}... now!")]
    [InlineData("Go…{w=1} now!")]
    [InlineData("Go{w}… now!")]
    [InlineData("Go{w} now!")]
    public void ExistingEllipsisStaysOnCorrectSide(string line)
    {
        var p=CreatorRenPy.PrepareForTranslation(line)!;
        Assert.NotNull(CreatorRenPyContext.TryCreate(p));
        Assert.Equal("Go… now!",CreatorRenPyContext.PauseMask(p.Text));
        var plan=new CreatorRenPySentence("Go… now!",[],p.Text);
        Assert.Equal(p.Text,plan.Restore("Go…… now!"));
        foreach(string bad in new[]{"去吧","去……","……去吧","去……吧……","去……吧{nw}","去……[x]吧","去……⟦0⟧吧"})
            Assert.Null(plan.Restore(bad));
    }

    [Theory]
    [InlineData("{w}Wait")]
    [InlineData("Wait{w}")]
    [InlineData("Wait{w} for {w}me!")]
    [InlineData("No..{w}. please")]
    [InlineData("Hold space to continue.")]
    [InlineData("Please enter to continue.")]
    [InlineData("Press the button to continue.")]
    [InlineData("Tap Space Mountain.")]
    [InlineData("No......{w} please")]
    [InlineData("Wait... now{w} please")]
    [InlineData("Go{w=abc} now!")]
    [InlineData("Look{p} here")]
    [InlineData("Press {b}Confirm{/b}.")]
    [InlineData("Use {b}space{/b} wisely.")]
    [InlineData("You should {b}Enter{/b} the room.")]
    [InlineData("Press {b}Enter{/i}.")]
    [InlineData("Press {a=link}Enter{/a}.")]
    [InlineData("Press {b}Enter{/b} now [name].")]
    public void LeaveOtherCasesAlone(string line)=>
        Assert.Null(CreatorRenPyContext.TryCreate(RenPyTextProtector.Protect(line,renPySyntax:true)));
}
