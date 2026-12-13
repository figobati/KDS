using Kds.Core.Domain.Enums;
using Kds.Core.Reference;
using Kds.Core.Engine;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="MergeRuleByStage"/> 验收：设计文档 §3.4 每工序覆盖 + §3.5 M24。
/// 口径：空/null → 屏级 7 项；工序在 JSON 里只覆盖显式键；解析失败不抛异常，退化为空覆盖集 + Warning。
/// </summary>
public sealed class MergeRuleByStageTests
{
    // ---- 解析 ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_EmptyOrNull_YieldsEmptyOverrideSet(string? json)
    {
        var parsed = MergeRuleByStage.Parse(json);

        Assert.Empty(parsed.ByStage);
        Assert.Empty(parsed.Warnings);
    }

    [Fact]
    public void Parse_ValidJson_ReadsPerStageOverrides()
    {
        var parsed = MergeRuleByStage.Parse(
            """{ "Prep": { "Merge_DiffOrder": true, "Merge_Timeout": false }, "Cook": { "Merge_Hold": false } }""");

        Assert.Equal(2, parsed.ByStage.Count);
        Assert.True(parsed.ByStage[Stage.Prep].Merge_DiffOrder);
        Assert.False(parsed.ByStage[Stage.Prep].Merge_Timeout);
        Assert.Null(parsed.ByStage[Stage.Prep].Merge_Rush);
        Assert.False(parsed.ByStage[Stage.Cook].Merge_Hold);
        Assert.Null(parsed.ByStage[Stage.Cook].Merge_Timeout);
        Assert.Empty(parsed.Warnings);
    }

    [Theory]
    [InlineData("not-a-json")]
    [InlineData("{ \"Prep\": }")]
    [InlineData("[1,2,3]")]
    [InlineData("\"Prep\"")]
    [InlineData("""{ "Prep": { "Merge_Timeout": "false" } }""")]
    [InlineData("""{ "Stage1": { "Merge_Timeout": false } }""")]
    public void Parse_InvalidJson_FallsBackToEmptyOverridesWithWarning(string json)
    {
        var parsed = MergeRuleByStage.Parse(json);

        Assert.Empty(parsed.ByStage);
        Assert.Contains(parsed.Warnings, w => w.Code == EngineWarningCodes.MergeRuleJsonInvalid);
    }

    [Fact]
    public void Parse_UnknownStageKey_DropsThatStageButKeepsValidOnes()
    {
        var parsed = MergeRuleByStage.Parse("""{ "Wok": { "Merge_Timeout": false }, "Expo": { "Merge_Rush": false } }""");

        Assert.Single(parsed.ByStage);
        Assert.True(parsed.ByStage.ContainsKey(Stage.Expo));
        // 未知工序键 = 配置写错，不能静默失效 → 记 Warning（其余合法项照常生效）
        Assert.Contains(parsed.Warnings, w => w.Code == EngineWarningCodes.MergeRuleJsonInvalid);
    }

    [Fact]
    public void Parse_UnknownSwitchKey_IsIgnoredWithWarning()
    {
        var parsed = MergeRuleByStage.Parse("""{ "Prep": { "Merge_Whatever": false, "Merge_Hold": false } }""");

        Assert.False(parsed.ByStage[Stage.Prep].Merge_Hold);
        Assert.Null(parsed.ByStage[Stage.Prep].Merge_Timeout);
        Assert.Contains(parsed.Warnings, w => w.Code == EngineWarningCodes.MergeRuleJsonInvalid);
    }

    [Fact]
    public void Parse_LowerCaseStageAndSwitchKeys_AreAccepted()
    {
        // 容错：PRD 强制 PascalCase，但配置手写出大小写偏差不得静默失效
        var parsed = MergeRuleByStage.Parse("""{ "prep": { "merge_timeout": false } }""");

        Assert.False(parsed.ByStage[Stage.Prep].Merge_Timeout);
    }

    [Fact]
    public void Parse_EmptyStageObject_MeansNoOverride()
    {
        var parsed = MergeRuleByStage.Parse("""{ "Prep": {} }""");

        Assert.True(parsed.ByStage[Stage.Prep] == MergeRuleOverride.Empty);
    }

    // ---- OverrideWith：差项继承屏级 ----

    [Fact]
    public void OverrideWith_Null_ReturnsScreenRule()
    {
        var rule = MergeRule.AllOn with { Merge_Rush = false };

        var effective = rule.OverrideWith(null);

        Assert.Equal(rule, effective);
    }

    [Fact]
    public void OverrideWith_ExplicitKeysWinAndMissingKeysInherit()
    {
        var screenRule = new MergeRule(
            Merge_DiffOrder: true,
            Merge_DiffFlavor: true,
            Merge_DineInTakeaway: true,
            Merge_ComboAndNormal: true,
            Merge_Timeout: true,
            Merge_Rush: false,
            Merge_Hold: true);

        var effective = screenRule.OverrideWith(new MergeRuleOverride(Merge_Timeout: false));

        Assert.False(effective.Merge_Timeout);   // 覆盖
        Assert.False(effective.Merge_Rush);      // 继承屏级 false
        Assert.True(effective.Merge_DiffOrder);  // 继承屏级 true
    }

    [Fact]
    public void Resolve_StageNotInJson_ReturnsScreenRule()
    {
        var parsed = MergeRuleByStage.Parse("""{ "Cook": { "Merge_Timeout": false } }""");
        var screenRule = MergeRule.AllOn;

        var prepRule = parsed.Resolve(Stage.Prep, screenRule);

        Assert.Equal(screenRule, prepRule);
    }

    [Fact]
    public void Resolve_StageInJson_AppliesOverride()
    {
        var parsed = MergeRuleByStage.Parse("""{ "Cook": { "Merge_Timeout": false } }""");

        var cookRule = parsed.Resolve(Stage.Cook, MergeRule.AllOn);

        Assert.False(cookRule.Merge_Timeout);
        Assert.True(cookRule.Merge_DiffOrder);
    }

    // ---- M24：每工序覆盖 → 同期两行在 Prep 拆、在 Cook 合 ----

    [Fact]
    public void M24_PrepOverridesTimeoutOff_CookKeepsItOn_SplitsOnlyPrep()
    {
        var overrides = MergeRuleByStage.Parse("""{ "Prep": { "Merge_Timeout": false }, "Cook": { "Merge_Timeout": true } }""");
        var visible = new EffectiveStageSet(new HashSet<Stage> { Stage.Prep, Stage.Cook, Stage.Expo });

        var normal = LineFactory.Create(isTimeoutNow: false);
        var timeout = LineFactory.Create(isTimeoutNow: true);

        var normalKeys = MergeKeyBuilder.BuildForStages(normal, MergeRule.AllOn, overrides, visible);
        var timeoutKeys = MergeKeyBuilder.BuildForStages(timeout, MergeRule.AllOn, overrides, visible);

        // Prep：超时关 → 段 x 参与 → 拆
        Assert.NotEqual(normalKeys[Stage.Prep].Value, timeoutKeys[Stage.Prep].Value);
        // Cook：超时开 → 段 x 留空 → 合
        Assert.Equal(normalKeys[Stage.Cook].Value, timeoutKeys[Stage.Cook].Value);
        // Expo：不在 JSON → 继承屏级（开）→ 合
        Assert.Equal(normalKeys[Stage.Expo].Value, timeoutKeys[Stage.Expo].Value);
    }

    [Fact]
    public void M24_InvalidJson_AllStagesKeepScreenRule()
    {
        var overrides = MergeRuleByStage.Parse("{ broken");
        var visible = new EffectiveStageSet(new HashSet<Stage> { Stage.Prep, Stage.Cook, Stage.Expo });
        var line = LineFactory.Create(isTimeoutNow: true);
        var rule = MergeRule.AllOn;

        var set = MergeKeyBuilder.BuildForStages(line, rule, overrides, visible);

        Assert.Equal(MergeKeyBuilder.Build(line, rule).Value, set[Stage.Prep].Value);
        Assert.Equal(MergeKeyBuilder.Build(line, rule).Value, set[Stage.Cook].Value);
        Assert.Equal(MergeKeyBuilder.Build(line, rule).Value, set[Stage.Expo].Value);
    }
}
