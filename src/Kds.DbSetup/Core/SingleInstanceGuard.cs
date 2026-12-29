namespace Kds.DbSetup.Core;

using System.IO;
using Kds.Infrastructure.Setup;

/// <summary>向导用到的路径（设计 §10.1 / D17：DbSetup 写 Service profile 的 <c>%ProgramData%\Kds\connection.json</c>）。</summary>
public static class WizardPaths
{
    /// <summary>数据根目录名（<c>%ProgramData%\Kds</c>）。</summary>
    public const string DataFolderName = "Kds";

    /// <summary>Service profile 数据根：<c>%ProgramData%\Kds</c>（与 <c>KdsRuntimeProfile</c> 的 Service 口径一致）。</summary>
    public static string DefaultDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), DataFolderName);

    /// <summary><c>connection.json</c> 路径 = <c>&lt;DataRoot&gt;\connection.json</c>（无 <c>Kds:ConnectionFile</c> 覆盖时的默认）。</summary>
    /// <param name="dataRoot">数据根。</param>
    public static string ResolveConnectionFilePath(string dataRoot) =>
        Path.GetFullPath(Path.Combine(dataRoot, ConnectionFileStore.FileName));
}

/// <summary>
/// 单实例互斥（设计 §11.8 / B111）：<c>Global\Kds.DbSetup</c> 已存在 → 第二个实例提示「已有实例在运行」并退出。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    /// <summary>互斥量名（设计原文）。</summary>
    public const string MutexName = @"Global\Kds.DbSetup";

    /// <summary>第二个实例的提示文案。</summary>
    public const string DuplicateMessageText = "Kds.DbSetup 已在运行（同一台机器只允许一个数据库设置向导），请切换到已打开的窗口。";

    private Mutex? _mutex;
    private bool _disposed;

    /// <summary>用默认互斥量名 <see cref="MutexName"/> 抢占单实例。</summary>
    public SingleInstanceGuard()
        : this(MutexName)
    {
    }

    /// <summary>按给定互斥量名抢占单实例（测试用 Local\ 名字，避免污染 Global\ 命名空间）。</summary>
    /// <param name="mutexName">互斥量名。</param>
    public SingleInstanceGuard(string mutexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mutexName);
        try
        {
            _mutex = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
            IsPrimary = createdNew;
        }
        catch (UnauthorizedAccessException)
        {
            // Global\ 命名空间需要 SeCreateGlobalPrivilege（非提权会话 / UAC 被拒时没有）→ 退回 Local\ 同名互斥量
            var fallback = mutexName.StartsWith(@"Global\", StringComparison.OrdinalIgnoreCase)
                ? @"Local\" + mutexName[@"Global\".Length..]
                : mutexName;
            _mutex = new Mutex(initiallyOwned: true, fallback, out var createdNew);
            IsPrimary = createdNew;
        }

        DuplicateMessage = IsPrimary ? null : DuplicateMessageText;
    }

    /// <summary>是否为首个实例（持有互斥量）。</summary>
    public bool IsPrimary { get; private set; }

    /// <summary>第二个实例的提示文案（首实例为 <see langword="null"/>）。</summary>
    public string? DuplicateMessage { get; }

    /// <summary>释放互斥量（幂等）。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var mutex = _mutex;
        _mutex = null;
        if (mutex is null)
        {
            return;
        }

        if (IsPrimary)
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 非持有线程释放等异常忽略
            }
        }

        IsPrimary = false;
        mutex.Dispose();
    }
}
