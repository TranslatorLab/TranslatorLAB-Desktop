using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RenPyQuotedTemplateTests
{
    [Theory]
    [InlineData("«{}»")]
    [InlineData("“{}”")]
    [InlineData("‘{}’")]
    [InlineData("「{}」")]
    [InlineData("『{}』")]
    [InlineData("'{}'")]
    [InlineData("\"{}\"")]
    public async Task QuotedFieldsAreAtomicAndReusable(string field)
    {
        string source=$"Bring {field} to {field}.";
        var draft=Assert.IsType<ProtectedText>(CreatorRenPy.PrepareForTranslation(source));
        Assert.Equal(new[]{field,field},draft.Tokens.Values.ToArray());
        Assert.DoesNotContain("{",draft.Text);
        Assert.True(CreatorRenPySentence.Eligible(draft));
        var sentence=CreatorRenPySentence.Create(draft.Text);
        Assert.Equal("Bring ⟦0⟧ to ⟦1⟧.",sentence.Masked);
        Assert.Null(sentence.Restore("把⟦1⟧交给⟦0⟧。"));
        Assert.Equal(draft.Text,sentence.Restore(sentence.Masked));
        string expected=$"把{field}交给{field}。";
        var result=await CreatorRenPy.TranslateCheckedAsync(source,(s,_)=>Task.FromResult(
            s.Replace("Bring ","把").Replace(" to ","交给").Replace(".","。")),default,false);
        Assert.Equal(expected,result);
        Assert.True(CreatorReview.Safe(source,expected));
        Assert.Null(RenPyTextProtector.Restore(draft.Text+"}",draft));
        Assert.Null(RenPyTextProtector.Restore(draft.Text.Replace("0000","0001"),draft));
    }

    [Theory]
    [InlineData("把«{}»交给“{}”{nw}")]
    [InlineData("把«{}»交给“{}”[mc]")]
    [InlineData("把«{}»交给“{}”}")]
    [InlineData("把«{}»交给“{}”{}")]
    [InlineData("把«{}»交给“{}”“{}”")]
    [InlineData("把«{}»交给他")]
    [InlineData("把“{}”交给«{}»")]
    [InlineData("把«{0}»交给“{}”")]
    [InlineData("把«{}»交给“{name}”")]
    public void RejectDamagedTemplate(string value)
    {
        const string original="Bring «{}» to “{}”";
        Assert.False(RenPyTextProtector.HasSameRenPyControls(original,value));
        Assert.False(CreatorReview.Safe(original,value));
    }

    [Theory]
    [InlineData("You found “{}” in the chest.", "You found __RPT_0000__ in the storage chest.")]
    [InlineData("Put «{}» in the chest!", "Put __RPT_0000__ in the storage chest!")]
    [InlineData("Take «{}» from the chest", "Take __RPT_0000__ from the storage chest")]
    [InlineData("Bring «{}» to «{}».", "Deliver __RPT_0000__ to __RPT_0001__.")]
    [InlineData("He felt pain in his chest.", "He felt pain in his chest.")]
    [InlineData("You found [name] in the chest.", "You found __RPT_0000__ in the chest.")]
    [InlineData("Put «{}» in the chest cavity.", "Put __RPT_0000__ in the chest cavity.")]
    public void DisambiguateOnlyExplicitEnglishTemplates(string source,string expected)
    {
        var p=RenPyTextProtector.Protect(source,renPySyntax:true);
        Assert.Equal(expected,CreatorRenPySentence.ModelInput(p,"en"));
        Assert.Equal(expected,CreatorRenPySentence.ModelInput(p,"auto"));
        Assert.Equal(p.Text,CreatorRenPySentence.ModelInput(p,"de"));
    }

    [Theory]
    [InlineData("notify_queue.append")]
    [InlineData("notification_queue.append")]
    [InlineData("notifications.append")]
    [InlineData("renpy.notify")]
    [InlineData("Notify")]
    public void ReadExplicitlyMarkedNotification(string receiver)
    {
        var code=receiver+"""(__("Bring «{}» to «{}».").format(__("Silver Key"), _("Old Tower")))""";
        var rows=new List<string>();
        Assert.True(RenPySourceReader.ReadMarkedContainer(code,default,rows.Add));
        Assert.Equal(new[]{"Bring «{}» to «{}».","Silver Key","Old Tower"},rows);
        rows.Clear();
        using var reader=new StringReader("label start:\n    $ "+code);
        RenPySourceReader.Scan(reader.ReadLine,"sample",default,(t,_,_,_)=>rows.Add(t));
        Assert.Equal(new[]{"Bring «{}» to «{}».","Silver Key","Old Tower"},rows);
    }

    [Fact]
    public void NeverMineArbitraryQueuesOrCallbacks()
    {
        var rows=new List<string>();
        RenPySourceReader.ReadMarkedContainer("""
            events.append(__("Open «{}»").format(__("Secret message")))
            notify_queue.append(__("Open «{}»").format(callback(_("Secret callback"))))
            notify_queue.append(__("Open «{}»").format("secret/file.png"))
            notify_queue.append(__("Open «{}»").format(__("Extra name"),__("Other name")))
            notify_queue.append(__("Open {}").format(__("Bare field")))
            # notify_queue.append(__("Open «{}»").format(__("Comment")))
            """,default,rows.Add);
        Assert.Empty(rows);
    }

    [Theory]
    [InlineData("Hello {}")]
    [InlineData("Hello «{}”")]
    [InlineData("Hello «{}» and {}")]
    [InlineData("Hello «{}» {w}")]
    [InlineData("Hello «{}» [name]")]
    [InlineData("Hello «{}» }")]
    public void RejectAmbiguousSources(string source)
        => Assert.Null(CreatorRenPy.PrepareForTranslation(source));
}
