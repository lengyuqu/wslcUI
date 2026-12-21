using System;

namespace wslcUI.Services;

internal enum EventStreamRetryState { Stopped, Starting, Listening, Waiting, Exhausted }

internal readonly record struct EventStreamRetryStatus(
    EventStreamRetryState State, int Retry, int MaxRetries, string? Reason, long Version);

/// <summary>
/// 串行调度一个监听意图的启动及有限重试；所有方法及定时器回调须在同一线程执行。
/// 成功重连不会重置预算，避免反复瞬时退出导致无限重启；只有用户重新开始才重置。
/// start 只发起启动，完成后须以同一代次调用 Started 或 Failed。
/// scheduler 必须异步调用回调（不可在 Schedule 内同步触发）。
/// </summary>
internal sealed class EventStreamRetryCoordinator : IDisposable
{
    public const int MaxRetries = 3;
    private readonly Action<long> _start;
    private readonly Action _stop;
    private readonly Func<TimeSpan, Action, IDisposable> _schedule;
    private readonly Action<EventStreamRetryStatus> _notify;
    private IDisposable? _timer;
    private long _sequence;
    private long _statusVersion;
    private long _attempt;
    private int _retries;
    private bool _disposed;
    private EventStreamRetryState _state = EventStreamRetryState.Stopped;

    public EventStreamRetryCoordinator(Action<long> start, Action stop,
        Func<TimeSpan, Action, IDisposable> schedule, Action<EventStreamRetryStatus> notify)
    {
        _start = start;
        _stop = stop;
        _schedule = schedule;
        _notify = notify;
    }

    public bool IsRequested { get; private set; }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsRequested) return;
        IsRequested = true;
        _retries = 0;
        BeginAttempt();
    }

    private void BeginAttempt()
    {
        if (!IsRequested || _disposed) return;
        var attempt = ++_sequence;
        _attempt = attempt;
        _state = EventStreamRetryState.Starting;
        Publish(null);
        // 状态订阅方可能在通知中同步停止监听。
        if (IsCurrent(attempt, EventStreamRetryState.Starting)) _start(attempt);
    }

    public void Started(long attempt)
    {
        if (!IsCurrent(attempt, EventStreamRetryState.Starting)) return;
        _state = EventStreamRetryState.Listening;
        Publish(null);
    }

    public void Failed(long attempt, string reason)
    {
        if (!IsRequested || _disposed || attempt != _attempt ||
            (_state != EventStreamRetryState.Starting && _state != EventStreamRetryState.Listening)) return;

        // 清理前先使这一代失效，即使退出通知被重复投递也不能重复安排重试。
        _attempt = ++_sequence;
        var ticket = _attempt;
        _stop();
        if (!IsRequested || _disposed || _attempt != ticket) return;
        if (_retries >= MaxRetries)
        {
            IsRequested = false;
            _state = EventStreamRetryState.Exhausted;
            Publish(reason);
            return;
        }

        _retries++;
        _state = EventStreamRetryState.Waiting;
        var delay = TimeSpan.FromSeconds(1 << (_retries - 1));
        IDisposable timer;
        try
        {
            timer = _schedule(delay, () => Retry(ticket));
        }
        catch (Exception ex)
        {
            if (!IsCurrent(ticket, EventStreamRetryState.Waiting)) return;
            IsRequested = false;
            _state = EventStreamRetryState.Exhausted;
            Publish($"{reason}；无法调度重试：{ex.Message}");
            return;
        }
        if (!IsCurrent(ticket, EventStreamRetryState.Waiting))
        {
            timer.Dispose();
            return;
        }
        _timer = timer;
        Publish(reason);
    }

    private void Retry(long ticket)
    {
        if (!IsCurrent(ticket, EventStreamRetryState.Waiting)) return;
        var timer = _timer;
        _timer = null;
        timer?.Dispose();
        if (!IsCurrent(ticket, EventStreamRetryState.Waiting)) return;
        BeginAttempt();
    }

    public void Stop()
    {
        if (_disposed) return;
        StopCore();
    }

    private void StopCore()
    {
        var hadIntent = IsRequested;
        IsRequested = false;
        _attempt = ++_sequence;
        var ticket = _attempt;
        var timer = _timer;
        _timer = null;
        _state = EventStreamRetryState.Stopped;
        timer?.Dispose();
        if (IsRequested || _attempt != ticket) return;
        _stop();
        if (hadIntent && !IsRequested && _attempt == ticket) Publish(null);
    }

    private bool IsCurrent(long attempt, EventStreamRetryState state) =>
        !_disposed && IsRequested && _attempt == attempt && _state == state;

    public bool IsCurrentStatus(EventStreamRetryStatus status) => status.Version == _statusVersion;

    private void Publish(string? reason) =>
        _notify(new EventStreamRetryStatus(_state, _retries, MaxRetries, reason, ++_statusVersion));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopCore();
    }
}
