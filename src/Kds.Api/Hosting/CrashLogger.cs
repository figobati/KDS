namespace Kds.Api.Hosting;

using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

/// <summary>
/// 启动期崩溃 / 未处理异常日志（独立于 <c>Kds:Logging:FileEnabled</c> 与 profile，同步直写）。
/// </summary>
/// <remarks>
/// 写文件失败退 Windows 事件日志（source=<c>KdsMaster</c>），再失败静默，绝不二次抛出（架构方案 §3.1.5 / §3.2）。
/// </remarks>
public static class CrashLogger
{
    /// <summary>崩溃日志类别（JSON 行 <c>cat</c> 字段固定值）。</summary>
    public const string Category = "crash";

    /// <summary>Windows 事件日志 source。</summary>
    public const string EventLogSource = "KdsMaster";

    private static volatile string? _crashDirectory;

    /// <summary>当前配置的 crash 目录（未配置时 <see langword="null"/>，写时回退 exe 目录）。</summary>
    public static string? CrashDirectory => _crashDirectory;

    /// <summary>配置 crash 目录（Service → <c>%ProgramData%\Kds\logs\crash</c>；Console → <c>&lt;exe&gt;\logs\crash</c>）。</summary>
    /// <param name="crashDirectory">crash 目录绝对路径。</param>
    public static void Configure(string? crashDirectory)
    {
        if (!string.IsNullOrWhiteSpace(crashDirectory))
        {
            _crashDirectory = crashDirectory;
        }
    }

    /// <summary>由日志根派生 crash 目录。</summary>
    /// <param name="logsRoot">日志根；空则回退 <c>&lt;exe&gt;\logs</c>。</param>
    public static string ResolveCrashDirectory(string? logsRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(logsRoot)
            ? Path.Combine(AppContext.BaseDirectory, "logs")
            : logsRoot;
        return Path.Combine(root, Category);
    }

    /// <summary>
    /// 进程级兜底：<see cref="AppDomain.UnhandledException"/> 与
    /// <see cref="TaskScheduler.UnobservedTaskException"/>（写完后 <c>SetObserved</c>）。
    /// </summary>
    public static void InstallGlobalHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var exception = args.ExceptionObject as Exception
                ?? new InvalidOperationException(
                    Convert.ToString(args.ExceptionObject, CultureInfo.InvariantCulture) ?? "unknown exception");
            Write("AppDomain.UnhandledException", exception);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Write("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    /// <summary>同步写 crash 日志到已配置目录（未配置回退 <c>&lt;exe&gt;\logs\crash</c>）。</summary>
    /// <param name="phase">阶段/来源标记。</param>
    /// <param name="exception">异常（可空）。</param>
    public static void Write(string phase, Exception? exception)
    {
        WriteTo(_crashDirectory ?? ResolveCrashDirectory(), phase, exception);
    }

    /// <summary>同步写 crash 日志到指定目录（测试/独立调用用）。</summary>
    /// <param name="crashDirectory">crash 目录；空则用默认。</param>
    /// <param name="phase">阶段/来源标记。</param>
    /// <param name="exception">异常（可空）。</param>
    public static void WriteTo(string? crashDirectory, string phase, Exception? exception)
    {
        var directory = string.IsNullOrWhiteSpace(crashDirectory) ? ResolveCrashDirectory() : crashDirectory;
        var now = DateTimeOffset.Now;
        var message = string.IsNullOrWhiteSpace(phase) ? "unhandled" : phase;
        var line = KdsLogFormatter.BuildLine(
            new KdsLogEntry(
                now,
                LogLevel.Critical,
                Category,
                message,
                Exception: KdsLogFormatter.FormatException(exception)),
            TimeZoneInfo.Local);

        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"kds-{Category}-{now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(line + "\n");
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
            return;
        }
        catch (Exception)
        {
            // 写文件失败退事件日志
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                var summary = $"{message}: {exception?.Message ?? string.Empty}";
                System.Diagnostics.EventLog.WriteEntry(
                    EventLogSource,
                    KdsLogFormatter.TruncateUtf8(summary, 2000),
                    System.Diagnostics.EventLogEntryType.Error);
            }
        }
        catch (Exception)
        {
            // 再失败静默
        }
    }
}
