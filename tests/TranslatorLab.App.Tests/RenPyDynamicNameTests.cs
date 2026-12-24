namespace TranslatorLab.App.Tests;

public sealed class RenPyDynamicNameTests
{
    private static string[] Scan(string script)
    {
        var entries=new List<CatalogEntry>();
        GameTextCatalogScanner.ScanRenPyLines(script.Split('\n'),"game/actors.rpy","fixture",entries,default);
        var names=entries.Where(row=>row.Kind=="name").ToList();
        Assert.All(names,row=>Assert.True(CatalogSpeaker.IsSpeaker(row)));
        return names.Select(row=>row.Text).Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public void DottedDefaultsResolveAcrossFilesWithoutReadingStoreOrChangingStoryText()
    {
        var scope=new RenPySourceReader.CharacterDefinitions();
        var rows=new List<CatalogEntry>();
        void Read(string file,string text) => GameTextCatalogScanner.ScanRenPyLines(
            text.Split('\n'),file,"fixture",rows,default,characterScope:scope);
        Read("game/actors.rpy","""
            define hero = Character("[store.player!t]")
            define thought = Character("[player!t] (thinking)",what_prefix="{i}",what_suffix="{/i}")
            define message = Character("[player] {image=images/icon.png}")
            """);
        Read("game/tl/old/script.rpy","default persistent.actor='Other'");
        Read("game/scripts.rpa!chapter.rpy","""
            default persistent.actor = _("Mira")
            default player = persistent.actor
            label start:
                $ player = renpy.input("Your name", default="Mira", exclude="[]")
                hero "Hello [player]."
            """);
        var labels=new List<string>();
        scope.Resolve((_,_,_)=>Assert.Fail(),default,(name,_,_)=>labels.Add(name));
        Assert.Equal(new[]{"Mira","Mira (thinking)"},labels);
        Assert.Contains(rows,r=>r.Kind=="dialogue" && r.Text=="Hello [player].");
    }

    [Fact]
    public void InputPromptsAreExcludedAndAlternativeNamesStayDistinct()
    {
        Assert.Equal(new[]{"Amber","Captain","Jo","June","Leo","Reed","Sam"},Scan("""
            define p = Character("[actor]")
            define q = Character("[other]")
            define r = Character("[more]")
            define a = Character("[sailor]")
            define t = Character("[captain!c]")
            label start:
                $ actor = renpy.input(_("Not a name"),default=__("June"),length=18)
                $ other = renpy.input("Not a label", "Sam")
                $ more = renpy.input("Ignored").strip() or "Amber"
                python:
                    sailor = renpy.input("Ignored", default=renpy.translate_string("Leo"))
                    if not sailor:
                        sailor = "Reed"
                    else:
                        sailor = "Jo"
                    captain = renpy.input("Ignored",default="Captain")
            """));
    }

    [Fact]
    public void ReferenceChainsAndQuotedPairsKeepActualLabelsAndDropIcons()
    {
        Assert.Equal(new[]{"Ava","Ava & Ben","Ben"},Scan("""
            define a = Character("Ava")
            default b = "Ben"
            define note = Character("[b!t] {image=status}")
            define note2 = Character("[b] {image=icons/support.png}")
            label start:
                "[a!t] & [b!t]" "Hello."
            """));
    }

    [Fact]
    public void OnlyValidatedNamesReachTheDisplayGroup()
    {
        Assert.Empty(Scan("""
            default persistent.actor = "[persistent.actor]"
            default global_name = "Hidden"
            default a = "[b]"
            default b = "[a]"
            define s = Character("[persistent.actor]")
            define c = Character("[a]")
            define t = Character("[global_name!r]")
            define u = Character("[global_name] {image=../unsafe.png}")
            define v = Character("[global_name] {p}")
            define w = Character("[compute(global_name)]")
            define x = Character("[alias]")
            define y = Character("[name]")
            label start:
                # $ alias = "Comment"
                $ alias = lookup("Not a label")
                $ name = renpy.input("Player", allow="ABC", default=func("No"))
                "name = 'No'"
            """));
    }

    [Fact]
    public void AssignmentToObjectAndDefaultInputPreserveLiteralOffsets()
    {
        Assert.Equal(new[]{"Bea","Milo"},Scan("""
            init python:
                class Actor(object):
                    def __init__(self, name):
                        self.name = name
            default actor = Actor(_("Milo"))
            default other = renpy.input("Your name", default="Bea")
            define x = Character("[actor.name]")
            define y = Character("[other]")
            """));
    }

    [Fact]
    public void FunctionDefaultsUseOnlyLiteralReturnsAndKnownReferences()
    {
        Assert.Equal(new[]{"Jack","You"},Scan("""
            default persistent.main = "Jack"
            init python:
                def actor():
                    if first:
                        return "You"
                    return persistent.main
                def hidden():
                    return "Never shown"
            define player = Character(actor, dynamic=True)
            """));
    }

    [Fact]
    public void CyclesAndAmbiguousPairingsDoNotInventJointLabels()
    {
        Assert.Empty(Scan("""
            default other = "Other"
            define pair = Character("[hero] & [other]")
            label start:
                $ hero = "Actor"
                $ hero = "Guest"
            """));
    }
}
