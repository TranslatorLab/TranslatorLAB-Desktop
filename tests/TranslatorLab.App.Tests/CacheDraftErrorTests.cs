using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class CacheDraftErrorTests : IDisposable
{
    private const string EchoLine = "I thought you said the parcel would arrive on Friday.";

    [Theory]
    [InlineData(EchoLine, EchoLine, true)]
    [InlineData("But you said the train would stop at every station. The sign says otherwise. That means we still need to change trains.", "But you said the train would stop at every station. The sign says otherwise. That means we still need to change trains.", true)]
    [InlineData(EchoLine, "i THOUGHT YOU SAID THE PARCEL WOULD ARRIVE ON FRIDAY！", true)]
    [InlineData("Wait for us, you mean?", "WAIT FOR US… YOU MEAN？", true)]
    [InlineData("At the dock, you say?", "at the dock you say", true)]
    [InlineData("I will enter the old cabin through the back door.", "I will enter the old cabin through the back door.", true)]
    [InlineData("I’ll open the gate after [hero] rings the bell.", "I'll open the gate, after [hero] rings the bell!", true)]
    [InlineData("{i}Did you see [party[leader]!q] walk past the shop?{/i}",
        "{i}did you see [party[leader]!q] walk past the shop？{/i}", true)]
    [InlineData("I can tell [guest] more about the little station tomorrow",
        "I CAN TELL [guest] MORE ABOUT THE LITTLE STATION TOMORROW", true)]
    [InlineData("I can tell [guest] more about the little station tomorrow.",
        "我明天会再跟[guest]讲讲那个小车站。", false)]
    [InlineData("I can tell [guest] more about the little station tomorrow.",
        "I can tell [other] more about the little station tomorrow.", false)]
    [InlineData(EchoLine, "I thought you said the package would arrive on Friday.", false)]
    [InlineData(EchoLine, "没错，I thought you said the parcel would arrive on Friday.", false)]
    [InlineData(EchoLine, "I thought you said the parcel.", false)]
    public void OnlyAnEntireVisibleEnglishClauseCountsAsAnEcho(string source, string result, bool reject)
    {
        foreach (var language in new[] { "en","auto" })
        foreach (var target in new[] { "zh-CN","zh-TW" })
            Assert.Equal(reject, TranslationCache.HasDefiniteDraftError(language,target,"dialogue",source,result));
        foreach (var kind in new[] { "ui","name","menu","choice","script","native_ui" })
            Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN",kind,source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("es","zh-CN","dialogue",source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","fr","dialogue",source,result));
    }

    [Theory]
    [InlineData("Professor Anne Elizabeth Woodward")]
    [InlineData("Chief Officer of the Royal Academy of Sciences")]
    [InlineData("The Day We Walked Across the Silver Bridge")]
    [InlineData("We Know Why They Order More Tea!")]
    [InlineData("Golden Leaf Interactive Entertainment Studios")]
    [InlineData("Are you ready to begin the new game?")]
    [InlineData("Are you sure you want to exit?")]
    [InlineData("Do you want to overwrite the previous save?")]
    [InlineData("Can you press the left arrow key now?")]
    [InlineData("Can you press Enter to confirm this action?")]
    [InlineData("Hold Ctrl + Shift and press F to continue.")]
    [InlineData("Did you save my project.txt on the server?")]
    [InlineData("I can run tools/update_file.py today.")]
    [InlineData("A.B.C. D.E.F. G.H.I. U.S.A.")]
    [InlineData("Ha-ha-ha! Ha-ha-ha! Ha-ha-ha!")]
    [InlineData("{a=https://example.test/docs}Reference{/a}")]
    [InlineData("[you_can_say_something_to_me] Yep!")]
    [InlineData("I can see it.")]
    [InlineData("Don't know where to start?")]
    [InlineData("I AM THE KING OF THE CITY OF THE NORTH!")]
    public void FixedLabelsEffectsNamesAndCodeAreNotEnglishEchoes(string text)
    {
        Assert.False(TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",text,text));
    }

    private const string Stammer = "T-the kettle in the attic boiled over...?";

    [Theory]
    [InlineData(Stammer,"T--",true)]
    [InlineData(Stammer," t---... ",true)]
    [InlineData(Stammer,"T—…",true)]
    [InlineData(Stammer,"T……",true)]
    [InlineData("W-we can do it now!", "W--",true)]
    [InlineData("I-I can do it now!", "I--",true)]
    [InlineData("I-I can go now!", "I--",false)]
    [InlineData("S-somebody left the window open.", "S-",true)]
    [InlineData(Stammer,"S--",false)]
    [InlineData(Stammer,"T----",false)]
    [InlineData(Stammer,"T--?",false)]
    [InlineData(Stammer,"T--水开了。",false)]
    [InlineData("T-the kettle?", "T--",false)]
    [InlineData("T-the blue encyclopedia arrived.", "T--",false)]
    [InlineData("T-the fall of the Ancient Kingdom of Moonlight", "T--",false)]
    [InlineData("T-the kettle in [room] boiled over again.", "T--",false)]
    [InlineData("T-the table in {i}this{/i} room is mine.", "T--",false)]
    [InlineData("T-the shortcut to that window uses the tab key.", "T--",false)]
    [InlineData("T-open the window in the attic again.", "T--",false)]
    [InlineData("T-tick tick tick tick tick tick tick!", "T--",false)]
    public void OnlyBrokenDialogueStammerInitialsAreRejected(string source,string result,bool reject)
    {
        Assert.Equal(reject,TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",source,result));
        Assert.Equal(reject,TranslationCache.HasDefiniteDraftError("en","zh-TW","dialogue",source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","name",source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","menu",source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","ui",source,result));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","de","dialogue",source,result));
    }

    [Fact]
    public async Task DialogueEchoIsExcludedOnlyForDraftsAndBackedUpBeforeSaving()
    {
        string Entry(string context) => Key(EchoLine,context,"zh-CN");
        var entries = new[] { "draft","manual","final","unknown" }.ToDictionary(Entry,_ => EchoLine);
        var qualities = new Dictionary<string,int> { [Entry("draft")]=0,[Entry("manual")]=200,[Entry("final")]=100 };
        var original = Write(entries,qualities);
        var cache = new TranslationCache(JsonPath);
        Assert.Equal(1,cache.RejectedDraftErrorCount);
        Assert.Equal(original,File.ReadAllBytes(JsonPath));
        Assert.Equal(original,File.ReadAllBytes(Assert.Single(Directory.GetFiles(Backups))));
        Assert.False(cache.TryGet("auto","zh-CN","dialogue","draft",EchoLine,out _));
        Assert.False(cache.CanPublishChapterLine("auto","zh-CN","dialogue","draft",EchoLine,EchoLine));
        Assert.False(cache.Publish("auto","zh-CN","dialogue","draft",EchoLine,EchoLine.ToUpperInvariant(),
            TranslationResultQuality.MachineDraft,true).CandidateAccepted);
        const string translated = "我记得你说过包裹周五到。";
        Assert.True(cache.Publish("auto","zh-CN","dialogue","draft",EchoLine,translated,
            TranslationResultQuality.MachineDraft,true).CandidateAccepted);
        Assert.True(cache.Publish("auto","zh-CN","dialogue","approved",EchoLine,EchoLine,
            TranslationResultQuality.Curated,true).CandidateAccepted);
        await cache.SavePendingAsync(default);
        var reopened = new TranslationCache(JsonPath);
        Assert.Equal(0,reopened.RejectedDraftErrorCount);
        foreach (var context in new[] { "draft","manual","final","unknown","approved" })
        {
            Assert.True(reopened.TryGet("auto","zh-CN","dialogue",context,EchoLine,out var value));
            Assert.Equal(context=="draft" ? translated : EchoLine,value);
        }
    }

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

    [Fact]
    public void RefusesGeneratedSurrogateOrUntranslatedQuestion()
    {
        Assert.True(TranslationCache.HasDefiniteDraftError("en","zh-CN","dialogue",
            "Ask [actor] to return home.", "叫[actor]回到V001家。"));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-CN","dialogue",
            "Ask [actor] about V002.", "问问[actor]有关V002的事。"));
        const string question = "C-can't we just ask someone in the library?";
        Assert.True(TranslationCache.HasDefiniteDraftError("auto","zh-CN","dialogue",question,question));
        Assert.True(TranslationCache.HasDefiniteDraftError("en","zh-TW","dialogue",question,"請問［V007］。"));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-TW","dialogue",question,"請問圖書館管理員。"));
        Assert.False(TranslationCache.HasDefiniteDraftError("en","zh-TW","dialogue",
            "The item code is ［V007］.","物品的編號是［V007］。"));
    }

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
