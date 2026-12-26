using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class ChoiceFlowTests
{
    [Fact]
    public void ChoicesShareTheIncomingDialogueAndIsolateNestedBranches()
    {
        string[] script="""
            label start:
                "Who is there?"
                menu:
                    "Knock":
                        "Come inside."
                        menu:
                            "Enter":
                                "At home."
                    "Leave":
                        "Goodbye."
                "Next stop?"
                menu:
                    "Go":
                        pass
            """.Split('\n');
        var rows=new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines(script,"game/sample.rpy","",rows,default);
        int Flow(string s)=>rows.Single(x=>x.Text==s).ChoiceFlow;
        Assert.True(Flow("Who is there?")>0);
        Assert.Equal(Flow("Who is there?"),Flow("Knock"));
        Assert.Equal(Flow("Who is there?"),Flow("Leave"));
        Assert.Equal(Flow("Enter"),Flow("Come inside."));
        Assert.Equal(Flow("Next stop?"),Flow("Go"));
        Assert.Equal(5,new[]{Flow("Knock"),Flow("Enter"),Flow("At home."),Flow("Goodbye."),Flow("Go")}.Distinct().Count());
    }

    [Fact]
    public void ScriptBranchesAndJumpsDoNotLeak()
    {
        var rows=new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines("""
            label start:
                "Outside."
                if open:
                    "In the shop."
                else:
                    "In the park."
                    menu:
                        "Stay":
                            pass
                jump done
                "Elsewhere."
                call screen notice()
                menu:
                    "Continue":
                        pass
            label done:
                "After."
            """.Split('\n'),"game/sample.rpy","",rows,default);
        int Flow(string s)=>rows.Single(x=>x.Text==s).ChoiceFlow;
        Assert.Equal(Flow("Stay"),Flow("In the park."));
        Assert.Equal(Flow("Continue"),Flow("Elsewhere."));
        Assert.Equal(5,rows.Select(x=>x.ChoiceFlow).Distinct().Count());
    }

    [Fact]
    public void CompiledListsRespectAppendBoundariesAndMenuChildOrder()
    {
        using var buffer=new MemoryStream();
        using var writer=new BinaryWriter(buffer,Encoding.UTF8,true);
        void Bytes(params byte[] bytes)=>writer.Write(bytes);
        void Str(string s){Bytes(0x8c);writer.Write(s);}
        void Begin(string type,byte line)
        {
            Str("renpy.ast");Str(type);Bytes(0x93,41,0x81,78,125,40);
            Str("linenumber");Bytes(75,line);
        }
        void End()=>Bytes(117,0x86,98);
        void Say(string text,byte n){Begin("Say",n);Str("what");Str(text);End();}
        Bytes(0x80,4,93);
        Say("Question?",1);
        Bytes(97,40);
        Begin("Menu",2);Str("items");Bytes(93,40);
        Str("Yes");Str("True");Bytes(93);Say("Inside.",3);Bytes(97,0x87);
        Str("No");Str("True");Bytes(93);Say("Outside.",4);Bytes(97,0x87);
        Bytes(101);End();
        Say("Later.",5);Begin("Jump",6);End();Say("After.",7);
        Bytes(101,46);
        var rows=RenPyCompiledDialogue.ReadVisible(buffer.ToArray(),default);
        int Flow(string s)=>rows.Single(x=>x.Text==s).ChoiceFlow;
        Assert.Equal(7,rows.Count);
        Assert.Equal(Flow("Question?"),Flow("Yes"));
        Assert.Equal(Flow("Question?"),Flow("No"));
        Assert.Equal(5,rows.Select(x=>x.ChoiceFlow).Distinct().Count());
        Assert.All(rows,r=>Assert.True(r.ChoiceFlow>0));
    }
}
