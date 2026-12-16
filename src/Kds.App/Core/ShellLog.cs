using System.Globalization;
using System.IO;
using System.Text;

namespace Kds.App.Core;

/// <summary>
/// 壳自身日志：<c>%LOCALAPPDATA%\Kds\App\logs\kds-shell-yyyyMMdd.log</c>，保留 7 天。
/// 任何写入失败都不向外抛出（日志绝不拖垮壳进程）。
/// </summary>
public static class ShellLog
{
    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>壳日志目录。</summary>
    public static string LogsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kds", "App", "logs");

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message) => Write("WARN", message, null);

    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        try
        {
            var now = DateTimeOffset.Now;
            var line = $"{now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture)} [{level}] {message}";
            if (exception is not null)
            {
                line += $" | {exception.GetType().Name}: {exception.Message}";
            }

            var directory = LogsDirectory;
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"kds-shell-{now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");
            lock (Gate)
            {
                File.AppendAllText(path, line + Environment.NewLine, Utf8NoBom);
            }
        }
        catch
        {
            // 壳日志写入失败一律吞掉：不因日志影响作业屏运行
        }
    }

    /// <summary>按文件名日期清理超过 <paramref name="retentionDays"/> 天的壳日志。</summary>
    public static void Cleanup(int retentionDays = 7, DateTime? now = null)
    {
        try
        {
            CleanupDirectory(LogsDirectory, (now ?? DateTime.Now).Date, retentionDays);
        }
        catch
        {
            // 清理失败不影响启动
        }
    }

    /// <summary>清理指定目录中的 <c>kds-shell-yyyyMMdd.log</c>（可单测）。</summary>
    public static int CleanupDirectory(string directory, DateTime today, int retentionDays = 7)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "kds-shell-*.log"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!name.StartsWith("kds-shell-", StringComparison.Ordinal))
            {
                continue;
            }

            var datePart = name["kds-shell-".Length..];
            if (!DateTime.TryParseExact(datePart, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate))
            {
                continue;
            }

            if ((today.Date - fileDate.Date).TotalDays > retentionDays)
            {
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch
                {
                    // 单个文件删除失败忽略
                }
            }
        }

        return removed;
    }
}
