using System.IO.Compression;
using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class RenPySavedNamesTests
{
    private sealed class Project : IDisposable
    {
        private readonly DirectoryInfo _temp=Directory.CreateTempSubdirectory();
        internal string Root => _temp.FullName;
        internal string Game => Path.Combine(Root,"game");
        internal string Saves => Path.Combine(Game,"saves");
        internal string Replica => Path.Combine(Root,"copy","game");
        internal string Roaming => Path.Combine(Root,"roaming","RenPy");
        internal string Shared => Path.Combine(Roaming,"Story-31");
        internal RenPyNameSources Local => new(Replica,Roaming);

        internal Project(string actors,string? options="define config.save_directory = 'Story-31'")
        {
            Directory.CreateDirectory(Game);
            File.WriteAllText(Path.Combine(Game,"actors.rpy"),actors);
            if (options!=null) File.WriteAllText(Path.Combine(Game,"options.rpy"),options);
        }

        internal CatalogEntry[] Scan(RenPyNameSources? sources)
        {
            var rows=new List<CatalogEntry>();
            new GameTextCatalogScanner(nameSources:sources).ScanRenPy(Root,Game,rows,default);
            return rows.ToArray();
        }

        internal string[] Names(RenPyNameSources? sources) => Scan(sources)
            .Where(row=>row.Kind=="name").Select(row=>row.Text).OrderBy(x=>x,StringComparer.Ordinal).ToArray();

        public void Dispose()=>_temp.Delete(recursive:true);
    }

    // A small protocol-2 (roots, rollbackLog) or Persistent payload, wrapped
    // in the same container the scanner opens. No Python runtime is involved.
    private static void Write(Stream target,bool profile,(string Key,string Text)[] entries)
    {
        using var w=new BinaryWriter(target,Encoding.UTF8,leaveOpen:true);
        void Code(string s)=>w.Write(Encoding.Latin1.GetBytes(s));
        void Text(string value)
        {
            var bytes=Encoding.UTF8.GetBytes(value);
            Code("X"); w.Write(bytes.Length); w.Write(bytes);
        }
        Code("\u0080\u0002");
        if (profile) Code("crenpy.persistent\nPersistent\n)\u0081");
        Code("}(");
        foreach (var (key,value) in entries)
        {
            if (!profile && key.EndsWith(".name",StringComparison.Ordinal))
            {
                Text("store."+key[..^5]);
                Code("crenpy.character\nADVCharacter\n)\u0081}");
                Text("name"); Text(value); Code("sb");
            }
            else { Text((profile ? "" : "store.")+key); Text(value); }
        }
        Code(profile ? "ub." : "ucrenpy.rollback\nRollbackLog\n)\u0081}b\u0086.");
    }

    private static string Save(string folder,string slot,params (string Key,string Text)[] entries)
    {
        Directory.CreateDirectory(folder);
        var path=Path.Combine(folder,slot+".save");
        using var archive=ZipFile.Open(path,ZipArchiveMode.Create);
        archive.CreateEntry("json");
        using var data=archive.CreateEntry("log").Open();
        Write(data,false,entries);
        return path;
    }

    private static string Profile(string folder,params (string Key,string Text)[] entries)
    {
        Directory.CreateDirectory(folder);
        var path=Path.Combine(folder,"persistent");
        using var file=File.Create(path);
        using var compressed=new ZLibStream(file,CompressionLevel.Fastest);
        Write(compressed,true,entries);
        return path;
    }

    [Fact]
    public void ActorInAnotherDisplayUsesOnlyItsDeclaredNameSlot()
    {
        using var p=new Project("""
            define actor = Character("[player]")
            define thoughts = Character("[actor] (thinking)")
            """);
        Save(p.Saves,"1",("player","Mira"));
        Assert.Equal(new[]{"Mira","Mira (thinking)"},p.Names(p.Local));
    }

    [Fact]
    public void LocalOfflineReadsOnlyReferencedCharacterFieldsAndKeepsScriptProvenance()
    {
        using var p=new Project("""
            define protagonist = Character("[hero]")
            define guide = Character("[guide_actor.name] {image=images/phone.png}")
            define message = Character("[hero] {image=msg}")
            define thoughts = Character("[hero] (thinking)")
            define pair = Character("[hero] & [guide_actor.name]")
            define witness = Character("[persistent.witness!t]")
            label start:
                protagonist "Welcome back, [hero]."
            """);
        string file=Save(p.Saves,"1",("hero","Mira"),("guide_actor.name","Ivan"),("secret","Ignored"));
        string profile=Profile(p.Saves,("witness","Ada"),("other","Ignored"));
        var original=File.ReadAllBytes(file);
        var originalProfile=File.ReadAllBytes(profile);
        var rows=p.Scan(p.Local);
        var names=rows.Where(r=>r.Kind=="name").ToArray();
        Assert.Equal(new[]{"Ada","Ivan","Mira","Mira & Ivan","Mira (thinking)"},
            names.Select(r=>r.Text).OrderBy(x=>x,StringComparer.Ordinal).ToArray());
        Assert.All(names,r=>
        {
            Assert.Equal("character-display",r.Context);
            Assert.Equal("game/actors.rpy",r.Source);
            Assert.StartsWith("line:",r.Node);
            Assert.True(CatalogSpeaker.IsSpeaker(r));
        });
        Assert.Contains(rows,r=>r.Kind=="dialogue" && r.Text=="Welcome back, [hero].");
        Assert.Equal(original,File.ReadAllBytes(file));
        Assert.Equal(originalProfile,File.ReadAllBytes(profile));
    }

    [Fact]
    public void RoamingFillsOnlyUnanimousMissingFieldsNeverOverridesOriginalOrReplica()
    {
        using var p=new Project("""
            define lead = Character("[hero]")
            define ally = Character("[companion]")
            define side = Character("[helper]")
            define guard = Character("[guard_name]")
            define last = Character("[persistent.alias]")
            """);
        Save(p.Saves,"1",("hero","Mira"));
        Save(Path.Combine(p.Replica,"saves"),"2",("companion","Kai"));
        Profile(p.Saves,("alias","Nora"));
        Profile(p.Shared,("alias","Unrelated"));
        Save(p.Shared,"3",("hero","Unrelated"),("companion","Other"),("helper","Omar"),("guard_name","Lucy"));
        Save(p.Shared,"4",("helper","Omar"),("guard_name","Linda"));
        Save(Path.Combine(p.Roaming,"Story-310"),"5",("guard_name","Neighbor"));
        Assert.Equal(new[]{"Kai","Mira","Nora","Omar"},p.Names(p.Local));
    }

    [Fact]
    public void ACompositeNameMayNotJoinTwoSlotsOrBorrowAValueFromRoaming()
    {
        using var p=new Project("""
            define a = Character("[left]")
            define b = Character("[right]")
            define both = Character("[left] & [right]")
            """);
        Save(p.Saves,"one",("left","Mira"));
        Save(p.Saves,"two",("right","Kai"));
        Save(p.Shared,"three",("left","Nora"),("right","Omar"));
        Assert.Equal(new[]{"Kai","Mira"},p.Names(p.Local));
        Save(p.Saves,"four",("left","Joy"),("right","Bob"));
        Assert.Equal(new[]{"Bob","Joy","Joy & Bob","Kai","Mira"},p.Names(p.Local));
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    public void LiveOrRemoteSessionsAndOrdinaryScansNeverIncludeSavedNames(bool offline,bool local)
    {
        using var p=new Project("""
            define lead = Character("[hero]")
            define guide = Character("[persistent.helper]")
            define known = Character("Iris")
            """);
        Save(p.Saves,"1",("hero","Mira"));
        Profile(p.Saves,("helper","Kay"));
        var disabled=RenPyNameSources.ForSession(offline,local,p.Replica);
        Assert.Null(disabled);
        Assert.Equal(new[]{"Iris"},p.Names(disabled));
        var ordinary=new GameTextCatalogScanner().ScanDirectory(p.Root,GameEngineKind.RenPy);
        Assert.Equal("Iris",Assert.Single(ordinary.Where(r=>r.Kind=="name")).Text);
        Assert.NotNull(RenPyNameSources.ForSession(true,true,p.Replica));
        Assert.Equal(new[]{"Iris","Kay","Mira"},p.Names(p.Local));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("define config.save_directory = '../Story-31'")]
    [InlineData("define config.save_directory = 'Story-31' + suffix")]
    [InlineData("define config.save_directory = 'Story-31'\ndefine config.save_directory = 'Other'")]
    [InlineData("label start:\n    $ config.save_directory = 'Story-31'")]
    public void OnlyAnUnambiguousRootOptionsDeclarationCanSelectRoaming(string? options)
    {
        using var p=new Project("define lead = Character('[hero]')",options);
        Directory.CreateDirectory(Path.Combine(p.Game,"scripts"));
        File.WriteAllText(Path.Combine(p.Game,"scripts","options.rpy"),"define config.save_directory = 'Story-31'");
        File.WriteAllText(Path.Combine(p.Game,"other.rpy"),"define config.save_directory = 'Story-31'");
        Save(p.Shared,"1",("hero","Wrong"));
        Save(Path.Combine(p.Roaming,"Other"),"2",("hero","Unrelated"));
        Save(Path.Combine(p.Root,"roaming","Story-31"),"3",("hero","Neighbor"));
        Assert.Empty(p.Names(p.Local));
    }

    [Fact]
    public void CorruptSlotsAmbiguousArchivesAndUnresolvedValuesDoNotHideValidEvidence()
    {
        using var p=new Project("""
            define lead = Character("[hero]")
            define guide = Character("[guide_actor.name]")
            define one = Character("[friend]")
            define two = Character("[persistent.alias]")
            define call = Character("[other.name()]")
            """);
        Save(p.Saves,"1",("hero","Mira"),("guide_actor.name","[guide_actor.name]"),("friend","images/icon.png"),
            ("other.name","Irrelevant"));
        var duplicate=Save(p.Saves,"2",("hero","False"));
        using (var zip=ZipFile.Open(duplicate,ZipArchiveMode.Update))
        {
            using var log=zip.CreateEntry("log").Open();
            Write(log,false,[("hero","Ambiguous")]);
        }
        using (var zip=ZipFile.Open(Path.Combine(p.Saves,"3.save"),ZipArchiveMode.Create))
        {
            using var log=zip.CreateEntry("archive/log").Open();
            Write(log,false,[("hero","Nested")]);
        }
        File.WriteAllBytes(Path.Combine(p.Saves,"4.save"),[0x50,0x4b]);
        File.WriteAllBytes(Path.Combine(p.Saves,"persistent"),[0xff,0]);
        Save(Path.Combine(p.Saves,"nested"),"5",("hero","Subdirectory"));
        Assert.Equal(new[]{"Mira"},p.Names(p.Local));
    }
}
