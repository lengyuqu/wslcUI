using System.Reflection;
using Microsoft.UI.Xaml.Controls;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

public class VolumesOperationTests
{
    [Fact]
    public void ReverseMappingHintTreatsFailedInspectionAsIncomplete()
    {
        var (vm, resources, _, _) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        var container = new ContainerInfo { Name = "container", MountsFailed = true };
        resources.VolumeItems.Add(volume);
        resources.ContainerItems.Add(container);

        vm.SelectedItem = volume;
        Assert.Contains("1 个容器未查看或查看失败，映射不完整", vm.UninspectedForVolumeHint);
        Assert.Empty(volume.UsedBy);

        container.MountsFailed = false;
        container.MountsLoaded = true;
        vm.RecomputeUsedBy(volume);
        Assert.Equal("", vm.UninspectedForVolumeHint);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CommandsRejectGlobalOrLocalBusyEvenWhenExecutedDirectly(bool globalBusy, bool localBusy)
    {
        var (vm, resources, client, dialog) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "new";
        vm.SetGlobalBusy(globalBusy);
        vm.IsWorking = localBusy;
        var busyEvents = new List<bool>();
        vm.BusyChanged += (_, busy) => busyEvents.Add(busy);

        await vm.CreateVolumeCommand.ExecuteAsync(null);
        await vm.RemoveVolumeCommand.ExecuteAsync(null);

        Assert.Empty(client.Calls);
        Assert.Equal(0, dialog.Calls);
        Assert.Empty(busyEvents);
    }

    [Fact]
    public async Task CommandsRejectShellBusyBeforeBusyStateIsFedBackToPage()
    {
        var (vm, resources, client, dialog) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "new";
        vm.NewVolumeLabels = "invalid label";
        var busyEvents = new List<bool>();
        var warnings = new List<string>();
        vm.BusyChanged += (_, busy) => busyEvents.Add(busy);
        vm.NotifyRequested += (_, warning) => warnings.Add(warning.Message);
        resources.IsBusy = true;

        await vm.CreateVolumeCommand.ExecuteAsync(null);
        await vm.RemoveVolumeCommand.ExecuteAsync(null);

        Assert.Empty(client.Calls);
        Assert.Equal(0, dialog.Calls);
        Assert.Empty(busyEvents);
        Assert.Empty(warnings);
        Assert.False(vm.IsWorking);

        resources.IsBusy = false;
        await vm.RemoveVolumeCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "remove:data" }, client.Calls);
        Assert.Equal(1, dialog.Calls);
    }

    [Fact]
    public async Task OwnShellBusyDoesNotCancelConfirmedRemoval()
    {
        var (vm, resources, client, dialog) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Confirm = () => confirmation.Task;
        vm.BusyChanged += (_, busy) => { resources.IsBusy = busy; vm.SetGlobalBusy(busy); };

        var pending = vm.RemoveVolumeCommand.ExecuteAsync(null);
        Assert.True(resources.IsBusy);
        confirmation.SetResult(true);
        await pending;

        Assert.Equal(new[] { "remove:data" }, client.Calls);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkingNotificationsCannotReenterAnotherPage(bool create)
    {
        var (vm, resources, client, dialog) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "new";
        var network = new NetworksViewModel(resources, (IWslcClient)client, dialog)
        {
            NewNetworkName = "other"
        };
        var busyEvents = new List<bool>();
        var shellBusyDuringNotification = new List<bool>();
        var nestedTasks = new List<Task>();
        // 模拟壳已占位，但尚未将全局状态回灌到其它页面的时间窗口。
        vm.BusyChanged += (_, busy) => { busyEvents.Add(busy); resources.IsBusy = busy; };
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(vm.IsWorking)) return;
            shellBusyDuringNotification.Add(resources.IsBusy);
            nestedTasks.Add(network.CreateNetworkCommand.ExecuteAsync(null));
        };

        if (create) await vm.CreateVolumeCommand.ExecuteAsync(null);
        else await vm.RemoveVolumeCommand.ExecuteAsync(null);
        await Task.WhenAll(nestedTasks);

        Assert.Equal(new[] { true, true }, shellBusyDuringNotification);
        Assert.Equal(new[] { true, false }, busyEvents);
        Assert.Equal(new[] { create ? "create:new" : "remove:data" }, client.Calls);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task ConfirmationOwnsBusyAndBlocksBothCommandsBeforeFirstAwait()
    {
        var (vm, resources, client, dialog) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "new";
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Confirm = () => confirmation.Task;
        var busyEvents = new List<bool>();
        dialog.OnConfirm = () =>
        {
            Assert.True(vm.IsWorking);
            Assert.Equal(new[] { true }, busyEvents);
        };
        vm.BusyChanged += (_, busy) => { busyEvents.Add(busy); vm.SetGlobalBusy(busy); };

        var pending = vm.RemoveVolumeCommand.ExecuteAsync(null);
        Assert.True(vm.IsWorking);
        Assert.Equal(new[] { true }, busyEvents);
        Assert.False(vm.CanCreate);
        Assert.False(vm.CanAct);
        await vm.CreateVolumeCommand.ExecuteAsync(null);
        await vm.RemoveVolumeCommand.ExecuteAsync(null);
        Assert.Equal(1, dialog.Calls);
        Assert.Empty(client.Calls);

        confirmation.SetResult(false);
        await pending;
        Assert.Equal(new[] { true, false }, busyEvents);
        Assert.False(vm.IsWorking);
        Assert.True(vm.CanCreate);
        Assert.True(vm.CanAct);
        Assert.Empty(client.Calls);
    }

    [Theory]
    [InlineData("different")]
    [InlineData("cleared")]
    [InlineData("removed")]
    [InlineData("replaced")]
    [InlineData("renamed")]
    public async Task ConfirmationRejectsStaleSelectionOrResource(string change)
    {
        var (vm, resources, client, dialog) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Confirm = () => confirmation.Task;
        var warnings = new List<string>();
        var busyEvents = new List<bool>();
        vm.NotifyRequested += (_, notification) => warnings.Add(notification.Message);
        vm.BusyChanged += (_, busy) => busyEvents.Add(busy);

        var pending = vm.RemoveVolumeCommand.ExecuteAsync(null);
        switch (change)
        {
            case "different":
                var other = new VolumeInfo { Name = "other" };
                resources.VolumeItems.Add(other);
                vm.SelectedItem = other;
                break;
            case "cleared": vm.SelectedItem = null; break;
            case "removed": resources.VolumeItems.Clear(); break;
            case "replaced":
                var replacement = new VolumeInfo { Name = "data" };
                resources.VolumeItems[0] = replacement;
                vm.SelectedItem = replacement;
                break;
            case "renamed": volume.Name = "renamed"; break;
        }
        confirmation.SetResult(true);
        await pending;

        Assert.Empty(client.Calls);
        Assert.Single(warnings);
        Assert.Contains("重新确认", warnings[0]);
        Assert.Equal(new[] { true, false }, busyEvents);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task StatusCallbackCannotChangeTargetAfterConfirmation()
    {
        var (vm, resources, client, _) = CreateFixture();
        var target = new VolumeInfo { Name = "data" };
        var other = new VolumeInfo { Name = "other" };
        resources.VolumeItems.AddRange(new[] { target, other });
        vm.SelectedItem = target;
        vm.StatusRequested += (_, status) =>
        {
            if (status.StartsWith("删除卷 ", StringComparison.Ordinal)) vm.SelectedItem = other;
        };

        await vm.RemoveVolumeCommand.ExecuteAsync(null);

        Assert.Empty(client.Calls);
        Assert.Same(other, vm.SelectedItem);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task DeleteDoesNotClearSelectionChangedDuringBackendCall()
    {
        var (vm, resources, client, _) = CreateFixture();
        var target = new VolumeInfo { Name = "data" };
        var other = new VolumeInfo { Name = "other" };
        resources.VolumeItems.AddRange(new[] { target, other });
        vm.SelectedItem = target;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Remove = (_, _) => completion.Task;

        var pending = vm.RemoveVolumeCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "remove:data" }, client.Calls);
        Assert.True(client.LastToken.CanBeCanceled);
        vm.SelectedItem = other;
        completion.SetResult();
        await pending;

        Assert.Same(other, vm.SelectedItem);
        Assert.Equal(1, resources.RefreshCalls);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task CreateUsesInputSnapshotAndPreservesSubsequentEdits()
    {
        var (vm, resources, client, _) = CreateFixture();
        vm.NewVolumeName = " data ";
        vm.NewVolumeLabels = "owner=first";
        var target = new VolumeInfo { Name = "other" };
        resources.VolumeItems.Add(target);
        vm.SelectedItem = target;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.CreateHandler = (_, _, _) => completion.Task;

        var pending = vm.CreateVolumeCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "create:data" }, client.Calls);
        Assert.Equal(new[] { "owner=first" }, client.LastLabels);
        Assert.True(client.LastToken.CanBeCanceled);
        vm.NewVolumeName = "next";
        vm.NewVolumeLabels = "owner=second";
        await vm.RemoveVolumeCommand.ExecuteAsync(null);
        await vm.CreateVolumeCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "create:data" }, client.Calls);
        completion.SetResult();
        await pending;

        Assert.Equal("next", vm.NewVolumeName);
        Assert.Equal("owner=second", vm.NewVolumeLabels);
        Assert.Equal(1, resources.RefreshCalls);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task BusyIsHeldUntilPostMutationRefreshFinishes()
    {
        var (vm, resources, client, dialog) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "new";
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        resources.Refresh = () => refresh.Task;
        var busyEvents = new List<bool>();
        vm.BusyChanged += (_, busy) => busyEvents.Add(busy);

        var pending = vm.CreateVolumeCommand.ExecuteAsync(null);
        Assert.True(vm.IsWorking);
        Assert.Equal(new[] { true }, busyEvents);
        await vm.RemoveVolumeCommand.ExecuteAsync(null);
        Assert.Equal(0, dialog.Calls);
        Assert.Equal(new[] { "create:new" }, client.Calls);

        refresh.SetResult();
        await pending;
        Assert.Equal(new[] { true, false }, busyEvents);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task BusyNotificationCannotReenterBeforeOrDuringRelease()
    {
        var (vm, resources, client, _) = CreateFixture();
        var target = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(target);
        vm.SelectedItem = target;
        vm.NewVolumeName = "new";
        var nestedTasks = new List<Task>();
        vm.BusyChanged += (_, _) => nestedTasks.Add(vm.CreateVolumeCommand.ExecuteAsync(null));

        await vm.RemoveVolumeCommand.ExecuteAsync(null);
        await Task.WhenAll(nestedTasks);

        Assert.Equal(new[] { "remove:data" }, client.Calls);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuccessfulMutationWithFailedRefreshReportsSuccessAndWarning(bool create)
    {
        var (vm, resources, client, _) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "data";
        resources.Refresh = () => Task.FromException(new InvalidOperationException("refresh failed"));
        var errors = new List<Exception>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        var statuses = new List<string>();
        var successes = 0;
        var busyEvents = new List<bool>();
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.NotifyRequested += (_, warning) => warnings.Add(warning);
        vm.StatusRequested += (_, status) => statuses.Add(status);
        vm.Succeeded += (_, _) => successes++;
        vm.BusyChanged += (_, busy) => busyEvents.Add(busy);

        if (create) await vm.CreateVolumeCommand.ExecuteAsync(null);
        else await vm.RemoveVolumeCommand.ExecuteAsync(null);

        Assert.Single(client.Calls);
        Assert.Equal(1, resources.RefreshCalls);
        Assert.Empty(errors);
        Assert.Equal(1, successes);
        Assert.Contains(statuses, s => s.Contains(create ? "已创建" : "已删除"));
        var warning = Assert.Single(warnings);
        Assert.Equal(InfoBarSeverity.Warning, warning.Severity);
        Assert.Contains(create ? "已创建" : "已删除", warning.Message);
        Assert.Contains("刷新卷列表失败", warning.Message);
        Assert.Contains("refresh failed", warning.Message);
        Assert.Equal(new[] { true, false }, busyEvents);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task SuccessfulMutationWithFailedLocalViewRefreshReportsWarning()
    {
        var (vm, resources, client, _) = CreateFixture();
        resources.VolumeItems.Add(new VolumeInfo { Name = "data" });
        vm.NewVolumeName = "new";
        vm.Items.CollectionChanged += (_, _) => throw new InvalidOperationException("view refresh failed");
        var errors = new List<Exception>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        var successes = 0;
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.NotifyRequested += (_, warning) => warnings.Add(warning);
        vm.Succeeded += (_, _) => successes++;

        await vm.CreateVolumeCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "create:new" }, client.Calls);
        Assert.Equal(1, successes);
        Assert.Equal(1, resources.RefreshCalls);
        Assert.Empty(errors);
        var warning = Assert.Single(warnings);
        Assert.Equal(InfoBarSeverity.Warning, warning.Severity);
        Assert.Contains("已创建，但刷新卷列表失败", warning.Message);
        Assert.Contains("view refresh failed", warning.Message);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailureInPostSuccessCallbackIsNotReportedAsMutationFailure(bool create)
    {
        var (vm, resources, client, _) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "data";
        vm.Succeeded += (_, _) => throw new InvalidOperationException("listener failed");
        var errors = new List<Exception>();
        var warnings = new List<(string Message, InfoBarSeverity Severity)>();
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.NotifyRequested += (_, warning) => warnings.Add(warning);

        if (create) await vm.CreateVolumeCommand.ExecuteAsync(null);
        else await vm.RemoveVolumeCommand.ExecuteAsync(null);

        Assert.Single(client.Calls);
        Assert.Equal(1, resources.RefreshCalls);
        Assert.Empty(errors);
        var warning = Assert.Single(warnings);
        Assert.Equal(InfoBarSeverity.Warning, warning.Severity);
        Assert.Contains(create ? "已创建" : "已删除", warning.Message);
        Assert.Contains("listener failed", warning.Message);
        Assert.False(vm.IsWorking);
    }

    [Fact]
    public async Task BusyIsReleasedEvenWhenWorkingPropertyNotificationThrows()
    {
        var (vm, _, _, _) = CreateFixture();
        vm.NewVolumeName = "data";
        var busyEvents = new List<bool>();
        vm.BusyChanged += (_, busy) => busyEvents.Add(busy);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.IsWorking) && !vm.IsWorking)
                throw new InvalidOperationException("listener failed");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => vm.CreateVolumeCommand.ExecuteAsync(null));

        Assert.Equal(new[] { true, false }, busyEvents);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkingNotificationFailureReleasesPublishedBusy(bool create)
    {
        var (vm, resources, client, dialog) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "data";
        var failure = new InvalidOperationException("listener failed");
        var busyEvents = new List<bool>();
        var errors = new List<Exception>();
        vm.BusyChanged += (_, busy) => { busyEvents.Add(busy); resources.IsBusy = busy; };
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.IsWorking) && vm.IsWorking)
                throw failure;
        };

        if (create) await vm.CreateVolumeCommand.ExecuteAsync(null);
        else await vm.RemoveVolumeCommand.ExecuteAsync(null);

        Assert.Same(failure, Assert.Single(errors));
        Assert.Empty(client.Calls);
        Assert.Equal(0, dialog.Calls);
        Assert.Equal(new[] { true, false }, busyEvents);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusyNotificationFailureReleasesPartiallyPublishedBusy(bool create)
    {
        var (vm, resources, client, dialog) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "data";
        var failure = new InvalidOperationException("busy listener failed");
        var busyEvents = new List<bool>();
        var errors = new List<Exception>();
        vm.BusyChanged += (_, busy) => { busyEvents.Add(busy); resources.IsBusy = busy; };
        vm.BusyChanged += (_, busy) => { if (busy) throw failure; };
        vm.ErrorRaised += (_, error) => errors.Add(error);

        if (create) await vm.CreateVolumeCommand.ExecuteAsync(null);
        else await vm.RemoveVolumeCommand.ExecuteAsync(null);

        Assert.Same(failure, Assert.Single(errors));
        Assert.Empty(client.Calls);
        Assert.Equal(0, dialog.Calls);
        Assert.Equal(new[] { true, false }, busyEvents);
        Assert.False(resources.IsBusy);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackendFailureReportsErrorAndReleasesBusy(bool create)
    {
        var (vm, resources, client, _) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "data";
        var failure = new InvalidOperationException("backend failed");
        client.CreateHandler = (_, _, _) => Task.FromException(failure);
        client.Remove = (_, _) => Task.FromException(failure);
        var errors = new List<Exception>();
        var busyEvents = new List<bool>();
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.BusyChanged += (_, busy) => busyEvents.Add(busy);

        if (create) await vm.CreateVolumeCommand.ExecuteAsync(null);
        else await vm.RemoveVolumeCommand.ExecuteAsync(null);

        Assert.Same(failure, Assert.Single(errors));
        Assert.Equal(1, resources.RefreshCalls);
        Assert.Equal(new[] { true, false }, busyEvents);
        Assert.False(vm.IsWorking);
        Assert.Same(volume, vm.SelectedItem);
    }

    [Fact]
    public async Task DialogFailureReportsErrorAndReleasesBusy()
    {
        var (vm, resources, client, dialog) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        var failure = new InvalidOperationException("dialog failed");
        dialog.Confirm = () => Task.FromException<bool>(failure);
        var errors = new List<Exception>();
        var busyEvents = new List<bool>();
        vm.ErrorRaised += (_, error) => errors.Add(error);
        vm.BusyChanged += (_, busy) => busyEvents.Add(busy);

        await vm.RemoveVolumeCommand.ExecuteAsync(null);

        Assert.Same(failure, Assert.Single(errors));
        Assert.Empty(client.Calls);
        Assert.Equal(new[] { true, false }, busyEvents);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingObserverOnWorkingResetCannotStrandBusyOrHideFirstFailure(bool create)
    {
        var (vm, resources, client, _) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "data";
        client.CreateHandler = (_, _, _) => { vm.NewVolumeName = "next"; return Task.CompletedTask; };
        var first = new InvalidOperationException("working changing failed");
        var second = new InvalidOperationException("release observer failed");
        var throwChanging = true;
        var throwRelease = true;
        var busy = new List<bool>();
        vm.PropertyChanging += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsWorking) && vm.IsWorking && throwChanging)
            {
                throwChanging = false;
                throw first;
            }
        };
        vm.BusyChanged += (_, value) => { if (!value && throwRelease) throw second; };
        vm.BusyChanged += (_, value) => { busy.Add(value); resources.IsBusy = value; vm.SetGlobalBusy(value); };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            create ? vm.CreateVolumeCommand.ExecuteAsync(null) : vm.RemoveVolumeCommand.ExecuteAsync(null));

        Assert.Same(first, exception);
        Assert.Equal(new[] { true, false }, busy);
        Assert.False(vm.IsWorking);
        Assert.False(resources.IsBusy);
        Assert.True(vm.CanCreate);
        Assert.True(client.LastToken.CanBeCanceled);
        Assert.Throws<ObjectDisposedException>(() => { _ = client.LastToken.WaitHandle; });

        throwRelease = false;
        if (!create) vm.SelectedItem = volume;
        if (create) await vm.CreateVolumeCommand.ExecuteAsync(null);
        else await vm.RemoveVolumeCommand.ExecuteAsync(null);
        Assert.Equal(2, client.Calls.Count);
        Assert.False(vm.IsWorking);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MutationUiObserverFailureStillRefreshesAndReportsCompletion(bool create)
    {
        var (vm, resources, client, _) = CreateFixture();
        var volume = new VolumeInfo { Name = "data" };
        resources.VolumeItems.Add(volume);
        vm.SelectedItem = volume;
        vm.NewVolumeName = "data";
        var failure = new InvalidOperationException("update observer failed");
        var once = true;
        vm.PropertyChanging += (_, e) =>
        {
            if (once && e.PropertyName == (create ? nameof(vm.NewVolumeName) : nameof(vm.SelectedItem)))
            {
                once = false;
                throw failure;
            }
        };
        var errors = new List<Exception>();
        var warnings = new List<string>();
        vm.ErrorRaised += (_, e) => errors.Add(e);
        vm.NotifyRequested += (_, e) => warnings.Add(e.Message);

        if (create) await vm.CreateVolumeCommand.ExecuteAsync(null);
        else await vm.RemoveVolumeCommand.ExecuteAsync(null);

        Assert.Single(client.Calls);
        Assert.Equal(1, resources.RefreshCalls);
        Assert.Empty(errors);
        Assert.Contains(create ? "已创建" : "已删除", Assert.Single(warnings));
        Assert.Contains(failure.Message, warnings[0]);
    }

    [Fact]
    public async Task BackendAndRefreshFailuresAreReportedSeparatelyEvenIfReporterThrows()
    {
        var (vm, resources, client, _) = CreateFixture();
        vm.NewVolumeName = "data";
        var operationError = new InvalidOperationException("backend failed");
        var reporterError = new InvalidOperationException("error reporter failed");
        client.CreateHandler = (_, _, _) => Task.FromException(operationError);
        resources.Refresh = () => Task.FromException(new InvalidOperationException("refresh failed"));
        var warnings = new List<string>();
        vm.ErrorRaised += (_, e) => { Assert.Same(operationError, e); throw reporterError; };
        vm.NotifyRequested += (_, e) => warnings.Add(e.Message);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => vm.CreateVolumeCommand.ExecuteAsync(null));

        Assert.Same(reporterError, thrown);
        Assert.Equal(1, resources.RefreshCalls);
        Assert.Contains("刷新卷列表失败", Assert.Single(warnings));
        Assert.False(vm.IsWorking);
    }

    private static (VolumesViewModel Vm, VolumeTestResources Resources, VolumeTestClientProxy Client, VolumeTestDialog Dialog) CreateFixture()
    {
        var resources = new VolumeTestResources();
        var client = DispatchProxy.Create<IWslcClient, VolumeTestClientProxy>();
        var dialog = new VolumeTestDialog();
        return (new VolumesViewModel(resources, client, dialog), resources, (VolumeTestClientProxy)client, dialog);
    }
}

// DispatchProxy 避免测试为与卷无关的 IWslcClient 成员维护大量空实现。
public class VolumeTestClientProxy : DispatchProxy
{
    public List<string> Calls { get; } = new();
    public IReadOnlyList<string> LastLabels { get; private set; } = Array.Empty<string>();
    public CancellationToken LastToken { get; private set; }
    public Func<string, IReadOnlyList<string>, CancellationToken, Task> CreateHandler { get; set; } = (_, _, _) => Task.CompletedTask;
    public Func<string, CancellationToken, Task> Remove { get; set; } = (_, _) => Task.CompletedTask;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = (string)args![0]!;
        switch (targetMethod?.Name)
        {
            case nameof(IWslcClient.CreateVolumeAsync):
                Calls.Add($"create:{name}");
                LastLabels = ((IEnumerable<string>)args[1]!).ToArray();
                LastToken = (CancellationToken)args[2]!;
                return CreateHandler(name, LastLabels, LastToken);
            case nameof(IWslcClient.RemoveVolumeAsync):
                Calls.Add($"remove:{name}");
                LastToken = (CancellationToken)args[1]!;
                return Remove(name, LastToken);
            case nameof(IWslcClient.CreateNetworkAsync):
                Calls.Add($"create-network:{name}");
                return Task.CompletedTask;
            default:
                throw new NotSupportedException($"Unexpected client call: {targetMethod?.Name}");
        }
    }
}

public class VolumeTestResources : IResourceAccess
{
    public bool IsBusy { get; set; }
    public List<VolumeInfo> VolumeItems { get; } = new();
    public List<ContainerInfo> ContainerItems { get; } = new();
    public IReadOnlyList<VolumeInfo> Volumes => VolumeItems;
    public IReadOnlyList<ContainerInfo> Containers => ContainerItems;
    public IReadOnlyList<ImageInfo> Images => Array.Empty<ImageInfo>();
    public IReadOnlyList<NetworkInfo> Networks => Array.Empty<NetworkInfo>();
    public IReadOnlyList<StatInfo> Stats => Array.Empty<StatInfo>();
    public int RefreshCalls { get; private set; }
    public Func<Task> Refresh { get; set; } = () => Task.CompletedTask;
    public Task RefreshVolumesAsync() { RefreshCalls++; return Refresh(); }
    public Task RefreshContainersAsync() => throw new NotSupportedException();
    public Task RefreshImagesAsync() => throw new NotSupportedException();
    public Task RefreshNetworksAsync() => throw new NotSupportedException();
    public Task RefreshStatsAsync() => throw new NotSupportedException();
}

public class VolumeTestDialog : IDialogService
{
    public int Calls { get; private set; }
    public Action? OnConfirm { get; set; }
    public Func<Task<bool>> Confirm { get; set; } = () => Task.FromResult(true);

    public Task<bool> ConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null)
    {
        Calls++;
        OnConfirm?.Invoke();
        return Confirm();
    }
}
