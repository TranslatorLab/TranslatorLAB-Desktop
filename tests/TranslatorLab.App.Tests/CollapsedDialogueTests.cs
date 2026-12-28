namespace TranslatorLab.App.Tests;

public sealed class CollapsedDialogueTests
{
    private const string Fault = "我现在要走。";

    private static (string Source, string Target)[] Sample(string sentence = Fault, int repeated = 8)
    {
        string[] subjects = ["Alice", "Bert", "Cara", "Dean", "Emil", "Faye", "Gina", "Hugo", "Ivan", "June"];
        string[] verbs = ["brought", "lost", "borrowed", "saw", "bought"];
        string[] colours = ["red", "purple", "brown", "blue", "yellow", "orange", "black"];
        string[] items = ["hat", "basket", "ball", "bicycle", "scarf", "coat"];
        string[] locations = ["town", "home", "school", "work"];
        return Enumerable.Range(0, 20).Select(i =>
        {
            string source = $"{subjects[i % 10]} {verbs[(i + i / 10) % 5]} the {colours[i % 7]} {items[i % 6]} near {locations[i % 4]}.";
            string other = $"请翻到第{i + 1}页。";
            string target = i < repeated ? sentence + other + sentence : i % 2 == 0 ? other + sentence : sentence + other;
            return (source, target);
        }).ToArray();
    }

    [Fact]
    public void ReturnsOnlyContaminatedOriginalSourcesWithoutChangingKeys()
    {
        var lines = Sample();
        lines[0] = ("[V003] " + lines[0].Source, lines[0].Target);
        var more = new (string Source, string Target)[]
        {
            ("No.", Fault),
            ("Did you hear the same announcement this morning?", "他说我现在要走。"),
            ("People nearby noticed something unusual on the road.", "公路上发生了什么事？"),
            ("我们听到了同一句话。How long have you been here today?", Fault)
        };
        var detected = CollapsedDialogue.Detect(lines.Concat(more).Concat(lines));
        Assert.True(detected.SetEquals(lines.Select(line => line.Source)));
    }

    [Fact]
    public void AChapterNeedsDistinctSourcesAndRepeatedSentencesWithinMultipleTranslations()
    {
        var lines = Sample();
        Assert.Empty(CollapsedDialogue.Detect(lines.Take(19)));
        Assert.Empty(CollapsedDialogue.Detect(lines.Skip(10)));
        Assert.Empty(CollapsedDialogue.Detect(Sample(repeated: 7)));
        Assert.Empty(CollapsedDialogue.Detect(Enumerable.Range(0, 200)
            .Select(i => (lines[i % 6].Source + $" [V{i:000}]", lines[i % 20].Target))));
    }

    [Theory]
    [InlineData("知道了。")]
    [InlineData("哈哈哈哈哈哈。")]
    [InlineData("阿尔弗雷德。")]
    [InlineData("“我现在要走。”")]
    [InlineData("我现在要走！")]
    [InlineData("我现在要走，")]
    [InlineData("[V001]我现在要走。")]
    [InlineData("我现在要走[V003]。")]
    public void IgnoresShortRepliesNamesTagsAndSentenceFragments(string phrase) =>
        Assert.Empty(CollapsedDialogue.Detect(Sample(phrase)));

    [Fact]
    public void IgnoresCommonOriginalPhrasesAndRepeatedReplies()
    {
        var sample = Sample();
        Assert.Empty(CollapsedDialogue.Detect(sample.Select(row => ("Hear this! " + row.Source, row.Target))));
        Assert.Empty(CollapsedDialogue.Detect(sample.Select(row => (row.Source + " Time to leave.", row.Target))));
        Assert.Empty(CollapsedDialogue.Detect(sample.Select(row => (row.Source, Fault + Fault))));
        Assert.Empty(CollapsedDialogue.Detect(sample.Select(row => (row.Source, Fault + row.Target))));
        Assert.Empty(CollapsedDialogue.Detect(sample.Select(row => (row.Source, "在下个路口转弯。" + row.Target))));
    }

    [Fact]
    public void ShortContaminatedNeighborsNeedAConfirmedLocalClusterAndAnExtraCloser()
    {
        const string phrase="我现在就得走了。";
        var anchors=Sample(phrase).Select(x=>(x.Source,Target:x.Target+")")).ToArray();
        var neighbors=new (string Source,string Target)[]{
            ("Are we there?", "天亮了。"+phrase+"）"),
            ("[hero] Wait!", "好吧，"+phrase+phrase+")"),
            ("(On my way.)", "路上。"+phrase+")"),
            ("Is the café around the corner?", "转个弯。"+phrase+")"),
        };
        var keep=new (string Source,string Target)[]{
            ("See you!",phrase),
            ("Why?", "("+phrase+")"),
            ("Ready?", "听好。"+phrase+"[note)]"),
            ("再见。",phrase+")"),
            ("My favorite 花 has opened.",phrase+")"),
            ("Café!",phrase+")"),
            ("[actor]",phrase+")"),
            ("Already?)", phrase+")"),
            ("Hello again.", "另一句话。)"),
        };
        var distant=Enumerable.Range(1,20).Select(i=>($"Wait at exit {i}.","请在门口等。"));
        var lines=neighbors.Concat(anchors).Concat(keep).Concat(distant)
            .Append(("Do it now!",phrase+")"));
        Assert.True(CollapsedDialogue.Detect(lines).SetEquals(
            anchors.Concat(neighbors).Select(x=>x.Source)));
    }

    [Fact]
    public void BalancedOrUnconfirmedAnchorsCannotExpandToWeakEvidence()
    {
        const string phrase="我现在就得走了。";
        var sample=Sample(phrase);
        var unusual=("Just go!",phrase+")");
        Assert.DoesNotContain(unusual.Item1,CollapsedDialogue.Detect(sample.Prepend(unusual)));
        var tooFew=sample.Take(19).Select(x=>(x.Source,x.Target+")")).Prepend(unusual);
        Assert.Empty(CollapsedDialogue.Detect(tooFew));
        var brief=Sample().Select(x=>(x.Source,x.Target+")")).Prepend(("Bye!",Fault+")"));
        Assert.DoesNotContain("Bye!",CollapsedDialogue.Detect(brief));
    }

    [Fact]
    public void MatchingSentenceAloneCannotCondemnAnOtherwiseIntactTranslation()
    {
        var unrelated = new (string Source, string Target)[] {
            ("I can't stay with you. I have to go now.", "我不能陪你。" + Fault),
            ("I'm afraid I must leave right away.", Fault),
            ("[V105] I have to go now... Will you wait for me?", Fault + "你会等我吗？"),
            ("I'm afraid I must leave now, before it gets dark.", Fault),
        };
        var expected = Sample();
        Assert.True(CollapsedDialogue.Detect(expected.Concat(unrelated))
            .SetEquals(expected.Select(x => x.Source)));
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("missing")]
    [InlineData("menu")]
    public void NeighborDistanceIncludesSkippedPositions(string gap)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string phrase = "我现在就得走了。";
            var layer = RenPyNativeLanguageContext.Scope("english", "");
            var file = Path.Combine(root.FullName, "translations.json");
            var values = new Dictionary<string, string>();
            var qualities = new Dictionary<string, int>();
            var rows = new List<CatalogEntry>();
            void Add(string source, string target, string kind = "dialogue", int quality = 0)
            {
                rows.Add(new CatalogEntry(kind, source, "label:city", "game/story.rpy", "line:" + (rows.Count + 1)));
                if (quality < 0) return;
                var key = TranslationCache.Key("auto", "zh-CN", kind, layer, source);
                values.Add(key, target);
                qualities.Add(key, quality);
            }
            foreach (var (source, target) in Sample(phrase)) Add(source, target + ")");
            Add("Go on!", phrase + ")");
            for (int i = 0; i < 12; ++i)
                Add($"Exit {i}", $"出口 {i}", gap == "menu" ? "menu" : "dialogue",
                    gap == "manual" ? 200 : gap == "missing" ? -1 : 0);
            Add("Please wait!", phrase + ")");
            File.WriteAllBytes(file, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new { version = 5, revision = 1, entries = values, qualities }));
            var cache = new TranslationCache(file);
            Assert.Equal(21, cache.QuarantineShiftedDialogue(rows, "auto", "zh-CN", layer, default));
            Assert.True(cache.TryGet("auto", "zh-CN", "dialogue", layer, "Please wait!", out _));
            Assert.False(cache.TryGet("auto", "zh-CN", "dialogue", layer, "Go on!", out _));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ATaggedRepeatedPhraseMustStandOnItsOwn()
    {
        var sample = Sample();
        Assert.Empty(CollapsedDialogue.Detect(sample.Select(row =>
            (row.Source, row.Target.Replace(Fault, "本来我现在要走，但是改变了主意。")))));
        Assert.Empty(CollapsedDialogue.Detect(sample.Select(row =>
            (row.Source, row.Target.Replace(Fault, "我现在要走")))));
    }

    private const string Fragment = "我已经在车站等你";
    private static (string Source, string Target)[] FragmentSample(string phrase = Fragment, int repeats = 8)
    {
        string[] nouns = ["纸船", "纸伞", "明信片", "收据", "相机", "钱包", "橡皮", "钥匙", "雨衣", "铅笔",
            "围巾", "墨水", "鞋子", "剪刀", "地图", "草帽", "纸张", "包裹", "外套", "茶叶"];
        return Sample().Select((row, i) => (row.Source, i < repeats
            ? phrase + "……忘了拿" + nouns[i] + "！" + phrase + "……"
            : "找到" + nouns[i] + "，" + phrase + "！")).ToArray();
    }

    [Fact]
    public void RepeatedClausesNeedBothAChapterClusterAndLineEvidence()
    {
        var sample = FragmentSample();
        var ordinary = ("I am waiting at the station. Will you meet me there? I am waiting at the station.",
            Fragment + "！你会来吗？" + Fragment + "！");
        var lines = sample.Append(ordinary).Concat(sample).ToArray();
        Assert.True(CollapsedDialogue.Detect(lines).SetEquals(sample.Take(8).Select(r => r.Source)));
        Assert.Empty(CollapsedDialogue.Detect(sample.Take(19)));
        Assert.Empty(CollapsedDialogue.Detect(FragmentSample(repeats: 7)));
        Assert.Empty(CollapsedDialogue.Detect(sample.Take(10).Concat(sample.Take(10))));
        Assert.Empty(CollapsedDialogue.Detect(sample.Skip(10)));
    }

    [Fact]
    public void ExpandedRepeatsNeedALongSourceAndVisibleExtraCharacters()
    {
        const string source = "The children followed a winding path to the lighthouse.";
        const string prefix = Fragment + "，大家把行李搬到车上以后又一起穿过小巷走到广场对面的商店门口，";
        var expanded = (source, prefix + Fragment + "！");
        var brief = ("Grace took the old book home.", expanded.Item2);
        var tag = "[variable_that_is_not_a_translation]";
        var intact = ("The gardener carried an old wooden ladder across the courtyard.",
            Fragment + "，" + tag + "，" + Fragment + "！");
        var single = ("Someone carefully cleaned the floor before opening the store.", prefix + "然后在路边等车。");
        var detected = CollapsedDialogue.Detect(FragmentSample().Append(expanded).Append(brief)
            .Append(intact).Append(single));
        Assert.Contains(source, detected);
        Assert.DoesNotContain(brief.Item1, detected);
        Assert.DoesNotContain(intact.Item1, detected);
        Assert.DoesNotContain(single.Item1, detected);
        Assert.Empty(CollapsedDialogue.Detect([expanded]));
    }

    [Theory]
    [InlineData("我在车站等你")]
    [InlineData("亚历山大维克托夫")]
    [InlineData("你我你我你我你我")]
    [InlineData("我已经到达终点站")]
    [InlineData("[我已经在车站等你]")]
    [InlineData("{我已经在车站等你}")]
    public void ShortOrUnmarkedNamesChantsAndControlsCannotEstablishACluster(string phrase) =>
        Assert.Empty(CollapsedDialogue.Detect(FragmentSample(phrase)));

    [Fact]
    public void PreservesSourceRefrainsTemplateVariationsAndFixedSignatures()
    {
        var sample = FragmentSample();
        Assert.Empty(CollapsedDialogue.Detect(sample.Select((r, i) =>
            (i < 7 ? r.Source + " Town gate." : r.Source, r.Target))));
        Assert.Empty(CollapsedDialogue.Detect(sample.Select((r, i) =>
            ("Collect [item" + i + "] from the city market before sunset.", r.Target))));
        Assert.Empty(CollapsedDialogue.Detect(sample.Select((row, i) => (row.Source,
            (i < 8 ? Fragment + "……" : "") + $"分数 {i} [hero{i}]！" + Fragment + "……"))));
        Assert.Empty(CollapsedDialogue.Detect(sample.Select(r => (r.Source, Fragment + "……" + r.Target))));
        Assert.Empty(CollapsedDialogue.Detect(sample.Select((r, i) =>
            (r.Source, r.Target.Replace(Fragment, Fragment + (i % 2 == 0 ? "们" : "呢"))))));
    }
}
