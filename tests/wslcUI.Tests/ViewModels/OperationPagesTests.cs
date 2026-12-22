using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

// DispatchProxy 必须能由运行时生成的程序集继承，因此这个夹具为 public 且非 sealed。
public class OperationPagesClientProxy : DispatchProxy
{
    public List<string> Calls { get; } = new();
    public Func<string, CancellationToken, Task>? CreateHandler { get; set; }
    public Func<string, CancellationToken, Task>? Remove { get; set; }
    public Func<string, CancellationToken, Task<string>>? Prune { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!.Name;
        var arguments = args!;
        Calls.Add(method);
        return method switch
        {
            nameof(IWslcClient.CreateNetworkAsync) => CreateHandler?.Invoke((string)arguments[0]!, (CancellationToken)arguments[2]!) ?? Task.CompletedTask,
            nameof(IWslcClient.RemoveNetworkAsync) => Remove?.Invoke((string)arguments[0]!, (CancellationToken)arguments[1]!) ?? Task.CompletedTask,
            nameof(IWslcClient.PruneContainersAsync) or nameof(IWslcClient.PruneNetworksAsync) or nameof(IWslcClient.PruneVolumesAsync)
                => Prune?.Invoke(method, (CancellationToken)arguments[0]!) ?? Task.FromResult("已回收"),
            nameof(IWslcClient.PruneImagesAsync)
                => Prune?.Invoke(method, (CancellationToken)arguments[1]!) ?? Task.FromResult("已回收"),
            _ => throw new NotSupportedException(method),
        };
    }
}

public class OperationPagesTests
{
    private sealed class Resources : IResourceAccess
    {
        public bool IsBusy { get; set; }
        public List<NetworkInfo> NetworkItems { get; } = new();
        public IReadOnlyList<NetworkInfo> Networks => NetworkItems;
        public IReadOnlyList<ContainerInfo> Containers { get; } = new List<ContainerInfo>();
        public IReadOnlyList<ImageInfo> Images { get; } = new List<ImageInfo>();
        public IReadOnlyList<VolumeInfo> Volumes { get; } = new List<VolumeInfo>();
        public IReadOnlyList<StatInfo> Stats { get; } = new List<StatInfo>();
        public Func<Task>? NetworkRefresh { get; set; }
        public Func<Task>? ContainerRefresh { get; set; }
        public Func<Task>? ImageRefresh { get; set; }
        public Func<Task>? VolumeRefresh { get; set; }
        public int NetworkRefreshCalls { get; private set; }
        public int ContainerRefreshCalls { get; private set; }

        public Task RefreshNetworksAsync() { NetworkRefreshCalls++; return NetworkRefresh?.Invoke() ?? Task.CompletedTask; }
        public Task RefreshContainersAsync() { ContainerRefreshCalls++; return ContainerRefresh?.Invoke() ?? Task.CompletedTask; }
        public Task RefreshImagesAsync() => ImageRefresh?.Invoke() ?? Task.CompletedTask;
        public Task RefreshVolumesAsync() => VolumeRefresh?.Invoke() ?? Task.CompletedTask;
        public Task RefreshStatsAsync() => Task.CompletedTask;
    }

    private sealed class Dialogs : IDialogService
    {
        public int Calls { get; private set; }
        public Func<Task<bool>> Answer { get; set; } = () => Task.FromResult(true);

        public Task<bool> ConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null)
        {
            Calls++;
            return Answer();
        }
    }

    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public void Drain()
        {
            SynchronizationContext.SetSynchronizationContext(this);
            while (_queue.TryDequeue(out var work)) work.Callback(work.State);
        }
    }

    private static (IWslcClient Client, OperationPagesClientProxy Probe) NewClient()
    {
        var client = DispatchProxy.Create<IWslcClient, OperationPagesClientProxy>();
        return (client, (OperationPagesClientProxy)(object)client);
    }

    private static IAsyncRelayCommand PruneCommand(MaintenanceViewModel vm, int index) => index switch
    {
        0 => vm.PruneContainersCommand,
        1 => vm.PruneDanglingImagesCommand,
        2 => vm.PruneUnusedImagesCommand,
        3 => vm.PruneNetworksCommand,
        4 => vm.PruneVolumesCommand,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    [Fact]
    public async Task NetworkCommandsCheckGlobalAndLocalBusyAtExecution()
    {
        var (client, probe) = NewClient();
        var res = new Resources();
        var target = new NetworkInfo { Name = "first" };
        res.NetworkItems.Add(target);
        var dialogs = new Dialogs();
        var page = new NetworksViewModel(res, client, dialogs) { NewNetworkName = "new", SelectedItem = target };
        page.SetGlobalBusy(true);
        await page.CreateNetworkCommand.ExecuteAsync(null);
        await page.RemoveNetworkCommand.ExecuteAsync(null);
        page.SetGlobalBusy(false);
        page.IsWorking = true;
        await page.CreateNetworkCommand.ExecuteAsync(null);
        await page.RemoveNetworkCommand.ExecuteAsync(null);
        Assert.Empty(probe.Calls);
        Assert.Equal(0, dialogs.Calls);
    }

    [Fact]
    public async Task AllOperationsCheckResourceBusyEvenBeforeGlobalBusyIsPropagated()
    {
        var (client, probe) = NewClient();
        var res = new Resources { IsBusy = true };
        var target = new NetworkInfo { Name = "first" };
        res.NetworkItems.Add(target);
        var dialogs = new Dialogs();
        var network = new NetworksViewModel(res, client, dialogs) { NewNetworkName = "new", SelectedItem = target };
        var maintenance = new MaintenanceViewModel(res, client, dialogs);
        Assert.True(network.CanCreate);
        Assert.True(maintenance.CanPrune);

        await network.CreateNetworkCommand.ExecuteAsync(null);
        await network.RemoveNetworkCommand.ExecuteAsync(null);
        for (var i = 0; i < 5; i++) await PruneCommand(maintenance, i).ExecuteAsync(null);
        Assert.Empty(probe.Calls);
        Assert.Equal(0, dialogs.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrossPageReentryDuringShellBusyNotificationIsRejected(bool networkStarts)
    {
        var (client, probe) = NewClient();
        var res = new Resources();
        var target = new NetworkInfo { Name = "first" };
        res.NetworkItems.Add(target);
        var confirm = new TaskCompletionSource<bool>();
        var dialogs = new Dialogs { Answer = () => confirm.Task };
        var network = new NetworksViewModel(res, client, dialogs) { NewNetworkName = "new", SelectedItem = target };
        var maintenance = new MaintenanceViewModel(res, client, dialogs);
        var reentries = new List<Task>();
        Task pending;

        if (networkStarts)
        {
            network.BusyChanged += (_, busy) =>
            {
                res.IsBusy = busy; // 外壳属性先改变，尚未 SetGlobalBusy 回灌各页。
                if (busy) reentries.Add(maintenance.PruneContainersCommand.ExecuteAsync(null));
                network.SetGlobalBusy(busy);
                maintenance.SetGlobalBusy(busy);
            };
            pending = network.RemoveNetworkCommand.ExecuteAsync(null);
        }
        else
        {
            maintenance.BusyChanged += (_, busy) =>
            {
                res.IsBusy = busy;
                if (busy)
                {
                    reentries.Add(network.CreateNetworkCommand.ExecuteAsync(null));
                    reentries.Add(network.RemoveNetworkCommand.ExecuteAsync(null));
                }
                network.SetGlobalBusy(busy);
                maintenance.SetGlobalBusy(busy);
            };
            pending = maintenance.PruneContainersCommand.ExecuteAsync(null);
        }

        Assert.Equal(networkStarts ? 1 : 2, reentries.Count);
        Assert.All(reentries, attempt => Assert.True(attempt.IsCompletedSuccessfully));
        Assert.Equal(1, dialogs.Calls);
        Assert.Empty(probe.Calls);
        confirm.SetResult(false);
        await pending;
        Assert.False(res.IsBusy);
        Assert.False(network.IsWorking);
        Assert.False(maintenance.IsPruning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnResourceBusyDoesNotBlockOperationAfterConfirmation(bool networkStarts)
    {
        var (client, probe) = NewClient();
        var res = new Resources();
        var target = new NetworkInfo { Name = "first" };
        res.NetworkItems.Add(target);
        var dialogs = new Dialogs();
        if (networkStarts)
        {
            var network = new NetworksViewModel(res, client, dialogs) { SelectedItem = target };
            network.BusyChanged += (_, busy) => { res.IsBusy = busy; network.SetGlobalBusy(busy); };
            await network.RemoveNetworkCommand.ExecuteAsync(null);
            Assert.Equal(nameof(IWslcClient.RemoveNetworkAsync), Assert.Single(probe.Calls));
        }
        else
        {
            var maintenance = new MaintenanceViewModel(res, client, dialogs);
            maintenance.BusyChanged += (_, busy) => { res.IsBusy = busy; maintenance.SetGlobalBusy(busy); };
            await maintenance.PruneContainersCommand.ExecuteAsync(null);
            Assert.Equal(nameof(IWslcClient.PruneContainersAsync), Assert.Single(probe.Calls));
        }
        Assert.Equal(1, dialogs.Calls);
        Assert.False(res.IsBusy);
    }

    [Fact]
    public async Task NetworkConfirmationReservesGlobalBusyAndRejectsReentryUntilCancelled()
    {
        var (client, probe) = NewClient();
        var res = new Resources();
        var network = new NetworkInfo { Name = "first" };
        res.NetworkItems.Add(network);
        var confirm = new TaskCompletionSource<bool>();
        var dialogs = new Dialogs { Answer = () => confirm.Task };
        var page = new NetworksViewModel(res, client, dialogs) { SelectedItem = network, NewNetworkName = "new" };
        var maintenance = new MaintenanceViewModel(res, client, dialogs);
        var transitions = new List<bool>();
        page.BusyChanged += (_, busy) =>
        {
            transitions.Add(busy);
            page.SetGlobalBusy(busy);
            maintenance.SetGlobalBusy(busy);
        };

        var pending = page.RemoveNetworkCommand.ExecuteAsync(null);
        Assert.True(page.IsWorking);
        Assert.False(maintenance.CanPrune);
        Assert.Equal(new[] { true }, transitions);
        Assert.Equal(1, dialogs.Calls);
        await page.CreateNetworkCommand.ExecuteAsync(null);
        await page.RemoveNetworkCommand.ExecuteAsync(null);
        await maintenance.PruneContainersCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.Calls);
        Assert.Empty(probe.Calls);

        confirm.SetResult(false);
        await pending;
        Assert.Equal(new[] { true, false }, transitions);
        Assert.False(page.IsWorking);
        Assert.True(maintenance.CanPrune);
        await page.CreateNetworkCommand.ExecuteAsync(null);
        Assert.Equal(new[] { nameof(IWslcClient.CreateNetworkAsync) }, probe.Calls);
        Assert.Equal(new[] { true, false, true, false }, transitions);
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("removed")]
    [InlineData("replaced")]
    [InlineData("renamed")]
    public async Task NetworkDeleteRevalidatesTargetAfterConfirmation(string change)
    {
        var (client, probe) = NewClient();
        var res = new Resources();
        var original = new NetworkInfo { Name = "first" };
        res.NetworkItems.Add(original);
        var confirm = new TaskCompletionSource<bool>();
        var page = new NetworksViewModel(res, client, new Dialogs { Answer = () => confirm.Task }) { SelectedItem = original };
        var notices = new List<string>();
        var transitions = new List<bool>();
        page.NotifyRequested += (_, e) => notices.Add(e.Message);
        page.BusyChanged += (_, busy) => transitions.Add(busy);

        var pending = page.RemoveNetworkCommand.ExecuteAsync(null);
        switch (change)
        {
            case "selection": page.SelectedItem = new NetworkInfo { Name = "second" }; break;
            case "removed": res.NetworkItems.Clear(); break;
            case "replaced":
                res.NetworkItems.Clear();
                res.NetworkItems.Add(new NetworkInfo { Name = "first" });
                break;
            case "renamed": original.Name = "renamed"; break;
        }
        confirm.SetResult(true);
        await pending;
        Assert.Empty(probe.Calls);
        Assert.Single(notices);
        Assert.Equal(new[] { true, false }, transitions);
        Assert.False(page.IsWorking);
    }

    [Fact]
    public async Task NetworkDeleteRechecksAfterStatusCallbackCanChangeSelection()
    {
        var (client, probe) = NewClient();
        var res = new Resources();
        var target = new NetworkInfo { Name = "first" };
        res.NetworkItems.Add(target);
        var page = new NetworksViewModel(res, client, new Dialogs()) { SelectedItem = target };
        page.StatusRequested += (_, status) =>
        {
            if (status.StartsWith("删除网络", StringComparison.Ordinal)) page.SelectedItem = null;
        };

        await page.RemoveNetworkCommand.ExecuteAsync(null);
        Assert.Empty(probe.Calls);
        Assert.False(page.IsWorking);
    }

    [Fact]
    public async Task NetworkCreateKeepsNewInputAndReportsSuccessfulMutationWhenRefreshFails()
    {
        var (client, probe) = NewClient();
        var op = new TaskCompletionSource();
        CancellationToken token = default;
        probe.CreateHandler = (_, ct) => { token = ct; return op.Task; };
        var res = new Resources { NetworkRefresh = () => Task.FromException(new Exception("list failed")) };
        var page = new NetworksViewModel(res, client, null) { NewNetworkName = "first", NewNetworkLabels = "a=1" };
        var errors = new List<Exception>();
        var statuses = new List<string>();
        var succeeded = 0;
        page.ErrorRaised += (_, e) => errors.Add(e);
        page.StatusRequested += (_, text) => statuses.Add(text);
        page.Succeeded += (_, _) => succeeded++;

        var pending = page.CreateNetworkCommand.ExecuteAsync(null);
        Assert.True(token.CanBeCanceled);
        page.NewNetworkName = "next";
        page.NewNetworkLabels = "b=2";
        await page.CreateNetworkCommand.ExecuteAsync(null);
        Assert.False(token.IsCancellationRequested);
        op.SetResult();
        await pending;

        Assert.Equal("next", page.NewNetworkName);
        Assert.Equal("b=2", page.NewNetworkLabels);
        Assert.Single(probe.Calls);
        Assert.Equal(1, res.NetworkRefreshCalls);
        Assert.Contains("已创建", Assert.Single(errors).Message);
        Assert.Contains("刷新", errors[0].Message);
        Assert.Contains("已创建", statuses[^1]);
        Assert.Equal(0, succeeded);
        Assert.False(page.IsWorking);
    }

    [Fact]
    public async Task NetworkDeleteReportsSuccessEvenIfRefreshFailsAndPreservesNewSelection()
    {
        var (client, probe) = NewClient();
        var op = new TaskCompletionSource();
        probe.Remove = (_, _) => op.Task;
        var target = new NetworkInfo { Name = "first" };
        var other = new NetworkInfo { Name = "second" };
        var res = new Resources { NetworkRefresh = () => Task.FromException(new Exception("offline")) };
        res.NetworkItems.AddRange(new[] { target, other });
        var page = new NetworksViewModel(res, client, null) { SelectedItem = target };
        var errors = new List<Exception>();
        page.ErrorRaised += (_, e) => errors.Add(e);

        var pending = page.RemoveNetworkCommand.ExecuteAsync(null);
        page.SelectedItem = other;
        op.SetResult();
        await pending;
        Assert.Equal(new[] { nameof(IWslcClient.RemoveNetworkAsync) }, probe.Calls);
        Assert.Same(other, page.SelectedItem);
        Assert.Contains("已删除", Assert.Single(errors).Message);
        Assert.Contains("刷新", errors[0].Message);
        Assert.False(page.IsWorking);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task EveryPruneCommandChecksGlobalAndLocalBusyAtExecution(int index)
    {
        var (client, probe) = NewClient();
        var dialogs = new Dialogs();
        var page = new MaintenanceViewModel(new Resources(), client, dialogs);
        page.SetGlobalBusy(true);
        await PruneCommand(page, index).ExecuteAsync(null);
        page.SetGlobalBusy(false);
        page.IsPruning = true;
        await PruneCommand(page, index).ExecuteAsync(null);
        Assert.Equal(0, dialogs.Calls);
        Assert.Empty(probe.Calls);
    }

    [Fact]
    public async Task PruneReservesBusyBeforeDialogAndDoesNotAllowAnotherPruneOrNetworkOperation()
    {
        var (client, probe) = NewClient();
        var confirm = new TaskCompletionSource<bool>();
        var dialogs = new Dialogs { Answer = () => confirm.Task };
        var res = new Resources();
        var page = new MaintenanceViewModel(res, client, dialogs);
        var network = new NetworksViewModel(res, client, dialogs) { NewNetworkName = "new" };
        var transitions = new List<bool>();
        page.BusyChanged += (_, busy) =>
        {
            transitions.Add(busy);
            page.SetGlobalBusy(busy);
            network.SetGlobalBusy(busy);
        };
        var pending = page.PruneContainersCommand.ExecuteAsync(null);
        Assert.True(page.IsPruning);
        Assert.False(network.CanCreate);
        for (var i = 0; i < 5; i++) await PruneCommand(page, i).ExecuteAsync(null);
        await network.CreateNetworkCommand.ExecuteAsync(null);
        Assert.Empty(probe.Calls);
        Assert.Equal(1, dialogs.Calls);
        confirm.SetResult(true);
        await pending;
        Assert.Equal(new[] { nameof(IWslcClient.PruneContainersAsync) }, probe.Calls);
        Assert.Equal(new[] { true, false }, transitions);
        Assert.False(page.IsPruning);
        Assert.True(network.CanCreate);
    }

    [Fact]
    public async Task InFlightPruneIsNotCancelledByAnotherPruneCommand()
    {
        var (client, probe) = NewClient();
        var op = new TaskCompletionSource<string>();
        CancellationToken token = default;
        probe.Prune = (_, ct) => { token = ct; return op.Task; };
        var page = new MaintenanceViewModel(new Resources(), client, null);
        var pending = page.PruneContainersCommand.ExecuteAsync(null);
        Assert.True(token.CanBeCanceled);
        await page.PruneVolumesCommand.ExecuteAsync(null);
        Assert.False(token.IsCancellationRequested);
        Assert.Single(probe.Calls);
        op.SetResult("done");
        await pending;
        Assert.Contains("done", page.CleanupOutput);
        Assert.False(page.IsPruning);
    }

    [Fact]
    public async Task PruneRefreshFailureStillKeepsOutputAndRecomputesSummary()
    {
        var (client, probe) = NewClient();
        var res = new Resources { ContainerRefresh = () => Task.FromException(new Exception("list failed")) };
        var page = new MaintenanceViewModel(res, client, null) { ReclaimableContainersText = "stale" };
        var errors = new List<Exception>();
        var statuses = new List<string>();
        var successes = 0;
        page.ErrorRaised += (_, e) => errors.Add(e);
        page.StatusRequested += (_, text) => statuses.Add(text);
        page.Succeeded += (_, _) => successes++;

        await page.PruneContainersCommand.ExecuteAsync(null);
        Assert.Equal(new[] { nameof(IWslcClient.PruneContainersAsync) }, probe.Calls);
        Assert.Equal(1, res.ContainerRefreshCalls);
        Assert.True(page.HasCleanupOutput);
        Assert.Contains("已回收", page.CleanupOutput);
        Assert.Equal("0", page.ReclaimableContainersText);
        Assert.Contains("已清理", Assert.Single(errors).Message);
        Assert.Contains("刷新", errors[0].Message);
        Assert.Contains("已清理", statuses[^1]);
        Assert.Equal(0, successes);
        Assert.False(page.IsPruning);
    }

    [Fact]
    public async Task ConfirmationExceptionReleasesBusyAndDoesNotExecutePrune()
    {
        var (client, probe) = NewClient();
        var dialogs = new Dialogs { Answer = () => Task.FromException<bool>(new InvalidOperationException("dialog failed")) };
        var page = new MaintenanceViewModel(new Resources(), client, dialogs);
        var transitions = new List<bool>();
        var errors = new List<Exception>();
        page.BusyChanged += (_, busy) => { transitions.Add(busy); page.SetGlobalBusy(busy); };
        page.ErrorRaised += (_, e) => errors.Add(e);

        await page.PruneVolumesCommand.ExecuteAsync(null);
        Assert.Empty(probe.Calls);
        Assert.Contains("dialog failed", Assert.Single(errors).Message);
        Assert.Equal(new[] { true, false }, transitions);
        Assert.True(page.CanPrune);
        Assert.False(page.IsPruning);

        dialogs.Answer = () => Task.FromResult(true);
        await page.PruneVolumesCommand.ExecuteAsync(null);
        Assert.Single(probe.Calls);
        Assert.Equal(new[] { true, false, true, false }, transitions);
    }

    [Fact]
    public async Task BusyEventReentryCannotStartAnotherOperationEvenBeforeWorkingPropertyChanges()
    {
        var (client, probe) = NewClient();
        var page = new MaintenanceViewModel(new Resources(), client, null);
        Task? attempted = null;
        page.BusyChanged += (_, busy) =>
        {
            if (busy) attempted = page.PruneVolumesCommand.ExecuteAsync(null);
        };
        await page.PruneContainersCommand.ExecuteAsync(null);
        Assert.NotNull(attempted);
        await attempted;
        Assert.Equal(new[] { nameof(IWslcClient.PruneContainersAsync) }, probe.Calls);
    }

    [Fact]
    public async Task FailedBusyNotificationStillReleasesThePageAndAllowsRetry()
    {
        var (client, probe) = NewClient();
        var page = new MaintenanceViewModel(new Resources(), client, null);
        var transitions = new List<bool>();
        var errors = new List<Exception>();
        page.BusyChanged += (_, busy) => transitions.Add(busy);
        EventHandler<bool> fail = (_, busy) => { if (busy) throw new InvalidOperationException("busy failed"); };
        page.BusyChanged += fail;
        page.ErrorRaised += (_, ex) => errors.Add(ex);

        await page.PruneContainersCommand.ExecuteAsync(null);
        Assert.Contains("busy failed", Assert.Single(errors).Message);
        Assert.Empty(probe.Calls);
        Assert.Equal(new[] { true, false }, transitions);
        Assert.False(page.IsPruning);
        page.BusyChanged -= fail;
        await page.PruneContainersCommand.ExecuteAsync(null);
        Assert.Single(probe.Calls);
        Assert.Equal(new[] { true, false, true, false }, transitions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackendFailureReleasesBusyAndAllowsRetry(bool network)
    {
        var (client, probe) = NewClient();
        var errors = new List<Exception>();
        var transitions = new List<bool>();
        if (network)
        {
            probe.CreateHandler = (_, _) => Task.FromException(new InvalidOperationException("backend failed"));
            var page = new NetworksViewModel(new Resources(), client, null) { NewNetworkName = "first" };
            page.ErrorRaised += (_, ex) => errors.Add(ex);
            page.BusyChanged += (_, busy) => { transitions.Add(busy); page.SetGlobalBusy(busy); };
            await page.CreateNetworkCommand.ExecuteAsync(null);
            Assert.False(page.IsWorking);
            Assert.Equal("first", page.NewNetworkName);
            probe.CreateHandler = (_, _) => Task.CompletedTask;
            await page.CreateNetworkCommand.ExecuteAsync(null);
        }
        else
        {
            probe.Prune = (_, _) => Task.FromException<string>(new InvalidOperationException("backend failed"));
            var page = new MaintenanceViewModel(new Resources(), client, null);
            page.ErrorRaised += (_, ex) => errors.Add(ex);
            page.BusyChanged += (_, busy) => { transitions.Add(busy); page.SetGlobalBusy(busy); };
            await page.PruneContainersCommand.ExecuteAsync(null);
            Assert.False(page.IsPruning);
            probe.Prune = (_, _) => Task.FromResult("done");
            await page.PruneContainersCommand.ExecuteAsync(null);
        }

        Assert.Contains("backend failed", Assert.Single(errors).Message);
        Assert.Equal(2, probe.Calls.Count);
        Assert.Equal(new[] { true, false, true, false }, transitions);
    }

    [Fact]
    public async Task NetworkChangingObserverOnResetCannotStrandBusyOrHideFirstFailure()
    {
        var (client, probe) = NewClient();
        var resources = new Resources();
        var page = new NetworksViewModel(resources, client, null) { NewNetworkName = "first" };
        CancellationToken token = default;
        probe.CreateHandler = (_, ct) => { token = ct; page.NewNetworkName = "next"; return Task.CompletedTask; };
        var first = new InvalidOperationException("working changing failed");
        var second = new InvalidOperationException("busy release failed");
        var throwChanging = true;
        var throwRelease = true;
        var transitions = new List<bool>();
        page.PropertyChanging += (_, e) =>
        {
            if (e.PropertyName == nameof(page.IsWorking) && page.IsWorking && throwChanging)
            {
                throwChanging = false;
                throw first;
            }
        };
        page.BusyChanged += (_, value) => { if (!value && throwRelease) throw second; };
        page.BusyChanged += (_, value) => { transitions.Add(value); resources.IsBusy = value; page.SetGlobalBusy(value); };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => page.CreateNetworkCommand.ExecuteAsync(null));
        Assert.Same(first, exception);
        Assert.Equal(new[] { true, false }, transitions);
        Assert.False(page.IsWorking);
        Assert.False(resources.IsBusy);
        Assert.True(page.CanCreate);
        Assert.True(token.CanBeCanceled);
        Assert.Throws<ObjectDisposedException>(() => { _ = token.WaitHandle; });

        throwRelease = false;
        await page.CreateNetworkCommand.ExecuteAsync(null);
        Assert.Equal(2, probe.Calls.Count);
    }

    [Fact]
    public async Task PruneChangingObserverOnResetCannotStrandBusyOrHideFirstFailure()
    {
        var (client, probe) = NewClient();
        var resources = new Resources();
        var page = new MaintenanceViewModel(resources, client, null);
        CancellationToken token = default;
        probe.Prune = (_, ct) => { token = ct; return Task.FromResult("done"); };
        var first = new InvalidOperationException("pruning changing failed");
        var second = new InvalidOperationException("busy release failed");
        var throwChanging = true;
        var throwRelease = true;
        var transitions = new List<bool>();
        page.PropertyChanging += (_, e) =>
        {
            if (e.PropertyName == nameof(page.IsPruning) && page.IsPruning && throwChanging)
            {
                throwChanging = false;
                throw first;
            }
        };
        page.BusyChanged += (_, value) => { if (!value && throwRelease) throw second; };
        page.BusyChanged += (_, value) => { transitions.Add(value); resources.IsBusy = value; page.SetGlobalBusy(value); };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => page.PruneContainersCommand.ExecuteAsync(null));
        Assert.Same(first, exception);
        Assert.Equal(new[] { true, false }, transitions);
        Assert.False(page.IsPruning);
        Assert.False(resources.IsBusy);
        Assert.True(page.CanPrune);
        Assert.True(token.CanBeCanceled);
        Assert.Throws<ObjectDisposedException>(() => { _ = token.WaitHandle; });

        throwRelease = false;
        await page.PruneContainersCommand.ExecuteAsync(null);
        Assert.Equal(2, probe.Calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NetworkUiObserverAndRefreshFailuresAreDistinguished(bool create)
    {
        var (client, probe) = NewClient();
        var refreshError = new InvalidOperationException("list failed");
        var resources = new Resources { NetworkRefresh = () => Task.FromException(refreshError) };
        var target = new NetworkInfo { Name = "first" };
        resources.NetworkItems.Add(target);
        var page = new NetworksViewModel(resources, client, null) { NewNetworkName = "first", SelectedItem = target };
        var updateError = new InvalidOperationException("update observer failed");
        var once = true;
        page.PropertyChanging += (_, e) =>
        {
            if (once && e.PropertyName == (create ? nameof(page.NewNetworkName) : nameof(page.SelectedItem)))
            {
                once = false;
                throw updateError;
            }
        };
        var errors = new List<Exception>();
        page.ErrorRaised += (_, e) => errors.Add(e);

        if (create) await page.CreateNetworkCommand.ExecuteAsync(null);
        else await page.RemoveNetworkCommand.ExecuteAsync(null);

        Assert.Single(probe.Calls);
        Assert.Equal(1, resources.NetworkRefreshCalls);
        Assert.Equal(2, errors.Count);
        Assert.Contains(create ? "已创建" : "已删除", errors[0].Message);
        Assert.Same(updateError, errors[0].InnerException);
        Assert.Contains("刷新", errors[1].Message);
        Assert.Same(refreshError, errors[1].InnerException);
    }

    [Fact]
    public async Task NetworkBackendFailureStillRefreshesAndReportsBothFailures()
    {
        var (client, probe) = NewClient();
        var operationError = new InvalidOperationException("backend failed");
        var refreshError = new InvalidOperationException("refresh failed");
        var reporterError = new InvalidOperationException("reporter failed");
        probe.CreateHandler = (_, _) => Task.FromException(operationError);
        var resources = new Resources { NetworkRefresh = () => Task.FromException(refreshError) };
        var page = new NetworksViewModel(resources, client, null) { NewNetworkName = "first" };
        var errors = new List<Exception>();
        page.ErrorRaised += (_, e) => { errors.Add(e); if (errors.Count == 1) throw reporterError; };

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => page.CreateNetworkCommand.ExecuteAsync(null));

        Assert.Same(reporterError, thrown);
        Assert.Equal(1, resources.NetworkRefreshCalls);
        Assert.Equal(2, errors.Count);
        Assert.Same(operationError, errors[0]);
        Assert.Same(refreshError, errors[1].InnerException);
        Assert.Contains("刷新", errors[1].Message);
        Assert.False(page.IsWorking);
    }

    [Fact]
    public async Task PruneOutputObserverFailureStillRefreshesAndRecomputesSummary()
    {
        var (client, _) = NewClient();
        var resources = new Resources();
        var page = new MaintenanceViewModel(resources, client, null) { ReclaimableContainersText = "stale" };
        var failure = new InvalidOperationException("output observer failed");
        page.PropertyChanging += (_, e) => { if (e.PropertyName == nameof(page.CleanupOutput)) throw failure; };
        var errors = new List<Exception>();
        page.ErrorRaised += (_, e) => errors.Add(e);

        await page.PruneContainersCommand.ExecuteAsync(null);

        Assert.Equal(1, resources.ContainerRefreshCalls);
        Assert.Equal("0", page.ReclaimableContainersText);
        Assert.Contains("已清理", Assert.Single(errors).Message);
        Assert.Same(failure, errors[0].InnerException);
    }

    [Fact]
    public async Task PartialPruneFailureStillRefreshesAndReportsRefreshFailureSeparately()
    {
        var (client, probe) = NewClient();
        var operationError = new InvalidOperationException("partial prune failed");
        var refreshError = new InvalidOperationException("refresh failed");
        var reporterError = new InvalidOperationException("reporter failed");
        probe.Prune = (_, _) => Task.FromException<string>(operationError);
        var resources = new Resources { ContainerRefresh = () => Task.FromException(refreshError) };
        var page = new MaintenanceViewModel(resources, client, null) { ReclaimableContainersText = "stale" };
        var errors = new List<Exception>();
        page.ErrorRaised += (_, e) => { errors.Add(e); if (errors.Count == 1) throw reporterError; };

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => page.PruneContainersCommand.ExecuteAsync(null));

        Assert.Same(reporterError, thrown);
        Assert.Equal(1, resources.ContainerRefreshCalls);
        Assert.Equal("0", page.ReclaimableContainersText);
        Assert.Equal(2, errors.Count);
        Assert.Same(operationError, errors[0]);
        Assert.Same(refreshError, errors[1].InnerException);
        Assert.Contains("部分完成", errors[1].Message);
        Assert.False(page.IsPruning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BusyEventsUseCapturedSynchronizationContextAcrossConfirmation(bool network)
    {
        var previous = SynchronizationContext.Current;
        var context = new QueuedContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            var (client, _) = NewClient();
            var res = new Resources();
            var confirm = new TaskCompletionSource<bool>();
            var dialogs = new Dialogs { Answer = () => confirm.Task };
            var seen = new List<SynchronizationContext?>();
            Task pending;
            if (network)
            {
                var target = new NetworkInfo { Name = "first" };
                res.NetworkItems.Add(target);
                var page = new NetworksViewModel(res, client, dialogs) { SelectedItem = target };
                page.BusyChanged += (_, _) => seen.Add(SynchronizationContext.Current);
                pending = page.RemoveNetworkCommand.ExecuteAsync(null);
            }
            else
            {
                var page = new MaintenanceViewModel(res, client, dialogs);
                page.BusyChanged += (_, _) => seen.Add(SynchronizationContext.Current);
                pending = page.PruneContainersCommand.ExecuteAsync(null);
            }

            SynchronizationContext.SetSynchronizationContext(null);
            confirm.SetResult(true);
            context.Drain();
            Assert.True(pending.IsCompletedSuccessfully);
            Assert.Equal(2, seen.Count);
            Assert.All(seen, item => Assert.Same(context, item));
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
}
