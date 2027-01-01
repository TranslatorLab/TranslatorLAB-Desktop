using System.Diagnostics;
using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class GodotLiveTests:IDisposable
{
    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("godot-runtime-");
    private readonly string exe;
    public GodotLiveTests()
    {
        exe=Path.Combine(root.CreateSubdirectory("source").FullName,"Fixture"+Guid.NewGuid().ToString("N")+".exe");
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"library");
    }
    public void Dispose()=>root.Delete(true);

    // An inert PE header with an empty pck section, no code and no entry point.
    private void Header(bool player=true)
    {
        using var w=new BinaryWriter(File.Create(exe));
        w.Write("MZ"u8);
        w.BaseStream.Position=60;w.Write(128);
        w.BaseStream.Position=128;w.Write(0x4550);w.Write((ushort)0x8664);w.Write((ushort)1);
        w.Write(new byte[12]);w.Write((ushort)240);w.Write((ushort)2);
        w.Write((ushort)0x20b);w.Write(new byte[238]);
        w.Write(Encoding.ASCII.GetBytes(player?"pck":".text"));
        w.BaseStream.SetLength(512);
    }

    private byte[] Fixture(bool embedded,int minor=6,int patch=2,uint flags=2,string extra="text.txt",bool disable=false)
    {
        Header();
        string path=embedded?exe:Path.ChangeExtension(exe,".pck");
        using var config=new MemoryStream();
        using(var c=new BinaryWriter(config,Encoding.UTF8,true))
        {
            c.Write("ECFG"u8);c.Write(disable?1:0);
            if(disable)
            {
                const string key="application/config/disable_project_settings_override";
                c.Write(key.Length);c.Write(Encoding.UTF8.GetBytes(key));c.Write(8);c.Write(1);c.Write(1);
            }
        }
        var settings=config.ToArray();
        using(var w=new BinaryWriter(File.Open(path,FileMode.Append,FileAccess.Write)))
        {
            var start=w.BaseStream.Position;
            w.Write("GDPC"u8);w.Write(minor<5?2:3);w.Write(4);w.Write(minor);w.Write(patch);w.Write(flags);
            void DirectoryEntries()
            {
                w.Write(2);
                void FileRecord(string name,long offset,long length)
                {
                    w.Write(name.Length);w.Write(Encoding.UTF8.GetBytes(name));w.Write(offset);w.Write(length);w.Write(new byte[20]);
                }
                FileRecord("res://project.binary",0,settings.Length);
                FileRecord(extra,settings.Length,1);
            }
            if(minor>=5)
            {
                w.Write(112L);w.Write(113L+settings.Length);w.Write(new byte[72]);w.Write(settings);w.Write((byte)1);DirectoryEntries();
            }
            else
            {
                w.Write(256L);w.Write(new byte[64]);DirectoryEntries();w.BaseStream.Position=start+256;
                w.Write(settings);w.Write((byte)1);
            }
            if(embedded){w.Write(w.BaseStream.Position-start);w.Write("GDPC"u8);}
        }
        return File.ReadAllBytes(path);
    }

    // Keep the test lightweight even on file systems without sparse files.
    private sealed class LargeExport(byte[] header, long size) : MemoryStream(header)
    {
        public override long Length => size;
    }

    [Theory]
    [InlineData(true, 2147483648L)]
    [InlineData(true, 2295980448L)]
    [InlineData(true, 4294967296L)]
    [InlineData(false, 2295980448L)]
    public void LargeEmbeddedPackOnlyNeedsThePlayerHeaders(bool player, long size)
    {
        Header(player);
        var bytes = File.ReadAllBytes(exe);
        BitConverter.GetBytes(unchecked((int)0x83000000u)).CopyTo(bytes, 128 + 24 + 240 + 16);
        using var stream = new LargeExport(bytes, size);
        Assert.Equal(player, GodotGameAdapter.HasPackSection(stream));
        Assert.InRange(stream.Position, 1, bytes.Length);
    }

    [Theory]
    [InlineData("content_local/text.csv")]
    [InlineData("res://content_local/text.csv")]
    public void LocalTextReadsOnlyTheVerifiedResource(string path)
    {
        Fixture(true, extra:path);
        var tables = GodotLocalizationPack.Read(exe, default, out _, csvResource:"content_local/text.csv");
        Assert.Equal(new byte[] { 1 }, tables["text.csv"]);
    }

    [Fact]
    public void UnrelatedCsvCannotStandInForLocalText()
    {
        Fixture(true, extra:"res://examples/text.csv");
        var game = GameDetector.Detect(exe);
        Assert.False(GodotGameAdapter.UsesLocalText(exe));
        Assert.Null(StaticAdapterCatalog.For(game, new AppSettings { SourceLanguage="auto", TargetLanguage="zh-CN" }, root.FullName));
        var adapter = new StaticAdapterCatalog(GameEngineKind.Godot, "scope");
        Assert.Throws<OfflineLiveOnlyException>(() => adapter.Read(game, default));
        Assert.True(GodotLocalizationPack.Read(exe, default).ContainsKey("text.csv"));
    }

    [Theory]
    [InlineData(false,4)]
    [InlineData(true,4)]
    [InlineData(false,6)]
    [InlineData(true,6)]
    public void IndependentOfProductNameAndGameVersion(bool embedded,int minor)
    {
        var bytes=Fixture(embedded,minor,7);
        var game=GameDetector.Detect(exe);
        Assert.Equal(GameEngineKind.Godot,game.Engine);
        Assert.Equal($"4.{minor}.7",game.Version);
        var launch=new ProcessStartInfo();
        GodotGameAdapter.ConfigureLaunch(game,launch,true);
        Assert.True(GameLibrary.Inside(GameLibrary.Root,launch.FileName));
        Assert.Equal(bytes,File.ReadAllBytes(embedded?launch.FileName:Path.ChangeExtension(launch.FileName,".pck")));
        Assert.True(File.Exists(Path.Combine(launch.WorkingDirectory,"override.cfg")));
        Assert.False(launch.Environment.ContainsKey("EN_CN_LT_GODOT_PROFILE"));
        Assert.Equal(embedded?1:2,Directory.GetFiles(game.RootDirectory).Length);
    }

    [Fact]
    public void SameSizeAndTimestampResourceUpdateChangesLibraryIdentity()
    {
        Fixture(false);
        var game=GameDetector.Detect(exe);
        var path=Path.ChangeExtension(exe,".pck");
        var old=GameReplica.Fingerprint(game,default);
        var stamp=File.GetLastWriteTimeUtc(path);
        using(var file=File.OpenWrite(path)){file.Position=120;file.WriteByte(2);}
        File.SetLastWriteTimeUtc(path,stamp);
        Assert.NotEqual(old,GameReplica.Fingerprint(game,default));
    }

    [Theory]
    [InlineData(3,2,"a",false)]
    [InlineData(6,1,"a",false)]
    [InlineData(6,2,"addon.gdextension",false)]
    [InlineData(6,2,"override.cfg",false)]
    [InlineData(6,2,".godot/extension_list.cfg",false)]
    [InlineData(6,2,"a",true)]
    public void UnsafeOrUnsupportedPackagesAreNotRun(int minor,int flags,string extra,bool disable)
    {
        Fixture(false,minor,flags:(uint)flags,extra:extra,disable:disable);
        Assert.Null(GodotGameAdapter.TryDetect(exe,Path.GetDirectoryName(exe)!));
    }

    [Fact]
    public void RequiresRealPlayerMarkerAndNoExistingOverride()
    {
        Fixture(false);
        var dir=Path.GetDirectoryName(exe)!;
        Header(false);
        Assert.Null(GodotGameAdapter.TryDetect(exe,dir));
        Header();
        File.WriteAllText(Path.Combine(dir,"override.cfg"),"keep");
        Assert.Null(GodotGameAdapter.TryDetect(exe,dir));
    }
}
