using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Linq;
using Xunit;

namespace TranslatorLab.App.Tests;

public sealed class TavernAssetsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tavern-read-").FullName;
    private void Add(string name,string body="")
    {
        var file=Path.Combine(_dir,name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file,body);
    }

    private string Response(string path,string query="")
    {
        var response=new TavernAssets(_dir).Resolve(path,query);
        Assert.NotNull(response);
        Assert.StartsWith(path=="/events.js"?"text/javascript":"application/json",response.Value.ContentType);
        return Encoding.UTF8.GetString(response.Value.Data);
    }

    [Fact]
    public void OrderAndLineNumbersFollowEventBundle()
    {
        Add("events/a.js","second()");
        Add("events/core.js","first()\nsecondLine()");
        Add("events/jobs/b.js");
        Add("events/patrons/d.js");
        Add("events/characters/c.js");
        Add("events/other/outside.js");
        Add("events/patrons/_disabled.js");
        Add("events/data.json");
        var body=Response("/events.js","?v=1");
        var files=body.Split('\n').Where(l=>l.StartsWith("PACK_FILE = ")).Select(l=>l[13..^2]).ToArray();
        Assert.Equal(new[]{"core.js","a.js","patrons/d.js","characters/c.js","jobs/b.js"},files);
        Assert.Contains("first: 3 }); }",body);
        Assert.Contains("first: 8 }); }",body);
        Assert.Equal(5,body.Split("PACK_ERRORS.push").Length-1);
    }

    [Fact]
    public void ReadOnlyMediaAndManifestResponses()
    {
        Add("images/local-locked/pack.json","{\"looks\":{\"test\":1}}");
        Add("images/local-locked/item.WEBP");
        Add("images/local-locked/room/clip.mp4");
        Add("images/local-locked/room/deeper/hidden.png");
        Add("images/local-locked/trash/hidden.png");
        Add("images/local-locked/notes.txt");
        Add("images/trash/hidden.jpg");
        const string query="?pack=LOCAL%2Dlocked";
        Assert.Equal("[\"default\",\"local-locked\"]",Response("/api/packs"));
        Assert.Equal("{\"on\":false}",Response("/api/dev"));
        Assert.Equal("{\"looks\":{\"test\":1}}",Response("/api/pack",query));
        Assert.Equal("[\"item.WEBP\",\"room/clip.mp4\"]",Response("/api/images",query));
        using var dates=JsonDocument.Parse(Response("/api/images",query+"&times=1"));
        Assert.Equal(2,dates.RootElement.GetArrayLength());
        Assert.True(dates.RootElement[0][1].GetDouble()>0);
        Assert.Equal("{}",Response("/api/pack"));
        Assert.False(Directory.Exists(Path.Combine(_dir,"images/default")));
        Add("images/local-locked/pack.json","{broken");
        Assert.Equal("{}",Response("/api/pack",query));
    }

    [Fact]
    public void RefusesTraversalAndUnknownRoutes()
    {
        Add("images/default/one.png");
        var assets=new TavernAssets(_dir);
        foreach(var value in new[]{"..","%2E%2e%2fother","x%5C..","bad%00","trash","TRASH","C:","%2f","_."+new string('a',41)})
            Assert.Null(assets.Resolve("/api/images","?pack="+value));
        foreach(var path in new[]{"/comfy/","/api/save-image","/api/dev/image-line","/events.js/..","/index.html","/api/images/.."})
            Assert.Null(assets.Resolve(path,""));
    }

    [Fact]
    public void SkipsDirectoryLinks()
    {
        Add("images/default/one.png");
        Add("hidden/asset.png");
        Add("hidden/code.js");
        Add("hidden/pack.json","{\"value\":1}");
        var alias=Path.Combine(_dir,"images/linked");
        var events=Path.Combine(_dir,"events");
        try
        {
            Directory.CreateSymbolicLink(alias,Path.Combine(_dir,"hidden"));
            Directory.CreateSymbolicLink(events,Path.Combine(_dir,"hidden"));
        }
        catch(Exception ex) when(ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return; // Windows without link privileges.
        }
        Assert.Equal("[\"default\"]",Response("/api/packs"));
        Assert.Equal("[]",Response("/api/images","?pack=linked"));
        Assert.Equal("{}",Response("/api/pack","?pack=linked"));
        Assert.Empty(Response("/events.js"));
        Assert.Null(new TavernAssets(alias).Resolve("/api/dev",""));
    }

    public void Dispose() => Directory.Delete(_dir,recursive:true);
}
