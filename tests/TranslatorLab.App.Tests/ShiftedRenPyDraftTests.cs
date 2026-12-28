using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class ShiftedRenPyDraftTests
{
    [Theory]
    [InlineData(false, false, 5)]
    [InlineData(true, false, 2)]
    [InlineData(false, true, 0)]
    public async Task RequiresConsecutiveEchoesAndKeepsChoicesOtherLayersAndEdits(
        bool manual, bool legitimate, int expect)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "translations.json");
            var layer = RenPyNativeLanguageContext.Scope("english", "");
            var separate = RenPyNativeLanguageContext.Scope("old", "");
            string[] text = ["Go back.", "Where did we leave the map?", "He came late.", "Try again.",
                "(What?)", "(Wait.)", legitimate ? "See 009/maps." : "(Let's go home.)"];
            string[] results = ["返回。", "返回。", "地图放在哪里了？", "再试试。", "(他来晚了。)", "(What?)", "(Wait.) 009/(我们回家吧。)"];
            var rows = text.Select((s,i) => new CatalogEntry(i is 0 or 3 ? "menu" : "dialogue", s,
                "label:hallway", "game/script.rpy", "line:" + (i+1))).ToArray();
            string Key(int i,string scope) => string.Join('\u001e',"auto","zh-CN",rows[i].Kind,scope,rows[i].Text);
            var entries = new Dictionary<string,string>();
            var qualities = new Dictionary<string,int>();
            foreach (var scope in new[]{layer,separate})
                for (int i=0;i<rows.Length;i++)
                {
                    entries[Key(i,scope)]=results[i];
                    qualities[Key(i,scope)]=manual && i==2 ? 200 : 0;
                }
            var raw=JsonSerializer.SerializeToUtf8Bytes(new {version=5, revision=20, entries, qualities});
            File.WriteAllBytes(file, raw);
            var cache=new TranslationCache(file);
            Assert.Equal(expect,cache.QuarantineShiftedDialogue(rows,"auto","zh-CN",layer,default));
            Assert.Equal(0,cache.QuarantineShiftedDialogue(rows,"auto","zh-CN",layer,default));
            Assert.Equal(raw,File.ReadAllBytes(file));
            if (expect>0) Assert.Equal(raw,File.ReadAllBytes(Assert.Single(Directory.GetFiles(
                Path.Combine(root.FullName,"language-repairs")))));
            await cache.SavePendingAsync(default);
            cache=new TranslationCache(file);
            for(int i=0;i<rows.Length;i++)
            {
                Assert.True(cache.TryGet("auto","zh-CN",rows[i].Kind,separate,text[i],out _));
                Assert.Equal(legitimate || i is 0 or 3 || manual && i<5,
                    cache.TryGet("auto","zh-CN",rows[i].Kind,layer,text[i],out _));
            }
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("unscoped")]
    [InlineData("previous")]
    public void HistoricalMachineDraftDoesNotReturnOnTheNextLookup(string variant)
    {
        var root = Directory.CreateTempSubdirectory("shifted-library-");
        var prior = GameLibrary.IsolatedRoot.Value;
        try
        {
            GameLibrary.IsolatedRoot.Value = Path.Combine(root.FullName, "Library");
            var game = root.CreateSubdirectory("sample");
            var data = game.CreateSubdirectory("game").FullName;
            var exe = Path.Combine(game.FullName, "test.exe");
            File.WriteAllText(exe, "fixture");
            var library = new GameLibrary(new GameInfo(GameEngineKind.RenPy, exe, game.FullName, data, "8"), default);
            var path = Path.Combine(library.Data, "memory-" + GameLibrary.Hash("auto\u001ezh-CN\u001e") + ".json");
            var layer = RenPyNativeLanguageContext.Scope("", "");
            var historical = variant switch
            {
                "previous" => RenPyNativeLanguageContext.Scope(
                    new RenPyNativeTranslationStore(data, "auto", "zh-CN").LanguageName, ""),
                "unscoped" => "",
                _ => layer
            };
            string[] texts = ["Leave.", "Let's go.", "What?", "Wait.", "Go home."];
            string[] values = ["走吧。", "走吧。", "什么？", "What?", "Wait. 009/回家。"];
            var rows = texts.Select((s,i) => new CatalogEntry(i == 0 ? "menu" : "dialogue", s,
                "label:street", "game/script.rpy", "line:" + (i+1))).ToArray();
            var entries = rows.Select((e,i) => (key:TranslationCache.Key("auto","zh-CN",e.Kind,historical,e.Text),i))
                .ToDictionary(x=>x.key,x=>values[x.i]);
            var qualities=entries.Keys.ToDictionary(k=>k,_=>0);
            var raw=JsonSerializer.SerializeToUtf8Bytes(new {version=5, revision=20, entries, qualities});
            Directory.CreateDirectory(library.Data);
            File.WriteAllBytes(path,raw);
            var cache=TranslationCache.OpenLibrary(library,"auto","zh-CN",default);
            cache.RecallCatalog(rows,"auto","zh-CN",default);
            Assert.Equal(2,cache.QuarantineShiftedDialogue(rows,"auto","zh-CN",layer,default));
            for (var i=1; i<5; i++)
                Assert.Equal(i<3,cache.TryGet("auto","zh-CN","dialogue",layer,texts[i],out _));
            Assert.Equal(0,cache.QuarantineShiftedDialogue(rows,"auto","zh-CN",layer,default));
            Assert.Equal(raw,File.ReadAllBytes(path));
        }
        finally
        {
            GameLibrary.IsolatedRoot.Value = prior;
            root.Delete(true);
        }
    }
}
