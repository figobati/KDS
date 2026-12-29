namespace Kds.Infrastructure.Tests;

using Xunit;

/// <summary>
/// G1 门禁对账「打印子系统 4 表列数」：两份 DDL 新库段（终态）的四张打印表列数必须与
/// <c>docs/Prd/KDS-07-数据库与数据字典.md</c> §9.17–§9.20 列数对账（附录 9A.8 v7.16）逐表相等：
/// <code>PrinterConfig</code> 21 / <code>PrintRule</code> 16（含 D5 迁入的 <c>PrimaryLang/SecondaryLang</c>）/
/// <code>PrintTemplate</code> 17（语言无关）/ <code>PrintJob</code> 31。
/// </summary>
public sealed class PrintDdlReconciliationTests
{
    public static TheoryData<string, string, int> Cases { get; } = new()
    {
        { "KDS-DDL-SQLite.sql", "PrinterConfig", 21 },
        { "KDS-DDL-SQLite.sql", "PrintRule", 16 },
        { "KDS-DDL-SQLite.sql", "PrintTemplate", 17 },
        { "KDS-DDL-SQLite.sql", "PrintJob", 31 },
        { "KDS-DDL-SqlServer.sql", "PrinterConfig", 21 },
        { "KDS-DDL-SqlServer.sql", "PrintRule", 16 },
        { "KDS-DDL-SqlServer.sql", "PrintTemplate", 17 },
        { "KDS-DDL-SqlServer.sql", "PrintJob", 31 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void PrintTable_HasReconciledColumnCount(string ddlFile, string table, int expectedColumns)
    {
        var columns = ReadColumns(ddlFile, table);

        Assert.Equal(expectedColumns, columns.Count);
    }

    [Fact]
    public void PrintTemplate_HasNoLangColumn_AndUsesBodyJson()
    {
        var columns = ReadColumns("KDS-DDL-SQLite.sql", "PrintTemplate");

        Assert.DoesNotContain("Lang", columns);
        Assert.DoesNotContain("BodyHtml", columns);
        Assert.Contains("BodyJson", columns);
        foreach (var added in new[] { "FontBindingsJson", "LangMode", "DualLayout" })
            Assert.Contains(added, columns);

        // 模板语言无关（设计 D5）：PrimaryLang/SecondaryLang 落在绑定层 PrintRule
        Assert.DoesNotContain("PrimaryLang", columns);
        Assert.DoesNotContain("SecondaryLang", columns);
        var ruleColumns = ReadColumns("KDS-DDL-SQLite.sql", "PrintRule");
        Assert.Contains("PrimaryLang", ruleColumns);
        Assert.Contains("SecondaryLang", ruleColumns);
    }

    private static IReadOnlyList<string> ReadColumns(string ddlFile, string table)
    {
        var path = FindDdl(ddlFile);
        var lines = File.ReadAllLines(path);
        var start = Array.FindIndex(lines, l =>
            l.TrimStart().StartsWith("CREATE TABLE " + table + " ", StringComparison.Ordinal)
            || l.TrimStart().StartsWith("CREATE TABLE " + table + "(", StringComparison.Ordinal)
            || l.TrimStart() == "CREATE TABLE " + table + " (");
        Assert.True(start >= 0, $"DDL {ddlFile} 里找不到表 {table}");

        var afterMarker = Array.FindIndex(lines, l => l.Contains("KDS-UPGRADE-SCRIPT-BEGIN", StringComparison.Ordinal));
        Assert.True(start < afterMarker, $"{table} 必须在新库建表段（升级脚本标记之前）");

        var columns = new List<string>();
        for (var i = start + 1; i < afterMarker; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed.StartsWith(");", StringComparison.Ordinal))
                break;
            if (trimmed.Length == 0 || trimmed.StartsWith("--", StringComparison.Ordinal))
                continue;
            if (trimmed.StartsWith("CONSTRAINT ", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("PRIMARY KEY", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("UNIQUE ", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("FOREIGN KEY", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("CHECK ", StringComparison.OrdinalIgnoreCase))
                continue;

            var name = trimmed.Split([' ', '\t'], 2)[0].Trim('"', '[', ']', ',');
            columns.Add(name);
        }

        Assert.NotEmpty(columns);
        return columns;
    }

    private static string FindDdl(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "docs", "Prd", fileName);
            if (File.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }

        throw new FileNotFoundException($"找不到 docs/Prd/{fileName}（测试需在仓库内运行）");
    }
}
