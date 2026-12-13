using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 设计 §2.4 <see cref="StagePathParser"/> 解析契约：八条降级规则 + 值对象取值。
/// </summary>
public sealed class StagePathParserTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Normalize_Blank_FallsBackToAllThreeStages(string? raw)
    {
        var path = StagePathParser.Normalize(raw);

        Assert.Equal("Prep,Cook,Expo", path.ToString());
        Assert.Empty(path.Issues);
    }

    [Fact]
    public void Normalize_ReorderToSystemOrder()
    {
        // 输入 Cook,Prep → 输出 Prep,Cook（按系统序，**不是**保留原序）
        var path = StagePathParser.Normalize("Cook,Prep");

        Assert.Equal("Prep,Cook", path.ToString());
        Assert.Equal(Stage.Prep, path.First);
    }

    [Fact]
    public void Normalize_DeduplicatesKeepingFirst()
    {
        var path = StagePathParser.Normalize("Prep,Prep,Cook");

        Assert.Equal("Prep,Cook", path.ToString());
        Assert.Empty(path.Issues);
    }

    [Fact]
    public void Normalize_DropsUnknownStageWithWarning()
    {
        var path = StagePathParser.Normalize("Prep,Wok,Cook");

        Assert.Equal("Prep,Cook", path.ToString());
        var issue = Assert.Single(path.Issues);
        Assert.Equal(StagePathIssueCode.UnknownStage, issue.Code);
        Assert.Equal(StagePathSeverity.Warning, issue.Severity);
        Assert.Equal("Wok", issue.Token);
        Assert.Equal("STAGE_PATH_UNKNOWN_STAGE", issue.WireCode);
    }

    [Fact]
    public void Normalize_AllInvalid_DegradesToExpoWithError()
    {
        var path = StagePathParser.Normalize("xx,yy");

        Assert.Equal("Expo", path.ToString());
        var issue = Assert.Single(path.Issues);
        Assert.Equal(StagePathIssueCode.AllInvalid, issue.Code);
        Assert.Equal(StagePathSeverity.Error, issue.Severity);
        Assert.Equal("STAGE_PATH_ALL_INVALID", issue.WireCode);
    }

    [Fact]
    public void Normalize_SingleStage_KeepsThatStage()
    {
        var path = StagePathParser.Normalize("Expo");

        Assert.Equal("Expo", path.ToString());
        Assert.Equal(Stage.Expo, path.First);
    }

    [Fact]
    public void Resolve_ItemScopeBeatsTypeScope_NoIntersectionOrUnion()
    {
        // 品项级 Cookie,Expo + 品类级 Prep,Cook,Expo → [Cook,Expo]
        var path = StagePathParser.Resolve(
            itemScopePath: "Cook,Expo",
            typeScopePath: "Prep,Cook,Expo",
            typeDefaultPath: null);

        Assert.Equal("Cook,Expo", path.ToString());
    }

    [Fact]
    public void Resolve_ItemScopeBlank_FallsBackToTypeScope()
    {
        var path = StagePathParser.Resolve(
            itemScopePath: "  ",
            typeScopePath: "Prep,Expo",
            typeDefaultPath: "Cook");

        Assert.Equal("Prep,Expo", path.ToString());
    }

    [Fact]
    public void Resolve_ItemAndTypeBlank_FallsBackToTypeDefault()
    {
        var path = StagePathParser.Resolve(
            itemScopePath: null,
            typeScopePath: "",
            typeDefaultPath: "Expo");

        Assert.Equal("Expo", path.ToString());
    }

    [Fact]
    public void Resolve_AllBlank_FallsBackToSystemDefault()
    {
        var path = StagePathParser.Resolve(null, null, null);

        Assert.Equal("Prep,Cook,Expo", path.ToString());
        Assert.Equal(StagePathSnapshot.Default, path);
    }

    [Fact]
    public void ValueObject_NextAndContainsFollowPathOrder()
    {
        var path = StagePathParser.Normalize("Prep,Expo");

        Assert.True(path.Contains(Stage.Prep));
        Assert.True(path.Contains(Stage.Expo));
        Assert.False(path.Contains(Stage.Cook), "Path 不含 Cook（越级路径）");
        Assert.Equal(Stage.Expo, path.Next(Stage.Prep));
        Assert.Null(path.Next(Stage.Expo));
        Assert.Null(path.Next(Stage.Cook));
    }

    [Fact]
    public void ValueObject_BetweenReturnsStrictlySkippedStages()
    {
        var path = StagePathParser.Normalize("Prep,Cook,Expo");

        Assert.Equal(new[] { Stage.Cook }, path.Between(Stage.Prep, Stage.Expo));
        Assert.Empty(path.Between(Stage.Prep, Stage.Cook));
        Assert.Empty(path.Between(Stage.Expo, Stage.Prep));
    }
}
