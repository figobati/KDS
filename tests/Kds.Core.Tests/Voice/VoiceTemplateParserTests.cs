using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="VoiceTemplateParser"/>：切词（Literal / Placeholder）+ 花括号配对问题 + 变量清单（设计 §4.3 / §4.4）。
/// </summary>
public sealed class VoiceTemplateParserTests
{
    [Fact]
    public void Parse_NullOrEmpty_YieldsNoTokensNoIssues()
    {
        foreach (var template in new[] { null, string.Empty })
        {
            var parse = VoiceTemplateParser.Parse(template);

            Assert.Empty(parse.Tokens);
            Assert.Empty(parse.Issues);
            Assert.False(parse.HasIssues);
        }
    }

    [Fact]
    public void Parse_PureLiteral_IsSingleLiteralToken()
    {
        var parse = VoiceTemplateParser.Parse("请取餐");

        var token = Assert.Single(parse.Tokens);
        Assert.Equal(VoiceTemplateTokenKind.Literal, token.Kind);
        Assert.False(token.IsPlaceholder);
        Assert.Equal("请取餐", token.Text);
        Assert.Equal(0, token.Index);
        Assert.Equal(3, token.Length);
        Assert.Equal(string.Empty, token.Name);
        Assert.Empty(parse.Issues);
    }

    [Fact]
    public void Parse_Mixed_IndexesAreOffsetsIntoOriginalTemplate()
    {
        // "A05桌，{TableNo}已好"："A05桌，" 占 0..4，占位符从下标 5 开始、长 9
        var parse = VoiceTemplateParser.Parse("A05桌，{TableNo}已好");

        Assert.Empty(parse.Issues);
        Assert.Equal(3, parse.Tokens.Count);

        Assert.Equal(VoiceTemplateTokenKind.Literal, parse.Tokens[0].Kind);
        Assert.Equal("A05桌，", parse.Tokens[0].Text);
        Assert.Equal(0, parse.Tokens[0].Index);
        Assert.Equal(5, parse.Tokens[0].Length);

        Assert.Equal(VoiceTemplateTokenKind.Placeholder, parse.Tokens[1].Kind);
        Assert.Equal("{TableNo}", parse.Tokens[1].Text);
        Assert.Equal("TableNo", parse.Tokens[1].Name);
        Assert.Equal(5, parse.Tokens[1].Index);
        Assert.Equal(9, parse.Tokens[1].Length);

        Assert.Equal(VoiceTemplateTokenKind.Literal, parse.Tokens[2].Kind);
        Assert.Equal("已好", parse.Tokens[2].Text);
        Assert.Equal(14, parse.Tokens[2].Index);
    }

    [Fact]
    public void Parse_AdjacentPlaceholders_AreSeparateTokens()
    {
        var parse = VoiceTemplateParser.Parse("{TableNo}{DishNames}");

        Assert.Empty(parse.Issues);
        Assert.Equal(2, parse.Tokens.Count);
        Assert.Equal("TableNo", parse.Tokens[0].Name);
        Assert.Equal("DishNames", parse.Tokens[1].Name);
        Assert.Equal(9, parse.Tokens[1].Index);
        Assert.Equal(11, parse.Tokens[1].Length);
    }

    [Fact]
    public void Parse_WhitespaceInsideBraces_IsNotAParseIssue_ButNameIsNotTrimmed()
    {
        // "{ TableNo }" 无花括号配对问题，但 Name 保留空白 → 校验期按未知变量处理（设计 §4.4）
        var parse = VoiceTemplateParser.Parse("A{ TableNo }B");

        Assert.Empty(parse.Issues);
        var placeholder = Assert.Single(parse.Tokens, token => token.IsPlaceholder);
        Assert.Equal(" TableNo ", placeholder.Name);
        Assert.False(VoiceVariables.IsKnown(placeholder.Name));
    }

    // ===== 花括号未配（B35 四类 + 边界） =====

    [Fact]
    public void Parse_UnclosedOpenBrace_ReportsIssueAndKeepsRemainderAsLiteral()
    {
        // B35-1："A{TableNo已好" — 未闭合 '{'，Index 指向 '{'，Length 到正文末尾
        var parse = VoiceTemplateParser.Parse("A{TableNo桌已好");

        var issue = Assert.Single(parse.Issues);
        Assert.Equal(VoiceTemplateIssueCodes.BraceUnbalanced, issue.Code);
        Assert.Equal(1, issue.Index);
        Assert.Equal("A", parse.Tokens[0].Text);
        Assert.Equal("{TableNo桌已好", parse.Tokens[1].Text);
        Assert.All(parse.Tokens, token => Assert.False(token.IsPlaceholder));
    }

    [Fact]
    public void Parse_UnclosedOpenBraceAtVeryStart_ReportsWholeTemplateLength()
    {
        // B35-1 变体："{TableNo桌已好"
        var parse = VoiceTemplateParser.Parse("{TableNo桌已好");

        var issue = Assert.Single(parse.Issues);
        Assert.Equal(VoiceTemplateIssueCodes.BraceUnbalanced, issue.Code);
        Assert.Equal(0, issue.Index);
        Assert.Equal(11, issue.Length);
        Assert.True(parse.HasIssues);
    }

    [Fact]
    public void Parse_StrayCloseBrace_ReportsIssueAndKeepsBraceAsLiteral()
    {
        // B35-2："TableNo}桌" — 孤立 '}'
        var parse = VoiceTemplateParser.Parse("TableNo}桌");

        var issue = Assert.Single(parse.Issues);
        Assert.Equal(VoiceTemplateIssueCodes.BraceUnbalanced, issue.Code);
        Assert.Equal(7, issue.Index);
        Assert.Equal(1, issue.Length);
        Assert.DoesNotContain(parse.Tokens, token => token.IsPlaceholder);
        Assert.Equal("TableNo}桌", string.Concat(parse.Tokens.Select(token => token.Text)));
    }

    [Fact]
    public void Parse_NestedBraces_ReportsOuterBraceIssueAndStillTokenizesInnerPlaceholder()
    {
        // B35-3："{{TableNo}}" — 外层 '{' 先遇 '{'（嵌套）
        var parse = VoiceTemplateParser.Parse("{{TableNo}}");

        Assert.Equal(2, parse.Issues.Count);
        Assert.All(parse.Issues, issue => Assert.Equal(VoiceTemplateIssueCodes.BraceUnbalanced, issue.Code));
        Assert.Equal(0, parse.Issues[0].Index);   // 外层 '{' 嵌套
        Assert.Equal(1, parse.Issues[0].Length);
        Assert.Equal(10, parse.Issues[1].Index);  // 末尾多余 '}'
        Assert.Equal(1, parse.Issues[1].Length);

        var placeholder = Assert.Single(parse.Tokens, token => token.IsPlaceholder);
        Assert.Equal("{TableNo}", placeholder.Text);
        Assert.Equal(1, placeholder.Index);
    }

    [Fact]
    public void Parse_EmptyPlaceholder_ReportsIssueAndEmitsEmptyNamePlaceholder()
    {
        // B35-4："{}" — 空占位符
        var parse = VoiceTemplateParser.Parse("A{}B");

        var issue = Assert.Single(parse.Issues);
        Assert.Equal(VoiceTemplateIssueCodes.BraceUnbalanced, issue.Code);
        Assert.Equal(1, issue.Index);
        Assert.Equal(2, issue.Length);

        var placeholder = Assert.Single(parse.Tokens, token => token.IsPlaceholder);
        Assert.Equal("{}", placeholder.Text);
        Assert.Equal(string.Empty, placeholder.Name);
        Assert.False(VoiceVariables.IsKnown(placeholder.Name));
    }

    [Fact]
    public void Parse_MultipleUnbalancedSegments_ReportsEachWithOwnIndex()
    {
        var parse = VoiceTemplateParser.Parse("{TableNo}桌}，{DishNames");

        Assert.Equal(2, parse.Issues.Count);
        Assert.Equal(10, parse.Issues[0].Index); // 孤立 '}'（"{TableNo}" 占 0..8，'桌' 在 9）
        Assert.Equal(12, parse.Issues[1].Index); // 未闭合 '{'（到末尾）
    }

    // ===== 变量清单（管理端 Variables 字段 / VoiceTemplate.Variables 列，D16） =====

    [Fact]
    public void DistinctTokens_DedupesKeepingFirstOccurrence_AndKeepsBraces()
    {
        var tokens = VoiceTemplateParser.DistinctTokens("{TableNo}桌，{DishNames}已好，{TableNo}再来");

        Assert.Equal(["{TableNo}", "{DishNames}"], tokens);
    }

    [Fact]
    public void DistinctTokens_IncludesUnknownNames_ValidatorOwnsLegality()
    {
        var tokens = VoiceTemplateParser.DistinctTokens("{TableNo}{TableNumber}");

        Assert.Equal(["{TableNo}", "{TableNumber}"], tokens);
    }

    [Fact]
    public void DistinctTokens_LiteralOnly_IsEmpty()
    {
        Assert.Empty(VoiceTemplateParser.DistinctTokens("请取餐"));
        Assert.Empty(VoiceTemplateParser.DistinctTokens(null));
    }

    [Fact]
    public void JoinDistinctTokens_MatchesSeedDataVariablesColumnShape()
    {
        // 与 SeedData.SeedVoiceTemplatesAsync 的 Variables 列同格式：{A},{B}（带括号、逗号分隔、出现顺序）
        Assert.Equal(
            "{TableNo},{TableNos},{TableName},{DishNames},{DishCount},{GuestCount},{StoreName}",
            VoiceTemplateParser.JoinDistinctTokens(
                "{TableNo}桌，{TableNos}，{TableName}，{DishNames}，{DishCount}，{GuestCount}，{StoreName}"));
        Assert.Equal(string.Empty, VoiceTemplateParser.JoinDistinctTokens(string.Empty));
    }
}
