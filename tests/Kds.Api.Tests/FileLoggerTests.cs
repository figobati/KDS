namespace Kds.Api.Tests;

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kds.Api.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// 阶段 8 卡 1 宿主层：文件日志/provider + 保留清理 + CrashLogger（架构方案 §3.2）。
/// </summary>
public sealed class FileLoggerTests
{
    /// <summary>单行 JSON：字段固定、无 BOM、<c>\n</c> 结尾、msg 已渲染、可选字段缺省省略。</summary>
    [Fact]
    public void FileLogger_WritesSingleLineJson_WithRequiredFields()
    {
        var directory = CreateTempDirectory();
        try
        {
            var options = new KdsFileLoggerOptions { LogsRoot = directory };
            using (var provider = new KdsFileLoggerProvider(options))
            {
                var logger = provider.CreateLogger("Kds.Api.Services.LineCommandService");
                logger.LogInformation("订单已划单");
            }

            // 目录预建：app/http/print/db/crash/archive
            foreach (var category in KdsLogDirectories.Categories)
            {
                Assert.True(Directory.Exists(Path.Combine(directory, category)), $"missing log dir {category}");
            }

            var files = Directory.GetFiles(Path.Combine(directory, "app"), "kds-app-*.log");
            Assert.Single(files);

            var bytes = File.ReadAllBytes(files[0]);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "must not write UTF-8 BOM");
            Assert.Equal((byte)'\n', bytes[^1]);

            var text = Encoding.UTF8.GetString(bytes).TrimEnd('\n');
            Assert.DoesNotContain('\n', text);
            Assert.DoesNotContain('\r', text);

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            Assert.Equal("Info", root.GetProperty("lvl").GetString());
            Assert.Equal("Kds.Api.Services.LineCommandService", root.GetProperty("cat").GetString());
            Assert.Equal("订单已划单", root.GetProperty("msg").GetString());

            var ts = root.GetProperty("ts").GetString();
            Assert.NotNull(ts);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}[+-]\d{2}:\d{2}$", ts!);
            Assert.True(DateTimeOffset.TryParse(ts, out _));

            Assert.False(root.TryGetProperty("traceId", out _));
            Assert.False(root.TryGetProperty("ex", out _));
            Assert.False(root.TryGetProperty("attrs", out _));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>跨本地日不重启进程：按每条日志时间戳决定写哪个日期文件。</summary>
    [Fact]
    public void FileLogger_RotatesByLocalDate()
    {
        var directory = CreateTempDirectory();
        try
        {
            var localNow = DateTimeOffset.Now;
            var day1 = new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day, 0, 0, 1, localNow.Offset).AddDays(-1);
            var day2 = day1.AddDays(1);

            var options = new KdsFileLoggerOptions { LogsRoot = directory };
            using (var provider = new KdsFileLoggerProvider(options))
            {
                provider.Enqueue(new KdsLogEntry(day1, LogLevel.Information, "Kds.Test", "day1"));
                provider.Enqueue(new KdsLogEntry(day2, LogLevel.Information, "Kds.Test", "day2"));
            }

            var appDirectory = Path.Combine(directory, "app");
            var day1File = Path.Combine(appDirectory, $"kds-app-{day1:yyyyMMdd}.log");
            var day2File = Path.Combine(appDirectory, $"kds-app-{day2:yyyyMMdd}.log");

            Assert.True(File.Exists(day1File), $"expected {day1File}");
            Assert.True(File.Exists(day2File), $"expected {day2File}");
            Assert.Contains("day1", File.ReadAllText(day1File));
            Assert.DoesNotContain("day2", File.ReadAllText(day1File));
            Assert.Contains("day2", File.ReadAllText(day2File));
            Assert.DoesNotContain("day1", File.ReadAllText(day2File));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>单文件超上限续号 <c>-1</c>、<c>-2</c>…，全部条目都在。</summary>
    [Fact]
    public void FileLogger_RollsBySizeSuffix()
    {
        var directory = CreateTempDirectory();
        try
        {
            var options = new KdsFileLoggerOptions
            {
                LogsRoot = directory,
                FileSizeLimitBytes = 260,
            };

            var timestamp = DateTimeOffset.Now;
            using (var provider = new KdsFileLoggerProvider(options))
            {
                for (var index = 0; index < 5; index++)
                {
                    provider.Enqueue(new KdsLogEntry(
                        timestamp,
                        LogLevel.Information,
                        "Kds.Test",
                        $"entry-{index}-" + new string('x', 80)));
                }
            }

            var files = Directory.GetFiles(Path.Combine(directory, "app"), "kds-app-*.log");
            Assert.True(files.Length >= 2, $"expected rolled files, got {files.Length}");
            Assert.Contains(files, file => Regex.IsMatch(Path.GetFileName(file), @"^kds-app-\d{8}\.log$"));
            Assert.Contains(files, file => Regex.IsMatch(Path.GetFileName(file), @"^kds-app-\d{8}-\d+\.log$"));

            var allText = string.Join("\n", files.Select(File.ReadAllText));
            for (var index = 0; index < 5; index++)
            {
                Assert.Contains($"entry-{index}-", allText);
            }
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>清理按文件名日期判定（不看 mtime）：超保留期删除、超压缩期归档、当天保留。</summary>
    [Fact]
    public void FileLogger_CleansByFilenameDate_NotMtime()
    {
        var directory = CreateTempDirectory();
        try
        {
            var appDirectory = Path.Combine(directory, "app");
            Directory.CreateDirectory(appDirectory);

            var now = DateTimeOffset.Now;
            var expiredDate = now.AddDays(-45);
            var compressDate = now.AddDays(-10);

            var expiredFile = Path.Combine(appDirectory, $"kds-app-{expiredDate:yyyyMMdd}.log");
            var compressFile = Path.Combine(appDirectory, $"kds-app-{compressDate:yyyyMMdd}.log");
            var todayFile = Path.Combine(appDirectory, $"kds-app-{now:yyyyMMdd}.log");

            File.WriteAllText(expiredFile, "expired\n");
            File.WriteAllText(compressFile, "compress-me\n");
            File.WriteAllText(todayFile, "today\n");

            // mtime 故意与文件名日期相反：过期文件 mtime=现在，今天文件 mtime=2000 年
            File.SetLastWriteTime(expiredFile, DateTime.Now);
            File.SetLastWriteTime(compressFile, DateTime.Now);
            File.SetLastWriteTime(todayFile, new DateTime(2000, 1, 1, 0, 0, 0));

            var options = new KdsFileLoggerOptions
            {
                LogsRoot = directory,
                RetentionDays = 30,
                CompressAfterDays = 7,
                CrashRetentionDays = 90,
                MaxTotalMb = 2048,
            };

            KdsLogMaintenance.RunOnce(options, now);

            Assert.False(File.Exists(expiredFile), "filename date older than RetentionDays must be deleted regardless of mtime");
            Assert.False(File.Exists(compressFile), "compressed original must be removed");
            Assert.True(File.Exists(todayFile), "today file must be kept regardless of mtime");

            var archiveZip = Path.Combine(directory, "archive", $"kds-app-{compressDate:yyyyMMdd}.zip");
            Assert.True(File.Exists(archiveZip), $"expected archive {archiveZip}");
            var expiredArchive = Path.Combine(directory, "archive", $"kds-app-{expiredDate:yyyyMMdd}.zip");
            Assert.False(File.Exists(expiredArchive), "archive older than RetentionDays must be deleted");
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>日志目录不可写：构造/记录/释放全程不得向调用方抛出。</summary>
    [Fact]
    public void FileLogger_NeverThrows_WhenDirectoryUnwritable()
    {
        var directory = CreateTempDirectory();
        try
        {
            var blockerFile = Path.Combine(directory, "blocker");
            File.WriteAllText(blockerFile, "not a directory");
            var logsRoot = Path.Combine(blockerFile, "logs");

            var options = new KdsFileLoggerOptions { LogsRoot = logsRoot };
            KdsFileLoggerProvider? provider = null;

            var exception = Record.Exception(() =>
            {
                provider = new KdsFileLoggerProvider(options);
                var logger = provider.CreateLogger("Kds.Test");
                logger.LogInformation("hello {Value}", 1);
                logger.LogError(new InvalidOperationException("boom"), "error path");
                provider.Enqueue(new KdsLogEntry(DateTimeOffset.Now, LogLevel.Error, "Kds.Test", "direct enqueue"));
            });

            Assert.Null(exception);
            Assert.NotNull(provider);
            Assert.Null(Record.Exception(() => provider!.Dispose()));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>脱敏：敏感键名（Password/DeviceKey/Token/Authorization/ConnectionString 等）值替换为 <c>***</c>。</summary>
    [Fact]
    public void FileLogger_RedactsSensitiveAttrs()
    {
        var directory = CreateTempDirectory();
        try
        {
            var options = new KdsFileLoggerOptions { LogsRoot = directory };
            using (var provider = new KdsFileLoggerProvider(options))
            {
                var logger = provider.CreateLogger("Kds.Api.Services.AuthService");
                logger.LogInformation(
                    "凭据 {Password} {DeviceKey} {ApiToken} {Authorization} {ConnectionString} {UserName}",
                    "p@ss",
                    "dk-123",
                    "tok-1",
                    "Bearer xyz",
                    "Server=.;Pwd=1",
                    "bob");
            }

            var file = Directory.GetFiles(Path.Combine(directory, "app"), "kds-app-*.log").Single();
            var text = File.ReadAllText(file);

            Assert.DoesNotContain("p@ss", text);
            Assert.DoesNotContain("dk-123", text);
            Assert.DoesNotContain("tok-1", text);
            Assert.DoesNotContain("Bearer xyz", text);
            Assert.DoesNotContain("Pwd=1", text);

            using var document = JsonDocument.Parse(text.Trim());
            var attrs = document.RootElement.GetProperty("attrs");
            Assert.Equal("***", attrs.GetProperty("Password").GetString());
            Assert.Equal("***", attrs.GetProperty("DeviceKey").GetString());
            Assert.Equal("***", attrs.GetProperty("ApiToken").GetString());
            Assert.Equal("***", attrs.GetProperty("Authorization").GetString());
            Assert.Equal("***", attrs.GetProperty("ConnectionString").GetString());
            Assert.Equal("bob", attrs.GetProperty("UserName").GetString());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>CrashLogger 同步写 crash 类别（独立于 FileEnabled）：<c>crash\kds-crash-yyyyMMdd.log</c> + cat=crash。</summary>
    [Fact]
    public void CrashLogger_WritesToCrashCategory()
    {
        var directory = CreateTempDirectory();
        try
        {
            var crashDirectory = Path.Combine(directory, "logs", "crash");

            CrashLogger.WriteTo(crashDirectory, "Startup", new InvalidOperationException("boom-crash"));

            var files = Directory.GetFiles(crashDirectory, "kds-crash-*.log");
            Assert.Single(files);
            Assert.Equal($"kds-crash-{DateTime.Now:yyyyMMdd}.log", Path.GetFileName(files[0]));

            var bytes = File.ReadAllBytes(files[0]);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);

            var text = Encoding.UTF8.GetString(bytes).TrimEnd('\n');
            Assert.DoesNotContain('\n', text);

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            Assert.Equal("crash", root.GetProperty("cat").GetString());
            Assert.Equal("Critical", root.GetProperty("lvl").GetString());
            Assert.Equal("Startup", root.GetProperty("msg").GetString());
            Assert.Contains("boom-crash", root.GetProperty("ex").GetString());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
