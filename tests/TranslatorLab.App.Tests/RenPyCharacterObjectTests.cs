namespace TranslatorLab.App.Tests;

public sealed class RenPyCharacterObjectTests
{
    private static string[] Names(string template,params string[] bodies)
    {
        var scope = new RenPySourceReader.CharacterDefinitions();
        for (int i=0;i<bodies.Length;i++)
            scope.InspectObjectBindings(bodies[i],$"game/data{i}.rpy","line:5");
        RenPySourceReader.InspectCompiledCharacter(scope,"speaker",$"Character('{template}')",
            "game/cast.rpy","line:11",default);
        var result = new HashSet<string>(StringComparer.Ordinal);
        scope.Resolve((name,_,_)=>result.Add(name),default,(name,_,_)=>result.Add(name));
        return result.OrderBy(x=>x,StringComparer.Ordinal).ToArray();
    }

    private const string Person = """
        class Person(object):
            def __init__(self, tag, name, unknown_name="???"):
                self._name = name
                self.unknown_name = unknown_name
            @property
            def name(self):
                if self.met:
                    return tra(self._name)
                else:
                    return tra(self.unknown_name)
        class Guide(Person):
            def __init__(self, badge, display, alias="???"):
                super(Guide, self).__init__(badge, display, unknown_name=alias)
        """;

    [Fact]
    public void CrossFilePropertyExposesOnlyTheForwardedDisplayArguments()
    {
        const string guide = "default guide = Guide('Badge', _('Maya'), alias=_('Visitor'))";
        const string item = "other = Guide('Token', 'Unrelated')";
        Assert.Equal(new[]{"Maya","Visitor"},Names("[guide.name]",guide,item,Person));
        Assert.Empty(Names("[guide.name()]",Person,item,guide));
        Assert.Empty(Names("[guide.name]",guide,item));
    }

    [Fact]
    public void BoundFieldAndExplicitNamespaceAliasDoNotLeakIntoOtherObjects()
    {
        const string role = """
            class Profile(object):
                def __init__(self, name="Unknown", description="", points=0):
                    self.name = name
                    self.description = description
            character.agent = Profile(name=_("Marta"), description="Retired", points=5)
            """;
        Assert.Empty(Names("[agent.name]",role));
        Assert.Equal(new[]{"Marta"},Names("[agent.name]","agent.name = character.agent.name",role));
        Assert.Empty(Names("[agent.name]",role,"agent.name = arbitrary.agent.name"));
        Assert.Equal(new[]{"Ada"},Names("[agent.name]","agent.name = character.agent.name","character.agent.name='Ada'"));
    }

    [Fact]
    public void OnlyLiteralFallbacksAreReadAfterAnInputPrompt()
    {
        var values=Names("[hero.name]","hero.name = renpy.input('Enter a name')",
            "hero.name = hero.name.strip()","hero.name = 'Ivan'","hero.name = 'Ivan'",
            "other.name='Elsewhere'","if False:\n    hero.name = 'Hidden'");
        Assert.Equal(new[]{"Ivan"},values);
    }

    [Fact]
    public void MethodMayReadItsOwnNameButNotArbitraryCalls()
    {
        const string role = """
            class Actor:
                def __init__(self, title):
                    self._name = title
                def name(self):
                    return self._name
            actor = Actor("Anya")
            """;
        Assert.Equal(new[]{"Anya"},Names("[actor.name()]",role));
        Assert.Empty(Names("[actor.name]",role));
        Assert.Empty(Names("[actor.name()]",role.Replace("return self._name","return custom(self._name)")));
        Assert.Empty(Names("[actor.name()]",role.Replace("name(self)","name(self, secret)")));
    }

    [Fact]
    public void LanguageTableOnlyContributesTheStaticDefaultUsedByTheNameGetter()
    {
        const string role = """
            class Hero:
                def __init__(self):
                    self._name = {
                        "other": {"default": "Ignored"},
                        "english": {"default": "Lena"}
                    }
                def name(self, form="default"):
                    return self._name[game_language()].get(form, "")
            hero=Hero()
            """;
        Assert.Equal(new[]{"Lena"},Names("[hero.name()]",role));
        Assert.Empty(Names("[hero.name()]",role.Replace("english","other")));
        Assert.Empty(Names("[hero.name()]",role.Replace("_name[game_language()]","_titles[game_language()]")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeclensionKeysAndNonDefaultFormsAreNotNames(bool hasForm)
    {
        const string table = """
            define DECLENSIONS = {
                "russian": {"default_declension": "nom", "declensions": ["nom","acc"]}
            }
            """;
        const string role = """
            class Traveler:
                def __init__(self):
                    self._name = {
                        "russian": {"nom": "Лена", "acc": "Лену"},
                        "french": {"default": "Hélène"},
                        "english": {"default": "Lena"}
                    }
                def name(self, requested="default"):
                    if requested in get_declensions():
                        form = requested
                    else:
                        form = get_default_declension()
                    return self._name[game_language()].get(form, "")
            hero = Traveler()
            """;
        var names=Names("[hero.name()]",role,hasForm ? table : "");
        Assert.Equal(hasForm ? new[]{"Hélène","Lena","Лена"} : new[]{"Hélène","Lena"},names);
    }

    [Theory]
    [InlineData("guide.name = 'img/actor.png'")]
    [InlineData("guide.name = '[player]'")]
    [InlineData("guide.name = 'Guest' + suffix")]
    [InlineData("guide.name = renpy.input('Visitor')")]
    [InlineData("guide = Guide('Identifier', input('Prompt'))")]
    [InlineData("guide = Guide('Badge', 'Literal') if active else None")]
    [InlineData("guide = Guide('Badge', display='One', display='Two')")]
    [InlineData("guide = Guide(*args, display='Unsure')")]
    [InlineData("other = \"guide.name = 'Quoted'\"")]
    [InlineData("# guide.name = 'Comment'")]
    public void DoNotGuessOrExecuteExpressions(string body) => Assert.Empty(Names("[guide.name]",body,Person));

    [Fact]
    public void CancellationAlsoAppliesToAnEmptyPass()
    {
        var scope=new RenPySourceReader.CharacterDefinitions();
        var token=new CancellationToken(canceled:true);
        Assert.Throws<OperationCanceledException>(()=>scope.InspectObjectBindings("","a","line:1",token));
        Assert.Throws<OperationCanceledException>(()=>scope.ResolveObjects(token));
    }
}
