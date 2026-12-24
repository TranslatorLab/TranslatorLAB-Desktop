using System.Buffers.Binary;
using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class RenPySaveNameReaderTests
{
    private static byte[] Payload(Action<BinaryWriter> body,bool framed=false)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream,Encoding.UTF8,leaveOpen:true);
        writer.Write((byte)0x80);
        writer.Write((byte)(framed ? 5 : 2));
        if (framed) { writer.Write((byte)0x95); writer.Write(0L); }
        body(writer);
        writer.Write((byte)'.');
        var bytes=stream.ToArray();
        if (framed) BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(3),bytes.Length-11);
        return bytes;
    }

    private static void Text(BinaryWriter w,string text)
    {
        var bytes=Encoding.UTF8.GetBytes(text);
        w.Write((byte)'X'); w.Write(bytes.Length); w.Write(bytes);
    }
    private static void Code(BinaryWriter w,string opcodes) => w.Write(Encoding.Latin1.GetBytes(opcodes));
    private static void Field(BinaryWriter w,string key,string value) { Text(w,key); Text(w,value); }

    private static Dictionary<string,string> Read(byte[] data,bool persistent=false,params string[] keys) =>
        RenPySaveNameReader.Read(data,new HashSet<string>(keys.Length==0
            ? new[]{persistent ? "persistent.hero" : "hero"} : keys),persistent,default);

    [Fact]
    public void OnlyTheCurrentRootsSupplyRequestedStoreStrings()
    {
        var data=Payload(w=>
        {
            Code(w,"}(");
            Field(w,"store.hero","Noémie");
            Field(w,"store.unrequested","Ignored");
            Field(w,"friend","Missing prefix");
            Text(w,"store.archive");
            Code(w,"}(");
            Field(w,"store.friend","Nested only");
            Field(w,"store.hero","Nested");
            Code(w,"uu");
            Code(w,"}(");
            Field(w,"store.hero","Historic");
            Field(w,"store.friend","Not current");
            Code(w,"u\u0086");
        });
        var entry=Assert.Single(Read(data,false,"hero","friend","store.hero","persistent.hero"));
        Assert.Equal("hero",entry.Key);
        Assert.Equal("Noémie",entry.Value);
        Assert.Empty(Read(data,true));
    }

    [Fact]
    public void FramedMemoizedCurrentObjectRequiresAnActualNameAttribute()
    {
        var data=Payload(w=>
        {
            Code(w,"}\u0094(");
            Text(w,"store.guide");
            Text(w,"renpy.character"); Text(w,"ADVCharacter");
            Code(w,"\u0093)\u0081\u0094}(");
            Text(w,"name"); Text(w,"张三"); Code(w,"\u0094");
            Field(w,"nickname","Other");
            Code(w,"ub");
            Text(w,"store.copy"); Code(w,"h\u0001");
            Text(w,"store.hero"); Code(w,"h\u0002");
            Text(w,"store.dict"); Code(w,"}"); Field(w,"name","Fake"); Code(w,"s");
            Text(w,"store.nested"); Code(w,"cstore\nOther\n)\u0081}");
            Text(w,"inner"); Code(w,"}"); Field(w,"name","Nested"); Code(w,"ssb");
            Code(w,"uN\u0086");
        },framed:true);
        var result=Read(data,false,"guide","guide.name","copy.name","hero","dict.name","nested.name","guide.name()");
        Assert.Equal(3,result.Count);
        Assert.Equal("张三",result["guide.name"]);
        Assert.Equal("张三",result["copy.name"]);
        Assert.Equal("张三",result["hero"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PersistentRequiresItsExactClassAndOneDirectState(bool framed)
    {
        var data=Payload(w=>
        {
            if (framed)
            {
                Text(w,"renpy.persistent"); Text(w,"Persistent");
                Code(w,"\u0093");
            }
            else Code(w,"crenpy.persistent\nPersistent\n");
            Code(w,")\u0081}(");
            Field(w,"hero","Marta");
            Field(w,"other","Not requested");
            Text(w,"old"); Code(w,"}"); Field(w,"hero","Wrong"); Code(w,"s");
            Code(w,"ub");
        },framed);
        Assert.Equal("Marta",Assert.Single(Read(data,true)).Value);
        Assert.Empty(Read(data,true,"hero","persistent.old.hero"));
        Assert.Empty(Read(data));
    }

    [Theory]
    [InlineData("cother\nPersistent\n)\u0081")]
    [InlineData("crenpy.persistent\nOther\n)\u0081")]
    [InlineData("crenpy.persistent\nPersistent\n)R")]
    public void ForeignClassesAndOpaqueReductionsAreNeverPersistent(string head)
    {
        var data=Payload(w=>
        {
            Code(w,head+"}"); Field(w,"hero","Forged"); Code(w,"sb");
        });
        Assert.Empty(Read(data,true));
    }

    [Fact]
    public void EvenAnObjectBuiltFromAReductionCannotProvideAName()
    {
        var data=Payload(w=>
        {
            Code(w,"}("); Text(w,"store.guide");
            Code(w,"cstore\nFakeFactory\n)R}"); Field(w,"name","Unsafe"); Code(w,"sb");
            Field(w,"store.hero","Mina");
            Code(w,"uN\u0086");
        });
        var hit=Assert.Single(Read(data,false,"hero","guide.name"));
        Assert.Equal("Mina",hit.Value);
    }

    [Theory]
    [InlineData("[hero]")]
    [InlineData("[other.name]")]
    [InlineData("{a=jump:next}Name{/a}")]
    [InlineData("%(name)s")]
    [InlineData(" ")]
    [InlineData("Alice\nBob")]
    public void UnresolvedTemplatesAndControlsAreNotLiteralNames(string value)
    {
        var data=Payload(w=>{Code(w,"}");Field(w,"store.hero",value);Code(w,"sN\u0086");});
        Assert.Empty(Read(data));
    }

    [Theory]
    [InlineData("s")]
    [InlineData("sN\u0086h\u0007")]
    [InlineData("sN\u0086X\u00ff\u00ff\u00ff\u007f")]
    [InlineData("sN\u0086N")]
    [InlineData("sN\u0086(")]
    [InlineData("sN\u0086\u00ff")]
    public void InvalidRootTruncationOrTailCannotPublishAnEarlierLiteral(string tail)
    {
        var data=Payload(w=>{Code(w,"}");Field(w,"store.hero","Mina");Code(w,tail);});
        Assert.Empty(Read(data));
    }

    [Fact]
    public void TruncationExcessiveDepthAndBadFramingAreRejected()
    {
        var data=Payload(w=>{Code(w,"}");Field(w,"store.hero","Mina");Code(w,"sN\u0086");},framed:true);
        Assert.Equal("Mina",Read(data)["hero"]);
        for (int i=0;i<data.Length;i++) Assert.Empty(Read(data[..i]));
        Assert.Empty(Read([..data,0]));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(3),long.MaxValue);
        Assert.Empty(Read(data));
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(3),3);
        Assert.Empty(Read(data));
        Assert.Empty(Read(Payload(w=>Code(w,new string('(',1026)))));
    }

    [Fact]
    public void CancellationIsObservableEvenForIgnoredInput()
    {
        var token=new CancellationToken(canceled:true);
        Assert.Throws<OperationCanceledException>(()=>RenPySaveNameReader.Read([],new HashSet<string>(),false,token));
    }
}
