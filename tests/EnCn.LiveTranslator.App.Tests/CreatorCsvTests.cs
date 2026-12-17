using System.IO.Compression;
using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorCsvTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("CreatorCsv");
    private string Pack(bool embedded,uint flags=2,long offset=0,uint entryFlags=0)
    {
        var file=Path.Combine(root.FullName,embedded?"project.exe":"project.pck");
        using var output=File.Create(file);
        using var w=new BinaryWriter(output);
        if(embedded)w.Write("MZ-not-code"u8);
        long start=output.Position;
        byte[] text=Encoding.UTF8.GetBytes("keys,en,fr\nintro,\"Hello, friend\",Bonjour\n");
        w.Write("GDPC"u8);w.Write(3);w.Write(4);w.Write(6);w.Write(2);w.Write(flags);
        w.Write(112L);w.Write(112L+text.Length);
        w.Write(new byte[72]);w.Write(text);
        w.Write(1);
        var path=Encoding.UTF8.GetBytes("res://../../locale/messages.csv\0");
        w.Write(path.Length);w.Write(path);w.Write(offset);w.Write((long)text.Length);
        w.Write(new byte[16]);w.Write(entryFlags);
        if(embedded){w.Write(output.Position-start);w.Write("GDPC"u8);}
        return file;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GodotV3ReadsTablesWithoutExecutingOrExtracting(bool embedded)
    {
        var path=Pack(embedded);
        var before=File.ReadAllBytes(path);
        int count=await CreatorCsv.ExportAsync(path,Zip,"auto","zh-CN",(s,_)=>{
            Assert.Equal("Hello, friend",s);return Task.FromResult("朋友你好");
        },default);
        Assert.Equal(1,count);
        Assert.Equal(before,File.ReadAllBytes(path));
        Assert.Contains("Bonjour,\"朋友你好\"",Encoding.UTF8.GetString(Read()));
        using var zip=ZipFile.OpenRead(Zip);
        Assert.Equal(new[]{"messages.csv","Godot/TranslatorLAB/zh_CN.po","report.txt"},zip.Entries.Select(e=>e.FullName));
    }

    [Theory]
    [InlineData(3,0,0)]
    [InlineData(2,-1,0)]
    [InlineData(2,long.MaxValue,0)]
    [InlineData(2,0,1)]
    [InlineData(6,0,0)]
    public async Task InvalidOrEncryptedPacksCannotFeedTheModel(int flags,long offset,int entry)
    {
        var path=Pack(true,(uint)flags,offset,(uint)entry);
        await Assert.ThrowsAsync<InvalidDataException>(()=>CreatorCsv.ExportAsync(path,Zip,"en","zh-CN",
            (_,_)=>throw new Exception("Unexpected model call"),default));
        Assert.False(File.Exists(Zip));
    }
    [Theory]
    [InlineData(false,0)]
    [InlineData(true,0)]
    [InlineData(true,2)]
    public async Task GodotV2DirectoryComesBeforeResources(bool embedded,int flags)
    {
        var file=Path.Combine(root.FullName,embedded?"project.exe":"project.pck");
        using(var output=File.Create(file))
        using(var w=new BinaryWriter(output))
        {
            if(embedded)w.Write("MZ-inert"u8);
            long start=output.Position;
            var csv="keys,en\nhello,Hello\n"u8.ToArray();
            w.Write("GDPC"u8);w.Write(2);w.Write(4);w.Write(3);w.Write(0);w.Write(flags);
            w.Write(192L+(flags==0?start:0));
            w.Write(new byte[64]);w.Write(1);
            w.Write(8);w.Write("main.csv"u8);w.Write(0L);w.Write((long)csv.Length);
            w.Write(new byte[20]);
            output.Position=start+192;w.Write(csv);
            if(embedded){w.Write(output.Position-start);w.Write("GDPC"u8);}
        }
        Assert.Equal(1,await CreatorCsv.ExportAsync(file,Zip,"en","fr",(_,_)=>Task.FromResult("Bonjour"),default));
        Assert.Contains("hello,Hello,Bonjour",Encoding.UTF8.GetString(Read("main.csv")));
    }

    private string Csv => Path.Combine(root.FullName, "messages.csv");
    private string Zip => Path.Combine(root.FullName, "strings.zip");
    public void Dispose() => root.Delete(true);
    private byte[] Read(string name = "messages.csv")
    {
        using var zip = ZipFile.OpenRead(Zip);
        using var data = zip.GetEntry(name)!.Open();
        using var bytes = new MemoryStream();
        data.CopyTo(bytes);
        return bytes.ToArray();
    }

    [Fact]
    public async Task UnityPreservesIdentityHumanTextCommentsAndMultilineQuoting()
    {
        const string original = "Key,Id,English(en),Chinese (Simplified)(zh-Hans),Shared Comments\r\n" +
            "\"menu\",912345678901234567,\"Hi, \"\"Joe\"\"\r\n{0}\",\"\",note\r\n" +
            "save,15,Save,人工翻译,\"keep, me\"";
        File.WriteAllText(Csv, original, Encoding.UTF8);
        var before = File.ReadAllBytes(Csv);
        Assert.Equal(1, await CreatorCsv.ExportAsync(Csv, Zip, "auto", "zh-CN", (text, _) =>
        {
            Assert.Equal("Hi, \"Joe\"__RPT_0000____RPT_0001__", text);
            return Task.FromResult("你好,\"Joe\"__RPT_0000____RPT_0001__");
        }, default));
        Assert.Equal(before, File.ReadAllBytes(Csv));
        Assert.Equal("\uFEFF" + original.Replace(",\"\",note", ",\"你好,\"\"Joe\"\"\r\n{0}\",note"), Encoding.UTF8.GetString(Read()));
        Assert.Contains("existing translation retained", Encoding.UTF8.GetString(Read("report.txt")));
    }

    [Theory]
    [InlineData("keys;en;id\nPLAY;Play;Main\n", "keys;en;id;zh_TW\nPLAY;Play;Main;開始\n")]
    [InlineData("Key,Id,English (en-US)\na,42,Play", "Key,Id,English (en-US),Traditional Chinese(zh-TW)\na,42,Play,開始")]
    [InlineData("keys\ten\tzh_Hant\nPLAY\tPlay\t\n", "keys\ten\tzh_Hant\nPLAY\tPlay\t開始\n")]
    [InlineData("keys,en,zh_Hant_TW\nPLAY,Play,\n", "keys,en,zh_Hant_TW\nPLAY,Play,開始\n")]
    public async Task AddsMissingTargetOrUsesExistingLocale(string input, string expected)
    {
        File.WriteAllText(Csv, input);
        Assert.Equal(1, await CreatorCsv.ExportAsync(Csv, Zip, "auto", "zh-TW", (_, _) => Task.FromResult("開始"), default));
        Assert.Equal(expected, Encoding.UTF8.GetString(Read()));
    }

    [Fact]
    public async Task SkipsUnsafeAmbiguousAndMalformedRows()
    {
        File.WriteAllText(Csv, "keys,en,ja\nx,One,\nx,Two,\na,=SUM(1),\nb,Hi {name},\nc,Hello,\nd,Hello %s,\ne,Missing\nf,<b>Hi</b>,\n");
        var calls = new List<string>();
        Assert.Equal(1, await CreatorCsv.ExportAsync(Csv, Zip, "en", "ja", (text, _) =>
        {
            calls.Add(text);
            return Task.FromResult(text == "Hello" ? "=BAD()" : text == "__RPT_0000__Hi__RPT_0001__" ? "__RPT_0000__こんにちは__RPT_0001__" : "こんにちは");
        }, default));
        Assert.Equal(new[] { "Hi __RPT_0000__", "Hello", "Hello __RPT_0000__", "__RPT_0000__Hi__RPT_0001__" }, calls);
        Assert.Contains("Skipped rows: 7", Encoding.UTF8.GetString(Read("report.txt")));
        Assert.Contains("f,<b>Hi</b>,<b>こんにちは</b>", Encoding.UTF8.GetString(Read()));
    }

    [Theory]
    [InlineData("keys,en-US,en-GB\nk,x,y")]
    [InlineData("keys,en\nk,\"bad")]
    [InlineData("keys,en,?plural\nk,text,txt")]
    [InlineData("keys,en,ja,ja_JP\nk,text,,")]
    public async Task InvalidSchemaNeverPublishes(string input)
    {
        File.WriteAllText(Csv, input);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CreatorCsv.ExportAsync(Csv, Zip, "auto", "ja", (_, _) => throw new Exception(), default));
        Assert.False(File.Exists(Zip));
    }

    [Fact]
    public async Task InvalidUtf8NeverBecomesAReplacementCharacter()
    {
        File.WriteAllBytes(Csv, [.."keys,en\nx,Hello"u8, 0xFF]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CreatorCsv.ExportAsync(Csv, Zip, "auto", "ja", (_, _) => throw new Exception(), default));
        Assert.False(File.Exists(Zip));
    }

    [Fact]
    public async Task DuplicateUnityIdsAreExcludedAndVariableSyntaxCannotChange()
    {
        File.WriteAllText(Csv, "Key,Id,English(en)\nA,42,Hello\nB,42,Hi\nC,99,Welcome " + "$" + "{user}\nD,100,  Bye  ");
        Assert.Equal(1, await CreatorCsv.ExportAsync(Csv, Zip, "auto", "de", (text, _) =>
            Task.FromResult(text.Trim() == "Bye" ? "Tschüss" : "Willkommen {user}"), default));
        Assert.Contains("Skipped rows: 3", Encoding.UTF8.GetString(Read("report.txt")));
        Assert.Contains("D,100,  Bye  ,\"  Tschüss  \"", Encoding.UTF8.GetString(Read()));
    }

    [Fact]
    public async Task CancellationRemovesOnlyOwnArchive()
    {
        File.WriteAllText(Csv, "keys,en\nhi,Hello");
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreatorCsv.ExportAsync(Csv, Zip, "auto", "ja", (_, _) =>
            {
                cancel.Cancel();
                return Task.FromResult("やあ");
            }, cancel.Token));
        Assert.False(File.Exists(Zip));
        File.WriteAllText(Zip, "protected");
        await Assert.ThrowsAsync<IOException>(() =>
            CreatorCsv.ExportAsync(Csv, Zip, "auto", "ja", (_, _) => throw new Exception(), default));
        Assert.Equal("protected", File.ReadAllText(Zip));
    }

    [Fact]
    public async Task FolderSkipsUnrelatedFiles()
    {
        File.WriteAllText(Csv, "keys,en\nhi,Hello");
        File.WriteAllText(Path.Combine(root.FullName, "second.csv"), "Key,Id,English(en)\nname,123,Name");
        File.WriteAllText(Path.Combine(root.FullName, "other.csv"), "num,thing\n1,private");
        Assert.Equal(2, await CreatorCsv.ExportAsync(root.FullName, Zip, "auto", "ja", (_, _) => Task.FromResult("例"), default));
        Assert.Contains("Skipped files: 1", Encoding.UTF8.GetString(Read("report.txt")));
        Assert.Contains("Japanese(ja)", Encoding.UTF8.GetString(Read("second.csv")));
    }
}
