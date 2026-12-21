using System;
using System.Threading.Tasks;

namespace wslcUI.Services;

[Flags]
internal enum EventRefreshTargets
{
    None = 0,
    Containers = 1,
    Images = 2,
    Networks = 4,
    Volumes = 8,
    All = Containers | Images | Networks | Volumes,
}

/// <summary>
/// 合并来自事件流的列表刷新。所有方法及委托都在同一个 UI 线程调用；计时器本身由外壳持有。
/// 忙碌时保留待处理类型；刷新中收到的新事件也保留到下一轮。
/// </summary>
internal sealed class EventRefreshCoordinator : IDisposable
{
    private static readonly EventRefreshTargets[] Targets =
        [EventRefreshTargets.Containers, EventRefreshTargets.Images,
         EventRefreshTargets.Networks, EventRefreshTargets.Volumes];

    // 每个事件批次最多重试两次，避免引擎不可用时无限启动 CLI 进程。
    internal const int MaxRetries = 2;

    private readonly Func<bool> _isBusy;
    private readonly Action _schedule;
    private readonly Func<EventRefreshTargets, Task> _refresh;
    private readonly Action<EventRefreshTargets, Exception>? _onExhausted;
    private readonly int[] _attempts = new int[Targets.Length];
    private readonly long[] _versions = new long[Targets.Length];
    private EventRefreshTargets _pending;
    private bool _scheduled;
    private bool _running;
    private bool _disposed;

    internal EventRefreshCoordinator(Func<bool> isBusy, Action schedule,
        Func<EventRefreshTargets, Task> refresh,
        Action<EventRefreshTargets, Exception>? onExhausted = null)
    {
        _isBusy = isBusy;
        _schedule = schedule;
        _refresh = refresh;
        _onExhausted = onExhausted;
    }

    internal static EventRefreshTargets Classify(string? category) => category?.Trim().ToLowerInvariant() switch
    {
        "container" => EventRefreshTargets.Containers,
        "image" => EventRefreshTargets.Images,
        // 网络连接影响容器列表；挂载变化也可能影响容器视图。
        "network" => EventRefreshTargets.Networks | EventRefreshTargets.Containers,
        "volume" => EventRefreshTargets.Volumes | EventRefreshTargets.Containers,
        // 引擎/未来的新类别无法确定受影响的资源，宁可完整刷新一次。
        _ => EventRefreshTargets.All,
    };

    internal void Enqueue(string? category) => Enqueue(Classify(category));

    internal void Enqueue(EventRefreshTargets targets)
    {
        if (_disposed || targets == EventRefreshTargets.None) return;
        _pending |= targets;
        for (var i = 0; i < Targets.Length; i++)
        {
            if ((targets & Targets[i]) == 0) continue;
            _versions[i]++;
            _attempts[i] = 0;
        }
        ScheduleIfReady();
    }

    /// <summary>外壳在 IsBusy 变化后调用，不靠轮询等待用户操作结束。</summary>
    internal void BusyChanged() => ScheduleIfReady();

    /// <summary>由一次性去抖计时器调用；同一时刻最多运行一轮。</summary>
    internal async Task TimerFiredAsync()
    {
        _scheduled = false;
        if (_disposed || _running || _isBusy() || _pending == EventRefreshTargets.None) return;

        var batch = _pending;
        _pending = EventRefreshTargets.None;
        _running = true;
        try
        {
            for (var i = 0; i < Targets.Length; i++)
            {
                var target = Targets[i];
                if ((batch & target) == 0) continue;
                if (_disposed) return;
                if (_isBusy())
                {
                    // 把当前项和本轮还未尝试的项放回队列。
                    _pending |= batch;
                    return;
                }

                batch &= ~target;
                var version = _versions[i];
                try
                {
                    await _refresh(target);
                    if (!_disposed && version == _versions[i]) _attempts[i] = 0;
                }
                catch (Exception ex)
                {
                    if (_disposed) return;
                    // 如果等待期间又来了同类新事件，它已单独排队并重置预算。
                    if (version != _versions[i]) continue;
                    if (++_attempts[i] <= MaxRetries) _pending |= target;
                    else _onExhausted?.Invoke(target, ex);
                }
            }
        }
        finally
        {
            _running = false;
            ScheduleIfReady();
        }
    }

    private void ScheduleIfReady()
    {
        if (_disposed || _scheduled || _running || _isBusy() || _pending == EventRefreshTargets.None) return;
        _scheduled = true;
        _schedule();
    }

    public void Dispose()
    {
        _disposed = true;
        _pending = EventRefreshTargets.None;
        _scheduled = false;
    }
}
