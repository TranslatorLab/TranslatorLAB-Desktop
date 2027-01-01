using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class GodotSupplementalTextTests
{
    private const string Tree = "data/sylva_tree.json";

    private static GodotSupplementalText Load(string json, string resource = Tree)
    {
        var result = new GodotSupplementalText();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        result.Read(stream, stream.Length, default, resource);
        return result;
    }

    [Fact]
    public void OnlyDirectSkillDisplayFieldsAreRead()
    {
        var catalog = Load("\uFEFF" + """
            {"_note":"Ignore me","nodes":[
              {"id":"q1","name":"Momentum","effect":"Gain 2 speed.\nDraw a card.",
               "branch":"North","requires":["x"],"bonus":{"name":"Hidden name"}},
              {"id":"second_2","name":"Charge","effect":12},
              {"id":"../bad","name":"Unsafe"},
              {"id":"a.b","name":"Invalid"},
              {"name":"Unnamed"},null,{"id":"d3","effect":"123"}
            ]}
            """);
        Assert.Equal(3, catalog.Messages.Count);
        Assert.Equal("Momentum", catalog.Messages["skill.q1.name"]);
        Assert.Equal("Gain 2 speed.\nDraw a card.", catalog.Messages["skill.q1.effect"]);
        Assert.Equal("Charge", catalog.Messages["skill.second_2.name"]);
    }

    [Theory]
    [InlineData("data/events.json")]
    [InlineData("backup/data/sylva_tree.json")]
    [InlineData("data/Sylva_Tree.json")]
    [InlineData("data/../data/sylva_tree.json")]
    public void NeverScansUnrelatedMetadata(string resource)
    {
        Assert.False(GodotSupplementalText.Supports(resource));
        Assert.Empty(Load("""{"nodes":[{"id":"q1","name":"Momentum"}]}""", resource).Messages);
    }

    [Theory]
    [InlineData("""{"nodes":[{"id":"q1","name":"Momentum"}""")]
    [InlineData("""{"nodes":{}}""")]
    [InlineData("""{"nodes":[{"id":"q1","name":"A"},{"id":"q1","effect":"B"}]}""")]
    [InlineData("""{"nodes":[{"id":"q1","name":"A"},{"id":"q2","effect":"\uD800"}]}""")]
    public void MalformedOrAmbiguousFallbacksDoNotLeakPartialResults(string json) =>
        Assert.Empty(Load(json).Messages);

    [Fact]
    public void ReadsOneBoundedRecordAndHonorsCancellation()
    {
        Assert.True(GodotSupplementalText.Supports(Tree));
        var catalog = new GodotSupplementalText();
        using var input = new MemoryStream("""{"nodes":[{"id":"q1","name":"Momentum"}]}extra"""u8.ToArray());
        var length = input.Length - 5;
        Assert.Throws<OperationCanceledException>(() => catalog.Read(input, length, new CancellationToken(true), Tree));
        new GodotSupplementalText().Read(input, long.MaxValue, default, Tree);
        Assert.Equal(0, input.Position);
        catalog.Read(input, length, default, Tree);
        Assert.Equal(length, input.Position);
        Assert.Single(catalog.Messages);
        input.Position = 0;
        catalog.Read(input, length, default, Tree);
        Assert.Empty(catalog.Messages);
    }
}
