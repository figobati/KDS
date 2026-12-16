using System.IO;
using System.Text;
using Kds.App.Core;
using Xunit;

namespace Kds.App.Tests;

/// <summary>辅助逻辑：终端列表解析、DPAPI 往返、壳日志清理（均在隔离临时目录/当前用户范围）。</summary>
public sealed class SupportTests
{
    [Fact]
    public void TerminalList_ParsesOkResponseAndRejectsErrors()
    {
        const string okJson = """
        {
          "ErrorCode": "OK",
          "Total": 2,
          "Items": [
            { "Uid": "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a", "TerminalCode": "T01", "TerminalName": "热菜档口屏" },
            { "Uid": "3cc4e7cb-dc62-5a7b-80ee-d6242bca3f9b", "TerminalCode": "T02", "TerminalName": "凉菜屏" }
          ]
        }
        """;

        Assert.True(TerminalList.TryParse(okJson, out var items, out var error), error);
        Assert.Equal(2, items.Count);
        Assert.Equal(Guid.Parse("2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a"), items[0].Uid);
        Assert.Equal("T01", items[0].TerminalCode);
        Assert.Equal("热菜档口屏", items[0].TerminalName);
        Assert.Equal("T01 · 热菜档口屏", TerminalList.FormatLabel(items[0]));

        Assert.False(TerminalList.TryParse("{\"ErrorCode\":\"Unauthorized\",\"Total\":0,\"Items\":[]}", out _, out var codeError));
        Assert.Contains("Unauthorized", codeError);
        Assert.False(TerminalList.TryParse("not json", out _, out _));
        Assert.False(TerminalList.TryParse("{\"ErrorCode\":\"OK\"}", out _, out _));
        Assert.False(TerminalList.TryParse("{\"ErrorCode\":\"OK\",\"Items\":[{\"Uid\":\"bad\"}]}", out _, out _));
        Assert.False(TerminalList.TryParse("", out _, out _));
    }

    [Fact]
    public void DeviceKeyProtection_RoundTripsAndHandlesGarbage()
    {
        // 空值视为未配置
        Assert.Equal(string.Empty, DeviceKeyProtection.Protect(string.Empty));
        Assert.True(DeviceKeyProtection.TryUnprotect("", out var empty, out var emptyError));
        Assert.Equal(string.Empty, empty);
        Assert.Null(emptyError);

        // 往返：含 & = + 与中文
        const string key = "k&y=+中文 device-key";
        var protectedValue = DeviceKeyProtection.Protect(key);
        Assert.NotEqual(key, protectedValue);
        Assert.True(DeviceKeyProtection.TryUnprotect(protectedValue, out var plain, out var error));
        Assert.Null(error);
        Assert.Equal(key, plain);

        // 非法 Base64 / 损坏密文：不抛异常，返回 false
        Assert.False(DeviceKeyProtection.TryUnprotect("not base64 !!", out _, out var base64Error));
        Assert.NotNull(base64Error);

        var garbage = Convert.ToBase64String(Encoding.UTF8.GetBytes("not dpapi ciphertext"));
        Assert.False(DeviceKeyProtection.TryUnprotect(garbage, out _, out var dpapiError));
        Assert.NotNull(dpapiError);
    }

    [Fact]
    public void ShellLog_CleansByFilenameDate()
    {
        var root = Path.Combine(Path.GetTempPath(), "kds-shell-log-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var today = new DateTime(2026, 12, 16);
            var oldFile = Path.Combine(root, "kds-shell-20261201.log");
            var edgeFile = Path.Combine(root, "kds-shell-20261210.log");
            var keepFile = Path.Combine(root, "kds-shell-20261216.log");
            var unrelated = Path.Combine(root, "kds-shell-notadate.log");
            File.WriteAllText(oldFile, "old");
            File.WriteAllText(edgeFile, "edge");
            File.WriteAllText(keepFile, "keep");
            File.WriteAllText(unrelated, "unrelated");

            var removed = ShellLog.CleanupDirectory(root, today, retentionDays: 7);

            Assert.Equal(1, removed);
            Assert.False(File.Exists(oldFile));
            Assert.True(File.Exists(edgeFile)); // 恰好 7 天保留
            Assert.True(File.Exists(keepFile));
            Assert.True(File.Exists(unrelated));
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
                // 清理失败忽略
            }
        }
    }
}
