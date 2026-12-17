using System.IO.Compression;
using System.Text;
namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorReviewTests : IDisposable
{
    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("creator-review-");
    private string Input=>Path.Combine(root.FullName,"input.zip");
    private string Output=>Path.Combine(root.FullName,"reviewed.zip");
    private string Fonts=>Path.Combine(root.FullName,"fonts");
    private const string Table="game/tl/live_translator_japanese/live_translator/strings.rpy";
    public CreatorReviewTests()
    {
        Directory.CreateDirectory(Fonts);
        File.WriteAllText(Path.Combine(Fonts,"NotoSansCJKsc-Regular.otf"),"OTTO-synthetic-font-fixture");
        File.WriteAllText(Path.Combine(Fonts,"OFL.txt"),"SIL OPEN FONT LICENSE\nSynthetic test license fixture, not a real font distribution.\n");
    }
    public void Dispose()=>root.Delete(true);
    private CreatorReview Load(string suffix="")
    {
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"Library");
        using(var zip=ZipFile.Open(Input,ZipArchiveMode.Create))
        {
            void Add(string name,string text)
            {
                using var writer=new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
            Add(Table,"""
                # EN-CN Live Translator standalone native strings v1
                # Language pair: en -> ja

                translate live_translator_japanese strings:

                    old "Leave"
                    new "出る"

                    old "Hello [name] {i}again{/i}"
                    new "こんにちは [name] {i}またね{/i}"
                """+"\n"+suffix);
            Add("game/zz_translatorlab_switch.rpy","untrusted");
            Add("../escape.txt","untrusted");
            Add("game/other.rpy","untrusted");
            var report=new StringBuilder();
            CreatorReview.AppendLocation(report,"Leave","script.rpy:11 | script.rpy:22");
            Add("TranslatorLAB-report.txt",report.ToString());
        }
        return CreatorReview.Load(Input,default);
    }
    [Fact]
    public void IncrementalImportLeavesOldEmptyTagOutAndPreservesOtherRows()
    {
        Assert.Throws<InvalidDataException>(()=>Load("    old \"Found {} items\"\n    new \"{} 個\""));
        var before=File.ReadAllBytes(Input);
        var lines=new List<int>();
        var review=CreatorReview.LoadPrevious(Input,default,lines.Add);
        Assert.Single(lines);
        Assert.Equal(2,review.Rows.Count);
        Assert.All(review.Rows,row=>Assert.True(row.Valid));
        Assert.Equal(before,File.ReadAllBytes(Input));
    }

    [Fact]
    public void LegacyEmptyTagDoesNotAllowOtherTagChanges()
    {
        Assert.Throws<InvalidDataException>(()=>Load("    old \"Found {} items\"\n    new \"{} 個{nw}\""));
        Assert.Throws<InvalidDataException>(()=>CreatorReview.LoadPrevious(Input,default,_=>{}));
    }

    [Fact]
    public void CannotFlattenAnInheritedLanguagePackIntoOnlyItsStringTable()
    {
        Load();
        using(var archive=ZipFile.Open(Input,ZipArchiveMode.Update))
            archive.CreateEntry("game/tl/live_translator_japanese/zz_live_translator_source_fallback.rpy");
        Assert.Throws<InvalidDataException>(()=>CreatorReview.Load(Input,default));
    }

    [Fact]
    public async Task ManualCorrectionRebuildsOnlyApprovedResources()
    {
        var review=Load();
        var original=File.ReadAllBytes(Input);
        Assert.Equal("en",review.Source);
        Assert.Equal("ja",review.Target);
        Assert.Equal(2,review.Rows.Count);
        var row=review.Rows.Single(r=>r.Original=="Leave");
        Assert.False(row.Changed);
        row.Value="離れる";
        Assert.True(row.Changed);
        await review.SaveAsync(Output,default,Fonts);
        var saved=CreatorReview.Load(Output,default);
        var changed=saved.Rows.Single(r=>r.Original=="Leave");
        Assert.Equal("離れる",changed.Value);
        Assert.Equal("script.rpy:11 | script.rpy:22",changed.Location);
        Assert.Equal(original,File.ReadAllBytes(Input));
        using var result=ZipFile.OpenRead(Output);
        Assert.Null(result.GetEntry("../escape.txt"));
        Assert.Null(result.GetEntry("game/other.rpy"));
        using var reader=new StreamReader(result.GetEntry("game/zz_translatorlab_switch.rpy")!.Open());
        Assert.Contains("ctrl_shift_K_l",reader.ReadToEnd());
    }
    [Theory]
    [InlineData("")]
    [InlineData("こんにちは [other] {i}またね{/i}")]
    [InlineData("こんにちは [name] {b}またね{/b}")]
    [InlineData("こんにちは [name] {i}またね{/i}[other]")]
    [InlineData("こんにちは [name] {i}またね{/i}{a=jump:next}Link{/a}")]
    public async Task RejectEditedTagsOrMissingVariables(string proposal)
    {
        var review=Load();
        review.Rows[1].Value=proposal;
        Assert.False(review.Rows[1].Valid);
        await Assert.ThrowsAsync<InvalidDataException>(()=>review.SaveAsync(Output,default,Fonts));
        Assert.False(File.Exists(Output));
    }
    [Theory]
    [InlineData("    $ persistent.value = True")]
    [InlineData("    old \"Leave\"\n    new \"Other\"")]
    [InlineData("    old \"Goodbye\"")]
    public void RejectStatementsDuplicateOrIncompletePair(string extra)=>
        Assert.Throws<InvalidDataException>(()=>Load(extra));
    [Fact]
    public async Task NeverReplaceZipOrLeavePartialOnCancel()
    {
        var review=Load();
        await Assert.ThrowsAsync<IOException>(()=>review.SaveAsync(Input,default,Fonts));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>review.SaveAsync(Output,new CancellationToken(true),Fonts));
        Assert.False(File.Exists(Output));
    }
}
