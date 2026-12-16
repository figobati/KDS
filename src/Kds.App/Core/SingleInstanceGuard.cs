namespace Kds.App.Core;

/// <summary>
/// 单实例互斥 + 唤起事件（设计 §3.3）：
/// 互斥量已存在 → 触发 <c>&lt;mutexName&gt;.Activate</c> 事件（已有实例置前/恢复焦点）→ 退出码 0。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activateEvent;
    private RegisteredWaitHandle? _registration;
    private bool _disposed;

    public SingleInstanceGuard(string mutexName, string activateEventName)
    {
        _mutex = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
        IsPrimary = createdNew;
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, activateEventName);
    }

    /// <summary>是否为首个实例（持有互斥量）。</summary>
    public bool IsPrimary { get; }

    /// <summary>主实例监听唤起事件；回调在线程池线程触发，调用方自行切回 UI 线程。</summary>
    public void ListenForActivation(Action onActivate)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _registration ??= ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => onActivate(),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    /// <summary>第二实例唤起已有实例。</summary>
    public void SignalActivate()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _activateEvent.Set();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _registration?.Unregister(null);
        }
        catch
        {
            // 忽略注销失败
        }

        if (IsPrimary)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // 非本线程持有等异常忽略
            }
        }

        _activateEvent.Dispose();
        _mutex.Dispose();
    }
}
