using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.UI.Dispatching;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>日志 ViewModel 到 UI 线程的投递与批量刷新调度抽象（测试可替换为手动调度）。</summary>
internal interface ILogUiScheduler : IDisposable
{
    void Post(Action action);
    void RequestFlush(Action flush);
}

internal static class LogUiSchedulerFactory
{
    public static ILogUiScheduler CreateDefault()
    {
        // 生产环境的 UI 线程在 Program.Main 安装了 DispatcherQueueSynchronizationContext。
        // 单测/无 UI 环境不创建 WinUI DispatcherQueueTimer，回退到立即调度。
        if (SynchronizationContext.Current is DispatcherQueueSynchronizationContext)
        {
            var queue = DispatcherQueue.GetForCurrentThread();
            if (queue is not null) return new DispatcherLogUiScheduler(queue);
        }
        return new ImmediateLogUiScheduler();
    }
}

internal sealed class ImmediateLogUiScheduler : ILogUiScheduler
{
    public void Post(Action action) => action();
    public void RequestFlush(Action flush) => flush();
    public void Dispose() { }
}

/// <summary>
/// UI 线程调度：普通状态更新直接 TryEnqueue；日志追加通过一次性 Timer 合并，
/// 最多每 <see cref="ContainerLogLimits.FlushIntervalMilliseconds"/> 毫秒投递一次批量刷新。
/// </summary>
internal sealed class DispatcherLogUiScheduler : ILogUiScheduler
{
    private readonly DispatcherQueue _queue;
    private readonly Timer _timer;
    private readonly object _gate = new();
    private Action? _flush;
    private bool _scheduled;
    private bool _disposed;

    public DispatcherLogUiScheduler(DispatcherQueue queue)
    {
        _queue = queue;
        _timer = new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Post(Action action)
    {
        if (action is null) return;
        lock (_gate) { if (_disposed) return; }
        if (!_queue.TryEnqueue(() =>
            {
                try { action(); }
                catch (Exception ex) { Debug.WriteLine($"[wslcUI] 日志 UI 调度失败: {ex.GetType().Name}"); }
            }))
        {
            Debug.WriteLine("[wslcUI] 日志 UI 队列已关闭，丢弃一次状态更新");
        }
    }

    public void RequestFlush(Action flush)
    {
        if (flush is null) return;
        lock (_gate)
        {
            if (_disposed) return;
            _flush = flush;
            if (_scheduled) return;
            _scheduled = true;
            try { _timer.Change(ContainerLogLimits.FlushIntervalMilliseconds, Timeout.Infinite); }
            catch (ObjectDisposedException) { _scheduled = false; }
        }
    }

    private void OnTimer(object? state)
    {
        Action? flush;
        lock (_gate)
        {
            if (_disposed) return;
            _scheduled = false;
            flush = _flush;
            _flush = null;
        }
        if (flush is not null) Post(flush);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _flush = null;
        }
        _timer.Dispose();
    }
}
