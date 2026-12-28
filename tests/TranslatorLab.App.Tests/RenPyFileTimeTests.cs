using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RenPyFileTimeTests
{
    private const string Format = "{#file_time}%A, %B %d %Y, %H:%M";

    [Theory]
    [InlineData(Format)]
    [InlineData("{#file_time}%A, %d %B %Y, %H:%M")]
    [InlineData("{#file_time}%d %b %Y  ·  %H:%M")]
    [InlineData("{#file_time}%m/%d/%Y  %I:%M %p")]
    [InlineData("{#file_time}%Y-%m-%d")]
    public void FileTimeDirectiveSequencesNeedNoProvider(string source)
    {
        Assert.True(RenPyTextProtector.DisplayControlOnly(source));
        var masked = RenPyTextProtector.Protect(source, renPySyntax:true);
        Assert.DoesNotContain("%",masked.Text);
        Assert.Equal(source,RenPyTextProtector.Restore(masked.Text,masked));
        Assert.True(RenPyTextProtector.HasSameRenPyControls(source,source));
    }

    [Theory]
    [InlineData("{#file_time}Saved at %H:%M")]
    [InlineData("{#file_time}{#weekday}Day {0} {#month}{1} {2}:{3}")]
    [InlineData("{#file_time}%H:%M on the last day")]
    [InlineData("{{#file_time}}Warning {0}")]
    [InlineData("{#file_time}Slot %d")]
    [InlineData("{#file_time}%Y-%Q")]
    [InlineData("{#file_time}%Y-%m%")]
    [InlineData("{#other}%Y-%m")]
    public void KeepVisibleLabelsOtherTagsAndUnknownCodes(string text) =>
        Assert.False(RenPyTextProtector.DisplayControlOnly(text));

    [Fact]
    public void PreserveDirectivesInsideVisibleLabels()
    {
        const string text="{#file_time}Saved at %H:%M";
        var protectedText=RenPyTextProtector.Protect(text,renPySyntax:true);
        Assert.Contains("Saved at",protectedText.Text);
        Assert.DoesNotContain("%",protectedText.Text);
        Assert.Equal("{#file_time}保存于 %H:%M",
            RenPyTextProtector.Restore(protectedText.Text.Replace("Saved at","保存于"),protectedText));
    }

    [Theory]
    [InlineData("{#file_time}%A, %B %d")]
    [InlineData("{#file_time}%A, %B %d# %Y, %H:%M")]
    [InlineData("{#file_time}%A, %B %d %年, %日:%分")]
    [InlineData("{#file_time}%A, %B %d %Y, %m:%M")]
    [InlineData("{#file_time}%A, %B %d %Y, %H:%M %M")]
    public void RejectMachineCorruptionAndPreserveHumanHistory(string broken)
    {
        Assert.False(RenPyTextProtector.HasSameRenPyControls(Format,broken));
        Assert.True(RenPyTextProtector.DamagedUiTemplate(["en","zh-CN","ui",Format],broken));
        Assert.False(RenPyTextProtector.DamagedUiTemplate(["en","zh-CN","dialogue",Format],broken));
        Assert.True(RenPyTextProtector.HasSameRenPyControls(Format,broken,checkTemplateTags:false));
        Assert.True(RenPyTextProtector.HasSameRenPyControls(Format,"{#file_time}%Y年%B%d日 %A %H:%M"));
    }

    [Fact]
    public async Task OnlyDamagedDraftIsBackedUp()
    {
        var folder=Directory.CreateTempSubdirectory("renpy-file-time-");
        try
        {
            var game=Directory.CreateDirectory(Path.Combine(folder.FullName,"game")).FullName;
            var path=Path.Combine(folder.FullName,"translations.json");
            string Key(string t) => TranslationCache.Key("en","zh-CN","ui","",t);
            string[] inputs=[Format,"{#file_time}%Y-%m-%d","{#file_time}%d/%m/%Y","{#file_time}%H:%M"];
            var entries=inputs.ToDictionary(Key,_=>"{#file_time}%d");
            entries[Key(inputs[3])]=inputs[3];
            var qualities=new Dictionary<string,int>{{Key(Format),0},{Key(inputs[1]),200},{Key(inputs[2]),100},{Key(inputs[3]),0}};
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new{version=5,revision=1,entries,qualities});
            File.WriteAllBytes(path,bytes);
            var store = new RenPyNativeTranslationStore(game,"en","zh-CN");
            var cache = new TranslationCache(path,store);
            Assert.Equal(1,cache.RejectedDraftErrorCount);
            Assert.Equal(bytes,File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(folder.FullName,"language-repairs")))));
            Assert.False(cache.Publish("en","zh-CN","ui","",Format,"{#file_time}%d",TranslationResultQuality.MachineDraft,true).CandidateAccepted);
            await cache.SavePendingAsync(default);
            using var saved=JsonDocument.Parse(File.ReadAllBytes(path));
            var kept=saved.RootElement.GetProperty("entries");
            Assert.False(kept.TryGetProperty(Key(Format),out _));
            foreach(var text in inputs.Skip(1)) Assert.Equal(entries[Key(text)],kept.GetProperty(Key(text)).GetString());
        }
        finally { folder.Delete(true); }
    }
}
