using System.IO;
using System.Text;
using System.Text.Json;
using Kds.App.Core;
using Xunit;

namespace Kds.App.Tests;

/// <summary>屏 profile 契约（设计 §3.4）：SchemaVersion、字段校验、JSON 非法、缺失、原子落盘。</summary>
public sealed class ProfileTests
{
    private static ScreenProfile ValidProfile(string name = "screen-1") => new()
    {
        SchemaVersion = 1,
        Profile = name,
        ServerBaseUrl = "http://localhost:5000",
        MonitorDeviceName = @"\\.\DISPLAY1",
        MonitorIndex = 1,
        Fullscreen = true,
        Kiosk = true,
        TerminalId = "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a",
        DeviceKeyProtected = "",
        Operator = "",
        PollMilliseconds = null,
    };

    [Fact]
    public void Profile_ValidatesSchemaAndFields()
    {
        // 合法
        Assert.Empty(ProfileValidator.Validate(ValidProfile(), "screen-1"));

        // SchemaVersion 非 1
        var badVersion = ValidProfile();
        badVersion.SchemaVersion = 2;
        Assert.Contains(ProfileValidator.Validate(badVersion, "screen-1"), e => e.Contains("SchemaVersion", StringComparison.Ordinal));

        // Profile 与文件名不一致
        var mismatch = ValidProfile("screen-2");
        Assert.Contains(ProfileValidator.Validate(mismatch, "screen-1"), e => e.Contains("不一致", StringComparison.Ordinal));

        // Profile 名非法
        var badName = ValidProfile("Screen_1");
        Assert.Contains(ProfileValidator.Validate(badName, "Screen_1"), e => e.Contains("Profile 名非法", StringComparison.Ordinal));

        // ServerBaseUrl 非法（带路径）
        var badUrl = ValidProfile();
        badUrl.ServerBaseUrl = "http://localhost:5000/app.html";
        Assert.Contains(ProfileValidator.Validate(badUrl, "screen-1"), e => e.Contains("ServerBaseUrl", StringComparison.Ordinal));

        // TerminalId 非 GUID
        var badTerminal = ValidProfile();
        badTerminal.TerminalId = "not-a-guid";
        Assert.Contains(ProfileValidator.Validate(badTerminal, "screen-1"), e => e.Contains("TerminalId", StringComparison.Ordinal));

        // MonitorIndex 0
        var badMonitorIndex = ValidProfile();
        badMonitorIndex.MonitorIndex = 0;
        Assert.Contains(ProfileValidator.Validate(badMonitorIndex, "screen-1"), e => e.Contains("MonitorIndex", StringComparison.Ordinal));

        // MonitorDeviceName 形状非法
        var badDevice = ValidProfile();
        badDevice.MonitorDeviceName = "DISPLAY1";
        Assert.Contains(ProfileValidator.Validate(badDevice, "screen-1"), e => e.Contains("MonitorDeviceName", StringComparison.Ordinal));

        // 空 TerminalId / 空 Monitor 为合法（可选字段）
        var minimal = ValidProfile();
        minimal.TerminalId = "";
        minimal.MonitorDeviceName = null;
        minimal.MonitorIndex = null;
        minimal.PollMilliseconds = 999999; // 越界由运行期夹取，不报校验错
        Assert.Empty(ProfileValidator.Validate(minimal, "screen-1"));

        // JSON 语法非法 → Invalid，带原因
        var parsedBadJson = ProfileStore.Parse(@"C:\x\screen-1.json", "screen-1", "{ not json");
        Assert.Equal(ProfileLoadStatus.Invalid, parsedBadJson.Status);
        Assert.False(string.IsNullOrEmpty(parsedBadJson.Error));

        // 未知 SchemaVersion 的 JSON → Invalid
        var wrongSchemaJson = JsonSerializer.Serialize(new
        {
            SchemaVersion = 2,
            Profile = "screen-1",
            ServerBaseUrl = "http://localhost:5000",
        });
        var parsedWrongSchema = ProfileStore.Parse(@"C:\x\screen-1.json", "screen-1", wrongSchemaJson);
        Assert.Equal(ProfileLoadStatus.Invalid, parsedWrongSchema.Status);
        Assert.Contains("SchemaVersion", parsedWrongSchema.Error);

        // 缺少 SchemaVersion 字段 → 默认 0 → Invalid（不默默按默认值硬跑）
        var missingSchemaJson = "{\"Profile\":\"screen-1\",\"ServerBaseUrl\":\"http://localhost:5000\"}";
        Assert.Equal(ProfileLoadStatus.Invalid, ProfileStore.Parse(@"C:\x\screen-1.json", "screen-1", missingSchemaJson).Status);
    }

    [Fact]
    public void Profile_Store_RoundTripAtomicNoBomAndMissingFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "kds-app-profile-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProfileStore(root);

            // 缺失 → NotFound
            var missing = store.Load("screen-1");
            Assert.Equal(ProfileLoadStatus.NotFound, missing.Status);
            Assert.Equal(Path.Combine(root, "screen-1.json"), missing.Path);

            // 下一个空闲 profile 名
            Assert.Equal("screen-1", store.FindNextFreeProfileName());
            store.Save(ValidProfile("screen-1"));
            Assert.Equal("screen-2", store.FindNextFreeProfileName());
            store.Save(ValidProfile("screen-2"));
            Assert.Equal("screen-3", store.FindNextFreeProfileName());

            // 落盘契约：UTF-8 无 BOM、PascalCase、2 空格缩进
            var path = store.GetProfilePath("screen-1");
            var bytes = File.ReadAllBytes(path);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "profile 不得带 BOM");
            var text = Encoding.UTF8.GetString(bytes);
            Assert.StartsWith("{\n  \"SchemaVersion\": 1,", text);
            Assert.Contains("\n  \"Profile\": \"screen-1\",", text);
            Assert.Contains("\n  \"MonitorDeviceName\": \"\\\\\\\\.\\\\DISPLAY1\",", text);
            Assert.Contains("\n  \"PollMilliseconds\": null", text);
            Assert.DoesNotContain("\t", text);

            // 原子写入不留临时文件
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));

            // 回读一致
            var loaded = store.Load("screen-1");
            Assert.Equal(ProfileLoadStatus.Loaded, loaded.Status);
            var profile = loaded.Profile!;
            Assert.Equal("screen-1", profile.Profile);
            Assert.Equal("http://localhost:5000", profile.ServerBaseUrl);
            Assert.Equal(@"\\.\DISPLAY1", profile.MonitorDeviceName);
            Assert.Equal(1, profile.MonitorIndex);
            Assert.True(profile.Fullscreen);
            Assert.True(profile.Kiosk);
            Assert.Equal("2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a", profile.TerminalId);
            Assert.Null(profile.PollMilliseconds);

            // 损坏文件 → Load 返回 Invalid（不抛异常）
            File.WriteAllText(path, "{ broken", new UTF8Encoding(false));
            var broken = store.Load("screen-1");
            Assert.Equal(ProfileLoadStatus.Invalid, broken.Status);
            Assert.NotNull(broken.Error);

            // 保存非法 profile 直接拒绝
            Assert.Throws<ArgumentException>(() => store.Save(ValidProfile("Bad_Name")));

            // 回读时带尾部斜杠的 ServerBaseUrl 规范化、TerminalId 规范化为小写 D 格式
            var lenientJson = JsonSerializer.Serialize(new
            {
                SchemaVersion = 1,
                Profile = "screen-9",
                ServerBaseUrl = "http://localhost:5000/",
                TerminalId = "2CC4E7CB-DC62-5A7B-80EE-D6242BCA3F9A",
            });
            var lenient = ProfileStore.Parse(store.GetProfilePath("screen-9"), "screen-9", lenientJson);
            Assert.Equal(ProfileLoadStatus.Loaded, lenient.Status);
            Assert.Equal("http://localhost:5000", lenient.Profile!.ServerBaseUrl);
            Assert.Equal("2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a", lenient.Profile.TerminalId);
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
