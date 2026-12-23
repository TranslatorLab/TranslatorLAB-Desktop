using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class CacheDraftErrorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "drafts-" + Guid.NewGuid().ToString("N"));
    private string JsonPath => Path.Combine(_root, "translations.json");
    private string Backups => Path.Combine(_root, "language-repairs");
    private const string Future = "I'll call you as soon as I arrive at the hotel.";
    private const string Wrong = "Te llamaré en cuanto llega al hotel.";
    private const string Correct = "Te llamaré en cuanto llegue al hotel.";
    private static string Key(string text, string context = "", string target = "es", string kind = "dialogue") =>
        TranslationCache.Key("auto", target, kind, context, text);
    private static string Location(int line, string layer = "", string script = "story") =>
        RenPyNativeLanguageContext.Scope(layer, $"renpy:game/{script}.rpy:{line}:game/{script}.rpy:700:3#say");

    private const string LongSentence = "P-please stay here by the door until the little green light turns on.";

    [Theory]
    [InlineData(LongSentence, "P", true)]
    [InlineData("Please stay here by the front door until the light turns on.", " p ", true)]
    [InlineData("“Would you mind opening the window before we start?”", "W", true)]
    [InlineData(LongSentence, "好", false)]
    [InlineData(LongSentence, "OK", false)]
    [InlineData(LongSentence, "P!", false)]
    [InlineData(LongSentence, "...", false)]
    [InlineData(LongSentence, "Ｐ", false)]
    [InlineData(LongSentence, " ", false)]
    [InlineData("P", "P", false)]
    [InlineData("The Forgotten Path Beyond the Last Mountain Pass", "P", false)]
    [InlineData("The Forgotten Path Beyond the Last Mountain Pass!", "P", false)]
    [InlineData("THIS IS THE TITLE THAT WILL APPEAR IN THE NEXT CHAPTER.", "T", false)]
    [InlineData("Leave the cottage and find your friend in the forest", "L", false)]
    [InlineData("Press the key on the left to open the next menu.", "P", false)]
    [InlineData("Use P to open the notebook and read the next page.", "P", false)]
    [InlineData("The button for the next page is shown at the bottom.", "B", false)]
    [InlineData("if (ready) return the value stored in the current buffer.", "R", false)]
    [InlineData("Please wait here until [name] returns from the village.", "P", false)]
    [InlineData("{i}Please wait here until the doctor comes back again.{/i}", "P", false)]
    [InlineData("...!? ...!? ...!? ...!? ...!? ...!? ...!? ...!? ...!?", "P", false)]
    [InlineData("The the the the the the the the the the the the.", "P", false)]
    [InlineData("Le petit garçon est rentré chez lui après la longue promenade.", "P", false)]
    public void SingleLatinLetterOnlyRejectsEnglishProse(string source, string result, bool reject)
    {
        foreach (var language in new[] { "auto", "en" })
        foreach (var target in new[] { "zh-CN", "zh-TW" })
        foreach (var kind in new[] { "dialogue", "menu", "ui" })
            Assert.Equal(reject,TranslationCache.HasDefiniteDraftError(language,target,kind,source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","name",source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","ja","dialogue",source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("de","zh-CN","dialogue",source,result));
    }

    [Theory]
    [InlineData("dialogue")]
    [InlineData("menu")]
    [InlineData("ui")]
    public async Task LostSentenceCannotBecomeOrRemainADraftButProtectedEditsSurvive(string kind)
    {
        string Entry(string context) => Key(LongSentence,context,"zh-CN",kind);
        var entries = new[] { "bad", "manual", "final", "unknown" }.ToDictionary(Entry, _ => "P");
        var qualities = new Dictionary<string,int> { [Entry("bad")]=0, [Entry("manual")]=200, [Entry("final")]=100 };
        var original = Write(entries,qualities);
        var cache = new TranslationCache(JsonPath);
        Assert.Equal(1,cache.RejectedDraftErrorCount);
        Assert.Equal(original,File.ReadAllBytes(JsonPath));
        Assert.Equal(original,File.ReadAllBytes(Assert.Single(Directory.GetFiles(Backups))));
        Assert.False(cache.TryGet("auto","zh-CN",kind,"bad",LongSentence,out _));
        Assert.False(cache.CanPublishChapterLine("auto","zh-CN",kind,"bad",LongSentence,"P"));
        Assert.False(cache.Publish("auto","zh-CN",kind,"bad",LongSentence,"P",
            TranslationResultQuality.MachineDraft,true).CandidateAccepted);
        const string correct = "请在门边等到小绿灯亮起来。";
        Assert.True(cache.Publish("auto","zh-CN",kind,"bad",LongSentence,correct,
            TranslationResultQuality.MachineDraft,true).CandidateAccepted);
        Assert.True(cache.Publish("auto","zh-CN",kind,"newManual",LongSentence,"P",
            TranslationResultQuality.Curated,true).CandidateAccepted);
        await cache.SavePendingAsync(default);
        var reopened = new TranslationCache(JsonPath);
        Assert.Equal(0,reopened.RejectedDraftErrorCount);
        foreach (var context in new[] { "bad", "manual", "final", "unknown", "newManual" })
        {
            Assert.True(reopened.TryGet("auto","zh-CN",kind,context,LongSentence,out var value));
            Assert.Equal(context=="bad" ? correct : "P",value);
        }
    }

    [Theory]
    [InlineData("es", Future, Wrong, true)]
    [InlineData("es", Future, Correct, false)]
    [InlineData("es", "I will send a text when I return.", "Te escribiré tan pronto como vuelve.", true)]
    [InlineData("es", "I will call you when I arrive.", "Te llamo tan pronto como llega.", true)]
    [InlineData("es", "I will send a text when I return.", "Te escribiré en cuanto vuelva.", false)]
    [InlineData("es", "She smiles as soon as he arrives.", "Sonríe en cuanto llega.", false)]
    [InlineData("es", "I will show you when she returns.", "Te lo enseño en cuanto regresa.", false)]
    [InlineData("es", "I'm 31 years old.", "Soy 31.", true)]
    [InlineData("es", "I am 23.", "Soy 23.", false)]
    [InlineData("es", "I am 23.", "Tengo 23 años.", false)]
    [InlineData("es", "I will forward the report.", "Le reenviaré el informe.", true)]
    [InlineData("es", "I'll send a file after I finish.", "Me enviaré un archivo al terminar.", true)]
    [InlineData("es", "I will write a letter when I arrive in Paris.", "Te escribiré una carta cuando llegue a París.", true)]
    [InlineData("es", "I'll send a photo to you.", "Te enviaré una foto.", false)]
    [InlineData("es", "I'll send you the email.", "Te enviaré el correo.", false)]
    [InlineData("es", "I will write a note to myself.", "Me escribiré una nota.", false)]
    [InlineData("es", "I'll send a text as soon as I get home.", "Enviaré un mensaje en cuanto llegue a casa.", false)]
    [InlineData("fr", "After reading the book, he left.", "Après avoir lut le livre, il est parti.", true)]
    [InlineData("fr", "After reading the book, he left.", "Après avoir lu le livre, il est parti.", false)]
    [InlineData("fr", "After washing the car, she left.", "Après avoir laveé la voiture, elle est partie.", true)]
    [InlineData("fr", "After creating a file, save it.", "Après avoir créé un fichier, enregistrez-le.", false)]
    [InlineData("fr", "After struggling for an hour, I won.", "Après avoir lutteé une heure, j’ai gagné.", true)]
    [InlineData("fr", "After struggling for a while, she got up.", "Après avoir un peu lutiné, elle se leva.", true)]
    [InlineData("fr", "After fighting, he left.", "Après avoir luté, il est parti.", true)]
    [InlineData("fr", "After struggling, he left.", "Après avoir lutté, il est parti.", false)]
    [InlineData("fr", "After sealing the jar, he left.", "Après avoir luté le pot, il est parti.", false)]
    [InlineData("fr", "After a rest, he read.", "Après le repos, il lut.", false)]
    [InlineData("zh-CN", "You can leave and forget this ever happened.", "你可以离开，忘记这件事从未发生过。", true)]
    [InlineData("zh-TW", "Forget it ever happened.", "忘記這件事從未發生過。", true)]
    [InlineData("zh-CN", "Forget it ever happened.", "就当这件事从未发生过。", false)]
    [InlineData("zh-CN", "Forget this never happened.", "忘记这件事从未发生过。", false)]
    [InlineData("zh-CN", "After a pause, [hero] straightened her back.", "停顿过后， [hero] 她挺直了背。", true)]
    [InlineData("zh-CN", "[actor] shook his head.", "[actor] 他摇了摇头。", true)]
    [InlineData("zh-CN", "[actor] shook his head.", "[actor]摇了摇头。", false)]
    [InlineData("zh-CN", "[actor] saw her walk in.", "[actor] 看见她走进来。", false)]
    [InlineData("zh-CN", "[actor], she ran away.", "[actor] 她跑了。", false)]
    [InlineData("zh-CN", "[actor] ran away.", "[other] 她跑了。", false)]
    public void HighConfidenceOnly(string target, string source, string translated, bool reject)
    {
        foreach (var language in new[] { "auto", "en" })
            foreach (var kind in new[] { "dialogue", "menu" })
                Assert.Equal(reject, TranslationCache.HasDefiniteDraftError(language, target, kind, source, translated));
        Assert.False(TranslationCache.HasDefiniteDraftError("de", target, "dialogue", source, translated));
        Assert.False(TranslationCache.HasDefiniteDraftError("en", "pt", "dialogue", source, translated));
        Assert.False(TranslationCache.HasDefiniteDraftError("en", target, "name", source, translated));
        Assert.False(TranslationCache.HasDefiniteDraftError("en", target, "ui", source, translated));
    }

    [Fact]
    public async Task QuarantinePreservesProvenanceAndCanReplaceOnlyTheBadDraft()
    {
        var keys = new[] { "draft", "edited", "final", "unknown" }.Select(context => Key(Future, context)).ToArray();
        var entries = keys.ToDictionary(k => k, _ => Wrong);
        var qualities = new Dictionary<string, int> { [keys[0]]=0, [keys[1]]=200, [keys[2]]=100 };
        var original = Write(entries, qualities);
        var cache = new TranslationCache(JsonPath);
        Assert.Equal(1, cache.RejectedDraftErrorCount);
        Assert.Equal(0, cache.RejectedLanguageEntryCount);
        Assert.Equal(original, File.ReadAllBytes(JsonPath));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Backups))));
        Assert.False(cache.TryGet("auto","es","dialogue","draft",Future,out _));
        Assert.False(cache.Publish("auto","es","dialogue","draft",Future,Wrong,
            TranslationResultQuality.MachineDraft,true).CandidateAccepted);
        Assert.True(cache.Publish("auto","es","dialogue","draft",Future,Correct,
            TranslationResultQuality.MachineDraft,false).CandidateAccepted);
        await cache.SavePendingAsync(default);
        var reopened = new TranslationCache(JsonPath);
        Assert.Equal(0, reopened.RejectedDraftErrorCount);
        Assert.Single(Directory.GetFiles(Backups));
        foreach (var context in new[] { "draft", "edited", "final", "unknown" })
        {
            Assert.True(reopened.TryGet("auto","es","dialogue",context,Future,out var value));
            Assert.Equal(context=="draft" ? Correct : Wrong, value);
        }
    }

    [Fact]
    public void FailedBackupCannotMutateSource()
    {
        var original = Write(new() { [Key(Future)] = Wrong }, new() { [Key(Future)] = 0 });
        File.WriteAllText(Backups, "occupied");
        Assert.ThrowsAny<IOException>(() => new TranslationCache(JsonPath));
        Assert.Equal(original, File.ReadAllBytes(JsonPath));
    }

    [Fact]
    public async Task NativeRepairsBackUpBothFilesAndLeaveUnrelatedPairsIntact()
    {
        var game = Path.Combine(_root,"game");
        RenPyNativeTranslationStore Store() => new(game,"auto","es");
        var store = Store();
        await store.SaveAsync(new Dictionary<string,string> { [Key(Future)]=Wrong },
            new Dictionary<string,TranslationResultQuality> { [Key(Future)] = TranslationResultQuality.MachineDraft },
            new Dictionary<string,string>(), 4, default);
        var file = Path.Combine(store.ManagedDirectory,"strings.rpy");
        var native = File.ReadAllBytes(file);
        const string other = "After reading this, she left.";
        var key = Key(other, target:"fr");
        var original = Write(new() { [key]="Après avoir lut cela, elle partit." }, new() { [key]=0 });
        var cache = new TranslationCache(JsonPath, Store());
        Assert.Equal(1, cache.RejectedDraftErrorCount);
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Backups))));
        Assert.Equal(native, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(game,"LiveTranslatorData","language-repairs")))));
        Assert.True(cache.TryGet("auto","fr","dialogue",other,out _));
        Assert.False(cache.TryGet("auto","es","dialogue",Future,out _));
        await cache.SavePendingAsync(default);
        Assert.Equal(0, new TranslationCache(JsonPath, Store()).RejectedDraftErrorCount);
        Assert.DoesNotContain(Key(Future), Store().Load()!.Entries.Keys);
    }

    [Fact]
    public void LibraryIgnoresBadDraftsInExistingMemoryWithoutRewritingHistory()
    {
        GameLibrary.IsolatedRoot.Value = Path.Combine(_root, "Library");
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(_root, "sample")).FullName;
            var game = Directory.CreateDirectory(Path.Combine(source, "game")).FullName;
            var exe = Path.Combine(source, "Sample.exe");
            File.WriteAllText(exe, "fixture");
            File.WriteAllText(Path.Combine(game, "script.rpy"), "label start:\n    return\n");
            var library = new GameLibrary(new GameInfo(GameEngineKind.RenPy,exe,source,game,"sample"),default);
            Directory.CreateDirectory(library.Data);
            var memory = Path.Combine(library.Data, "memory-" + GameLibrary.Hash("auto\u001ees\u001e") + ".json");
            var entries = new Dictionary<string,string>
            {
                [Key(Future)] = Wrong,
                [Key("How old are you?",Location(88))] = "¿Cuántos años tienes?",
                [Key("I am 32.",Location(89))] = "Soy 32.",
                [Key("Hello")] = "Hola"
            };
            var bytes = Write(entries, entries.Keys.ToDictionary(k=>k,_=>0));
            File.WriteAllBytes(memory,bytes);
            File.WriteAllBytes(Path.Combine(library.Data,"translations.json"),bytes);
            var other = TranslationCache.OpenLibrary(library,"auto","fr",default);
            Assert.Equal(0, other.RejectedDraftErrorCount);
            var cache = TranslationCache.OpenLibrary(library,"auto","es",default);
            Assert.Equal(2, cache.RejectedDraftErrorCount);
            Assert.False(cache.TryGet("auto","es","dialogue",Future,out _));
            Assert.False(cache.TryGet("auto","es","dialogue",Location(89),"I am 32.",out _));
            Assert.True(cache.TryGet("auto","es","dialogue","Hello",out var hello));
            Assert.Equal("Hola",hello);
            Assert.Equal(bytes,File.ReadAllBytes(memory));
        }
        finally { GameLibrary.IsolatedRoot.Value = null; }
    }

    [Fact]
    public void NumbersAloneAreNotEvidenceOfAge()
    {
        const string age = "I am 23.";
        const string question = "How old are you?";
        Assert.True(TranslationCache.HasDefiniteDraftError("auto","es","dialogue",age,"Soy 23.",question));
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","es","dialogue",age,"Soy 23.",question+"\nWhat is your number?"));
        var contexts = new[] { Location(82), Location(82,"second"), Location(82,script:"another"), Location(105), "" };
        var entries = contexts.ToDictionary(c => Key(age,c), _ => "Soy 23.");
        entries.Add(Key(question, Location(80)), "¿Cuántos años tienes?");
        Write(entries, entries.Keys.ToDictionary(k=>k,_=>0));
        var cache = new TranslationCache(JsonPath);
        Assert.Equal(1, cache.RejectedDraftErrorCount);
        foreach (var context in contexts)
            Assert.Equal(context!=contexts[0], cache.TryGet("auto","es","dialogue",context,age,out _));
    }

    private byte[] Write(Dictionary<string,string> entries, Dictionary<string,int> qualities)
    {
        Directory.CreateDirectory(_root);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version=5, revision=7, entries, qualities });
        File.WriteAllBytes(JsonPath, bytes);
        return bytes;
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
