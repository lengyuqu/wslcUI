using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class EventRefreshCoordinatorTests
{
    [Theory]
    [InlineData("container", (int)EventRefreshTargets.Containers)]
    [InlineData(" IMAGE ", (int)EventRefreshTargets.Images)]
    [InlineData("network", (int)(EventRefreshTargets.Networks | EventRefreshTargets.Containers))]
    [InlineData("volume", (int)(EventRefreshTargets.Volumes | EventRefreshTargets.Containers))]
    [InlineData("engine", (int)EventRefreshTargets.All)]
    [InlineData(null, (int)EventRefreshTargets.All)]
    public void MapsEventCategories(string? category, int expected) =>
        Assert.Equal((EventRefreshTargets)expected, EventRefreshCoordinator.Classify(category));

    [Fact]
    public async Task BurstSchedulesOnceAndRefreshesOnlyAffectedTargets()
    {
        var schedules = 0;
        var refreshed = new List<EventRefreshTargets>();
        using var coordinator = new EventRefreshCoordinator(() => false, () => schedules++, target =>
        {
            refreshed.Add(target);
            return Task.CompletedTask;
        });

        for (var i = 0; i < 50; i++) coordinator.Enqueue("image");
        coordinator.Enqueue("container");
        Assert.Equal(1, schedules);
        await coordinator.TimerFiredAsync();
        Assert.Equal(new[] { EventRefreshTargets.Containers, EventRefreshTargets.Images }, refreshed);
        Assert.Equal(1, schedules);
    }

    [Fact]
    public async Task BusyRetainsEventsUntilNotifiedIdle()
    {
        var busy = true;
        var schedules = 0;
        var refreshed = new List<EventRefreshTargets>();
        using var coordinator = new EventRefreshCoordinator(() => busy, () => schedules++, target =>
        {
            refreshed.Add(target);
            return Task.CompletedTask;
        });

        coordinator.Enqueue("network");
        coordinator.Enqueue("volume");
        Assert.Equal(0, schedules);
        busy = false;
        coordinator.BusyChanged();
        Assert.Equal(1, schedules);
        await coordinator.TimerFiredAsync();
        Assert.Equal(new[] { EventRefreshTargets.Containers, EventRefreshTargets.Networks, EventRefreshTargets.Volumes }, refreshed);
    }

    [Fact]
    public async Task BusyAtTimerFireRetainsEventsWithoutPolling()
    {
        var busy = false;
        var schedules = 0;
        var refreshed = 0;
        using var coordinator = new EventRefreshCoordinator(() => busy, () => schedules++, _ =>
        {
            refreshed++;
            return Task.CompletedTask;
        });

        coordinator.Enqueue("image");
        busy = true;
        await coordinator.TimerFiredAsync();
        Assert.Equal(0, refreshed);
        Assert.Equal(1, schedules);
        busy = false;
        coordinator.BusyChanged();
        Assert.Equal(2, schedules);
        await coordinator.TimerFiredAsync();
        Assert.Equal(1, refreshed);
    }

    [Fact]
    public async Task NewEventsWhileRefreshingAreRetainedAndNeverRunConcurrently()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshed = new List<EventRefreshTargets>();
        var schedules = 0;
        using var coordinator = new EventRefreshCoordinator(() => false, () => schedules++, target =>
        {
            refreshed.Add(target);
            return refreshed.Count == 1 ? first.Task : Task.CompletedTask;
        });

        coordinator.Enqueue("container");
        var running = coordinator.TimerFiredAsync();
        coordinator.Enqueue("container");
        coordinator.Enqueue("image");
        Assert.Equal(1, schedules);
        Assert.Single(refreshed);
        first.SetResult();
        await running;
        Assert.Equal(2, schedules);
        await coordinator.TimerFiredAsync();
        Assert.Equal(new[] { EventRefreshTargets.Containers, EventRefreshTargets.Containers, EventRefreshTargets.Images }, refreshed);
    }

    [Fact]
    public async Task BecomesBusyMidBatchAndPreservesRemainingTargets()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = false;
        var schedules = 0;
        var refreshed = new List<EventRefreshTargets>();
        using var coordinator = new EventRefreshCoordinator(() => busy, () => schedules++, target =>
        {
            refreshed.Add(target);
            return refreshed.Count == 1 ? first.Task : Task.CompletedTask;
        });

        coordinator.Enqueue("network");
        var running = coordinator.TimerFiredAsync();
        busy = true;
        first.SetResult();
        await running;
        Assert.Equal(new[] { EventRefreshTargets.Containers }, refreshed);
        Assert.Equal(1, schedules);
        busy = false;
        coordinator.BusyChanged();
        await coordinator.TimerFiredAsync();
        Assert.Equal(new[] { EventRefreshTargets.Containers, EventRefreshTargets.Networks }, refreshed);
    }

    [Fact]
    public async Task FailuresAreRetriedOnlyUpToLimitAndOtherTargetsContinue()
    {
        var schedules = 0;
        var containerAttempts = 0;
        var networkAttempts = 0;
        var exhausted = new List<EventRefreshTargets>();
        using var coordinator = new EventRefreshCoordinator(() => false, () => schedules++, target =>
        {
            if (target == EventRefreshTargets.Containers)
            {
                containerAttempts++;
                return Task.FromException(new InvalidOperationException("failed"));
            }
            networkAttempts++;
            return Task.CompletedTask;
        }, (target, _) => exhausted.Add(target));

        coordinator.Enqueue("network");
        for (var i = 0; i <= EventRefreshCoordinator.MaxRetries; i++)
            await coordinator.TimerFiredAsync();
        Assert.Equal(3, containerAttempts);
        Assert.Equal(1, networkAttempts);
        Assert.Equal(3, schedules);
        Assert.Equal(new[] { EventRefreshTargets.Containers }, exhausted);
        await coordinator.TimerFiredAsync();
        Assert.Equal(3, containerAttempts);
    }

    [Fact]
    public async Task NewEventDuringLastFailedAttemptGetsFreshRetryBudget()
    {
        var lastAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var exhausted = 0;
        using var coordinator = new EventRefreshCoordinator(() => false, () => { }, _ =>
        {
            attempts++;
            return attempts switch
            {
                1 or 2 => Task.FromException(new InvalidOperationException("failed")),
                3 => lastAttempt.Task,
                _ => Task.CompletedTask,
            };
        }, (_, _) => exhausted++);

        coordinator.Enqueue("image");
        await coordinator.TimerFiredAsync();
        await coordinator.TimerFiredAsync();
        var running = coordinator.TimerFiredAsync();
        coordinator.Enqueue("image");
        lastAttempt.SetException(new InvalidOperationException("failed"));
        await running;
        await coordinator.TimerFiredAsync();
        Assert.Equal(4, attempts);
        Assert.Equal(0, exhausted);
    }

    [Fact]
    public async Task DisposeDiscardsPendingWorkAndDoesNotRetryInFlightFailure()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var schedules = 0;
        var attempts = 0;
        using var coordinator = new EventRefreshCoordinator(() => false, () => schedules++, _ =>
        {
            attempts++;
            return first.Task;
        });
        coordinator.Enqueue("network");
        var running = coordinator.TimerFiredAsync();
        coordinator.Dispose();
        first.SetException(new OperationCanceledException());
        await running;
        coordinator.Enqueue("image");
        coordinator.BusyChanged();
        await coordinator.TimerFiredAsync();
        Assert.Equal(1, schedules);
        Assert.Equal(1, attempts);
    }
}
