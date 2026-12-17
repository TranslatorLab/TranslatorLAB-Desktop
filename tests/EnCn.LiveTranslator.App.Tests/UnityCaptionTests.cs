namespace EnCn.LiveTranslator.App.Tests;

public sealed class UnityCaptionTests
{
    [Fact]
    public void OnlyCorrectUnambiguousLeadingEllipses()
    {
        var index=new UnityCaptionIndex();
        index.Add("...Maybe another time.");
        Assert.Equal("...Maybe another time.",index.Resolve(".. Maybe another time."));
        Assert.Equal("...Maybe another time.",index.Resolve("…Maybe another time."));
        Assert.Equal("Maybe another time.",index.Resolve("Maybe another time."));
        Assert.Equal(". Maybe another time.",index.Resolve(". Maybe another time."));
        Assert.Equal("...Maybe another time?",index.Resolve("...Maybe another time?"));
        index.Add("… Maybe another time.");
        Assert.Equal(".. Maybe another time.",index.Resolve(".. Maybe another time."));
    }

    [Fact]
    public void KeepQuestionMarksAndNumbersWhenResolvingSplitDots()
    {
        var index=new UnityCaptionIndex();
        index.Add("Please wait. ...... I am ready. ......");
        Assert.Equal("Please wait. ...... I am ready. ......",index.Resolve("Please wait..\n. I am ready.."));
        index.Add("Please wait ......?");
        Assert.Equal("Please wait ......?",index.Resolve("Please wait ..?"));
        Assert.Equal("Please wait ..!",index.Resolve("Please wait ..!"));
        index.Add("The range is 12...15 steps.");
        Assert.Equal("The range is 12..15 steps.",index.Resolve("The range is 12..15 steps."));
        index.Add("Wait here... please.");
        index.Add("Wait here...... please.");
        Assert.Equal("Wait here.. please.",index.Resolve("Wait here.. please."));
        Assert.Equal("Wait here... please.",index.Resolve("Wait here... p|ease."));
        Assert.Equal("Wait here...... please.",index.Resolve("Wait here...... p|ease."));
    }

    [Fact]
    public void AmbiguousLinesNeverChooseOneVersion()
    {
        var index=new UnityCaptionIndex();
        index.Add("I left after the show.");
        index.Add("l left after the show.");
        index.Add("I left after the show.");
        Assert.Equal(0,index.Count);
        Assert.Equal("| left after the show.",index.Resolve("| left after the show."));
    }

    [Fact]
    public void CorrectOnlyUniqueLookalikesAndPreserveLayout()
    {
        var index=new UnityCaptionIndex();
        index.Add("I will go home.");
        index.Add("I will go home.");
        index.Add("What's your name?");
        index.Add("We  left the station.");
        Assert.Equal(3,index.Count);
        Assert.Equal("I will go home.",index.Resolve("| will go home."));
        Assert.Equal("What's your name?",index.Resolve("What’s your name?"));
        Assert.Equal("I will\ngo home.",index.Resolve("I will\ngo home."));
        Assert.Equal("We left the station.",index.Resolve("We left the station."));
        Assert.Equal("I will go home.\nNo.",index.Resolve("| will go home.\nNo."));
        Assert.Equal("I won't go home.",index.Resolve("I won't go home."));
    }

    [Theory]
    [InlineData("I will pay 25 coins.","I will pay 26 coins.")]
    [InlineData("Load","Ioad")]
    [InlineData("I have [gold] coins.","| have [gold] coins.")]
    [InlineData("I have <b>gold</b>.","| have <b>gold</b>.")]
    [InlineData("This is a log file.","This is a dog file.")]
    public void NoNumberMenuTagOrSemanticGuess(string original,string read)
    {
        var index=new UnityCaptionIndex();
        index.Add(original);
        Assert.Equal(read,index.Resolve(read));
    }

    [Theory]
    [InlineData("sample.assets","TKPK","TKPK")]
    [InlineData("sample.MPQ","MPQ\u001a","MPQ")]
    [InlineData("sample.assets","DATA",null)]
    [InlineData("sample.bin","TKPK",null)]
    public void ContainerOnlyOffersCaptions(string file,string bytes,string? expected)
    {
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var exe=Path.Combine(root.FullName,"Program.exe");
            File.WriteAllText(exe,"not executable");
            var data=root.CreateSubdirectory("data");
            File.WriteAllText(Path.Combine(data.FullName,file),bytes);
            Assert.Throws<InvalidOperationException>(()=>GameDetector.Detect(exe));
            var route=CaptionRoute.Find(exe);
            Assert.Equal(expected,route?.Label);
            Assert.Null(route?.Unity);
        }
        finally {root.Delete(true);}
    }

    [Fact]
    public void UnrecognizedBuildHasNoLaunchRouteOrFileWrites()
    {
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var exe=Path.Combine(root.FullName,"Sample.exe");
            File.WriteAllText(exe,"not executable");
            File.WriteAllText(Path.Combine(root.FullName,"UnityPlayer.dll"),"");
            File.WriteAllText(Path.Combine(root.FullName,"GameAssembly.dll"),"");
            Assert.Null(UnityCaptionSource.Find(exe));
            root.CreateSubdirectory("Sample_Data");
            var source=Assert.IsType<UnityCaptionSource>(UnityCaptionSource.Find(exe));
            var before=Directory.GetFileSystemEntries(root.FullName,"*",SearchOption.AllDirectories).Order().ToArray();
            Assert.Throws<InvalidOperationException>(()=>GameDetector.Detect(exe));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root.FullName,"Sample_Data")));
            Assert.ThrowsAny<OperationCanceledException>(()=>source.Read(new CancellationToken(true)));
            Assert.Equal(0,source.Read(default).Count);
            Assert.Equal(before,Directory.GetFileSystemEntries(root.FullName,"*",SearchOption.AllDirectories).Order().ToArray());
        }
        finally {root.Delete(true);}
    }
}
