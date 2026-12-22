using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class EventStreamRetryCoordinatorTests
{
    private sealed class ManualTimer : IDisposable
    {
        private readonly Action _callback;
        public TimeSpan Delay { get; }
        public bool Disposed { get; private set; }
        public ManualTimer(TimeSpan delay, Action callback) => (Delay, _callback) = (delay, callback);
        public void Dispose() => Disposed = true;
        // 模拟定时器已排队后又被取消：即使回调仍被投递，也不能复活旧监听。
        public void Deliver() => _callback();
    }

    private sealed class Harness : IDisposable
    {
        public readonly List<long> Attempts = new();
        public readonly List<ManualTimer> Timers = new();
        public readonly List<EventStreamRetryStatus> Statuses = new();
        public readonly EventStreamRetryCoordinator Retry;
        public int Stops;

        public Harness()
        {
            Retry = new EventStreamRetryCoordinator(Attempts.Add, () => Stops++, Schedule, Statuses.Add);
        }

        private IDisposable Schedule(TimeSpan delay, Action callback)
        {
            var timer = new ManualTimer(delay, callback);
            Timers.Add(timer);
            return timer;
        }

        public void Dispose() => Retry.Dispose();
    }

    [Fact]
    public void RepeatedExitsConsumeOneBoundedBudgetUntilManualRestart()
    {
        using var h = new Harness();
        h.Retry.Start();
        for (var i = 0; i <= EventStreamRetryCoordinator.MaxRetries; i++)
        {
            Assert.Equal(i + 1, h.Attempts.Count);
            var attempt = h.Attempts[i];
            h.Retry.Start(); // 已开始的会话不能重置预算
            h.Retry.Started(attempt);
            h.Retry.Failed(attempt, "exit 23");
            h.Retry.Failed(attempt, "duplicate exit");
            if (i == EventStreamRetryCoordinator.MaxRetries) break;
            Assert.Equal(EventStreamRetryState.Waiting, h.Statuses[^1].State);
            Assert.Equal(i + 1, h.Statuses[^1].Retry);
            Assert.Equal(TimeSpan.FromSeconds(1 << i), h.Timers[i].Delay);
            h.Retry.Start(); // 等待期间再次 Start 也不能跳过定时器或重置预算
            Assert.Equal(i + 1, h.Attempts.Count);
            h.Timers[i].Deliver();
        }

        Assert.Equal(EventStreamRetryCoordinator.MaxRetries, h.Timers.Count);
        Assert.False(h.Retry.IsRequested);
        Assert.Equal(EventStreamRetryState.Exhausted, h.Statuses[^1].State);
        h.Retry.Start();
        Assert.True(h.Retry.IsRequested);
        Assert.Equal(EventStreamRetryCoordinator.MaxRetries + 2, h.Attempts.Count);
        Assert.Equal(0, h.Statuses[^1].Retry);
    }

    [Fact]
    public void ManualStopInvalidatesQueuedTimerAndAllOldResults()
    {
        using var h = new Harness();
        h.Retry.Start();
        var first = h.Attempts[0];
        h.Retry.Started(first);
        h.Retry.Failed(first, "exit");
        var timer = Assert.Single(h.Timers);
        h.Retry.Stop();
        Assert.True(timer.Disposed);
        Assert.False(h.Retry.IsRequested);
        Assert.Equal(EventStreamRetryState.Stopped, h.Statuses[^1].State);
        var statusCount = h.Statuses.Count;

        timer.Deliver();
        h.Retry.Started(first);
        h.Retry.Failed(first, "late exit");
        Assert.Single(h.Attempts);
        Assert.Equal(statusCount, h.Statuses.Count);
    }

    [Fact]
    public void OldExitCannotAffectRetryOrNewManualSession()
    {
        using var h = new Harness();
        h.Retry.Start();
        var first = h.Attempts[^1];
        h.Retry.Started(first);
        h.Retry.Failed(first, "exit");
        h.Timers[0].Deliver();
        var second = h.Attempts[^1];
        h.Retry.Started(second);
        var statusCount = h.Statuses.Count;
        var stopCount = h.Stops;
        h.Retry.Failed(first, "stale exit");
        Assert.Equal(statusCount, h.Statuses.Count);
        Assert.Equal(stopCount, h.Stops);
        Assert.Single(h.Timers);

        h.Retry.Stop();
        h.Retry.Start();
        var third = h.Attempts[^1];
        h.Retry.Started(third);
        statusCount = h.Statuses.Count;
        stopCount = h.Stops;
        h.Retry.Failed(second, "late exit from old session");
        h.Retry.Started(second);
        Assert.Equal(statusCount, h.Statuses.Count);
        Assert.Equal(stopCount, h.Stops);
        Assert.True(h.Retry.IsRequested);
        Assert.Equal(EventStreamRetryState.Listening, h.Statuses[^1].State);
    }

    [Fact]
    public void StopWhileStartIsPendingDiscardsCompletion()
    {
        using var h = new Harness();
        h.Retry.Start();
        var attempt = Assert.Single(h.Attempts);
        h.Retry.Stop();
        var statusCount = h.Statuses.Count;
        h.Retry.Started(attempt);
        h.Retry.Failed(attempt, "late start failure");
        Assert.Equal(statusCount, h.Statuses.Count);
        Assert.Empty(h.Timers);
        Assert.False(h.Retry.IsRequested);
    }

    [Fact]
    public void StartFailuresAlsoUseFiniteBudget()
    {
        using var h = new Harness();
        h.Retry.Start();
        for (var i = 0; i <= EventStreamRetryCoordinator.MaxRetries; i++)
        {
            h.Retry.Failed(h.Attempts[i], "cannot start");
            if (i < EventStreamRetryCoordinator.MaxRetries) h.Timers[i].Deliver();
        }
        Assert.Equal(EventStreamRetryCoordinator.MaxRetries + 1, h.Attempts.Count);
        Assert.Equal(EventStreamRetryState.Exhausted, h.Statuses[^1].State);
        Assert.Equal("cannot start", h.Statuses[^1].Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReentrantStopDuringNotificationCannotLaunch(bool stopWhileWaiting)
    {
        var stopAt = stopWhileWaiting ? EventStreamRetryState.Waiting : EventStreamRetryState.Starting;
        var attempts = new List<long>();
        var timers = new List<ManualTimer>();
        EventStreamRetryCoordinator? retry = null;
        retry = new EventStreamRetryCoordinator(attempts.Add, () => { }, (delay, callback) =>
        {
            var timer = new ManualTimer(delay, callback);
            timers.Add(timer);
            return timer;
        }, status => { if (status.State == stopAt) retry!.Stop(); });
        using (retry)
        {
            retry.Start();
            if (stopAt == EventStreamRetryState.Waiting)
            {
                retry.Started(Assert.Single(attempts));
                retry.Failed(attempts[0], "exit");
                Assert.True(Assert.Single(timers).Disposed);
                timers[0].Deliver();
                Assert.Single(attempts);
            }
            else Assert.Empty(attempts);
            Assert.False(retry.IsRequested);
        }
    }

    [Fact]
    public void SchedulerFailureStopsInsteadOfLeavingPhantomRetry()
    {
        var statuses = new List<EventStreamRetryStatus>();
        var attempts = new List<long>();
        using var retry = new EventStreamRetryCoordinator(attempts.Add, () => { },
            (_, _) => throw new InvalidOperationException("queue unavailable"), statuses.Add);
        retry.Start();
        retry.Failed(Assert.Single(attempts), "exit");
        Assert.False(retry.IsRequested);
        Assert.Equal(EventStreamRetryState.Exhausted, statuses[^1].State);
        Assert.Contains("queue unavailable", statuses[^1].Reason ?? "");
    }

    [Fact]
    public void ReentrantStopDuringFailureCleanupCannotScheduleRetry()
    {
        var attempts = new List<long>();
        var timers = new List<ManualTimer>();
        var stopping = false;
        EventStreamRetryCoordinator? retry = null;
        retry = new EventStreamRetryCoordinator(attempts.Add, () =>
        {
            if (!stopping) { stopping = true; retry!.Stop(); }
        }, (delay, callback) =>
        {
            var timer = new ManualTimer(delay, callback);
            timers.Add(timer);
            return timer;
        }, _ => { });
        using (retry)
        {
            retry.Start();
            retry.Failed(Assert.Single(attempts), "exit");
            Assert.False(retry.IsRequested);
            Assert.Empty(timers);
        }
    }

    [Fact]
    public void ReentrantStopWhileSchedulingDisposesReturnedTimer()
    {
        var attempts = new List<long>();
        ManualTimer? timer = null;
        EventStreamRetryCoordinator? retry = null;
        retry = new EventStreamRetryCoordinator(attempts.Add, () => { }, (delay, callback) =>
        {
            timer = new ManualTimer(delay, callback);
            retry!.Stop();
            return timer;
        }, _ => { });
        using (retry)
        {
            retry.Start();
            retry.Failed(Assert.Single(attempts), "exit");
            Assert.False(retry.IsRequested);
            Assert.NotNull(timer);
            Assert.True(timer.Disposed);
            timer.Deliver();
            Assert.Single(attempts);
        }
    }
}
