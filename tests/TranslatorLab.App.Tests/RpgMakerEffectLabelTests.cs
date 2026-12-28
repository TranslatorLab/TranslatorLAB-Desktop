using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RpgMakerEffectLabelTests
{
    [Theory]
    [InlineData("[Cures all status ailments]", "[治愈所有状态疾病]", "zh-CN", "[解除所有异常状态]")]
    [InlineData("[Cures Confusion]", "[治愈困惑]", "zh-CN", "[解除混乱]")]
    [InlineData("[Cures Darkness]", "[治癒黑暗]", "zh-TW", "[解除黑暗狀態]")]
    [InlineData("[Full HP recovery, Full MP recovery]", "[完全生命值恢复，完全MP恢复]", "zh-CN", "[完全恢复 HP 和 MP]")]
    [InlineData("[HP Recovery: 75%]", "[生命值恢复： 75%]", "zh-CN", "[恢复 75% HP]")]
    [InlineData("[MP Recovery: 300]", "[魔力恢復： 300]", "zh-TW", "[恢復 300 MP]")]
    [InlineData("[TP Regen Rate 3%UP]", "[TP 恢复率 3%提升]", "zh-CN", "[TP 自动恢复率提高 3%]")]
    [InlineData("[Max MP +15%]", "[最大法力值 +15%]", "zh-CN", "[MP 上限 +15%]")]
    [InlineData("[Max HP 10% UP]", "[最大生命值 10% 提升]", "zh-TW", "[HP 上限提高 10%]")]
    public void WholeStatLabelsKeepOriginalUnitsAndAmounts(string src,string draft,string lang,string expected) =>
        Assert.Equal(expected, RpgMakerEffectLabel.Format("auto",lang,src,draft));

    [Theory]
    [InlineData("Use [Cures Poison]", "使用[解毒]")]
    [InlineData("[HP Recovery: 300]", "[恢复 30 点]")]
    [InlineData("[Max HP +10%]", "[上限 -10%]")]
    [InlineData("[Max MP 10%]", "[最高 10%]")]
    [InlineData("[HP 10% UP]", "[生命增加 10%]")]
    [InlineData("[Cures Poison]", @"[解毒\V[1]]")]
    [InlineData("[Cures poison and silence]", "[治愈中毒与沉默]")]
    public void NeverGeneralizeBeyondRecognizedLabels(string src,string draft) =>
        Assert.Equal(draft,RpgMakerEffectLabel.Format("auto","zh-CN",src,draft));

    [Theory]
    [InlineData(true,"description",0,"[解除中毒]")]
    [InlineData(false,"description",0,"[治愈中毒]")]
    [InlineData(true,"description",200,"[治愈中毒]")]
    [InlineData(true,"description",100,"[治愈中毒]")]
    [InlineData(true,"dialogue",0,"[治愈中毒]")]
    public void FormattingIsScopedToRpgMakerDescriptionDrafts(bool engine,string kind,int quality,string expected)
    {
        var cache = new TranslationCache(Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json"),repairRpgMakerText:engine);
        var result = cache.Publish("en","zh-CN",kind,"","[Cures Poison]","[治愈中毒]",
            (TranslationResultQuality)quality,true);
        Assert.True(result.CandidateAccepted);
        Assert.True(cache.TryGet("en","zh-CN",kind,"[Cures Poison]",out var saved));
        Assert.Equal(expected,saved);
    }
}
