using System.Reflection;
using Microsoft.UI.Xaml.Controls;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

/// <summary>Exercises uncertain mutation outcomes against a controlled, changing backend.</summary>
public class ContainerMutationFailureRefreshTests
{
    private const string OriginalId = "0123456789ab";
    private const string ReplacementId = "abcdef012345";
    private const string OperationFailure = "模拟容器操作异常";

    public static IEnumerable<object[]> MutationCases()
    {
        foreach (var (operation, label, bulk) in new[]
        {
            (nameof(IWslcClient.StartAsync), "启动", false),
            (nameof(IWslcClient.StopAsync), "停止", false),
            (nameof(IWslcClient.RestartAsync), "重启", false),
            (nameof(IWslcClient.DeleteContainerAsync), "删除", false),
            (nameof(IWslcClient.StartAsync), "启动", true),
            (nameof(IWslcClient.StopAsync), "停止", true),
            (nameof(IWslcClient.DeleteContainerAsync), "删除", true),
        })
        foreach (var canceled in new[] { false, true })
        foreach (var failureStage in new[] { "none", "containers", "volumes", "stats" })
            yield return new object[] { operation, label, bulk, canceled, failureStage };
    }

    [Theory]
    [MemberData(nameof(MutationCases))]
    public void FailedOrCanceledMutationRefreshesChangedBackendAndReportsBothFailures(
        string operation, string label, bool bulk, bool canceled, string failureStage)
    {
        WithoutSynchronizationContext(() =>
        {
            using var fixture = new Fixture(operation, bulk);
            fixture.Backend.RefreshFailureStage = failureStage;
            Assert.Equal(OriginalId, Assert.Single(fixture.Backend.Snapshot).Id);

            // The fake replaces the backend instance as soon as it receives the mutation,
            // but does not complete that mutation until the test chooses its outcome.
            var work = Execute(fixture.Vm, operation, bulk);
            var call = Assert.Single(fixture.Backend.Mutations);
            Assert.Equal(operation, call.Method);
            Assert.Equal(OriginalId, call.Id);
            Assert.True(call.Token.CanBeCanceled);
            Assert.False(work.IsCompleted);
            Assert.Empty(fixture.Backend.Refreshes);
            Assert.Equal(ReplacementId, Assert.Single(fixture.Backend.Snapshot).Id);

            if (canceled)
            {
                // The current VM exposes no public cancel command for these operations.
                // Cancel its real operation CTS, rather than returning an unrelated
                // canceled task, so reuse of the canceled token for refresh is detectable.
                var field = typeof(MainViewModel).GetField("_opCts", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(field);
                var source = Assert.IsType<CancellationTokenSource>(field!.GetValue(fixture.Vm));
                Assert.Equal(call.Token, source.Token);
                source.Cancel();
                Assert.True(call.Token.IsCancellationRequested);
                fixture.Backend.Completion.SetCanceled(call.Token);
            }
            else
            {
                fixture.Backend.Completion.SetException(new InvalidOperationException(OperationFailure));
            }
            work.GetAwaiter().GetResult();

            var containerRead = Assert.Single(fixture.Backend.Refreshes, r => r.Method == nameof(IWslcClient.ListContainersAsync));
            Assert.NotEqual(call.Token, containerRead.Token);
            Assert.All(fixture.Backend.Refreshes, refresh =>
            {
                Assert.NotEqual(call.Token, refresh.Token);
                Assert.False(refresh.Token.IsCancellationRequested);
            });
            Assert.False(fixture.Vm.IsBusy);
            Assert.False(((IResourceAccess)fixture.Vm).IsBusy);

            // A failed container-list read cannot prove which instance exists. When the
            // list succeeded, however, even a later volume/stats refresh failure must
            // not retain the old selected object or name-based bulk selection.
            if (failureStage != "containers")
            {
                var replacement = Assert.Single(fixture.Vm.Containers);
                Assert.Equal(ReplacementId, replacement.Id);
                Assert.NotSame(fixture.Original, replacement);
                Assert.DoesNotContain(fixture.Original, fixture.Vm.FilteredContainers);
                Assert.Contains(replacement, fixture.Vm.FilteredContainers);
                Assert.Null(fixture.Vm.SelectedContainer);
                Assert.DoesNotContain("web", fixture.Vm.SelectedNames);
                Assert.False(fixture.Vm.CanActOnContainer);
            }
            else
            {
                // A failed list read leaves the last known snapshot in place; the
                // separate refresh warning tells the user it may now be stale.
                Assert.Same(fixture.Original, Assert.Single(fixture.Vm.Containers));
                Assert.Same(fixture.Original, fixture.Vm.SelectedContainer);
                Assert.Contains("web", fixture.Vm.SelectedNames);
            }

            AssertOutcome(fixture.Vm, label, bulk, canceled, failureStage);
        });
    }

    [Theory]
    [InlineData(nameof(IWslcClient.DeleteContainerAsync), false)]
    [InlineData(nameof(IWslcClient.StartAsync), true)]
    [InlineData(nameof(IWslcClient.StopAsync), true)]
    [InlineData(nameof(IWslcClient.DeleteContainerAsync), true)]
    public void DecliningConfirmationDoesNotCallMutationOrRefresh(string operation, bool bulk)
    {
        WithoutSynchronizationContext(() =>
        {
            using var fixture = new Fixture(operation, bulk, confirmation: false);
            Execute(fixture.Vm, operation, bulk).GetAwaiter().GetResult();

            Assert.Equal(1, fixture.Dialogs.Calls);
            Assert.Empty(fixture.Backend.Mutations);
            Assert.Empty(fixture.Backend.Refreshes);
            Assert.Equal(OriginalId, Assert.Single(fixture.Backend.Snapshot).Id);
            Assert.Same(fixture.Original, Assert.Single(fixture.Vm.Containers));
            Assert.Same(fixture.Original, fixture.Vm.SelectedContainer);
            Assert.False(fixture.Vm.IsBusy);
            Assert.False(((IResourceAccess)fixture.Vm).IsBusy);
        });
    }

    private static void AssertOutcome(MainViewModel vm, string label, bool bulk, bool canceled, string failureStage)
    {
        var refreshFailed = failureStage != "none";
        if (bulk)
        {
            Assert.Contains($"{label}：成功 0", vm.Status);
            Assert.Contains(canceled ? "失败 0" : "失败 1", vm.Status);
            if (canceled) Assert.Contains("取消或未处理 1", vm.Status);
        }
        else
        {
            Assert.Contains(canceled ? "已取消" : "错误", vm.Status);
        }

        if (refreshFailed)
        {
            Assert.Contains("刷新失败", vm.Status);
            Assert.Contains($"模拟{failureStage}刷新异常", vm.InfoMessage);
            Assert.Contains("刷新失败", vm.InfoMessage);
            Assert.True(vm.IsInfoBarOpen);
            Assert.NotEqual(InfoBarSeverity.Informational, vm.InfoSeverity);
        }
        else
        {
            Assert.DoesNotContain("刷新失败", vm.Status);
        }

        if (!canceled)
        {
            Assert.Contains(OperationFailure, vm.InfoMessage);
            Assert.True(vm.IsInfoBarOpen);
        }
        else if (!bulk || refreshFailed)
        {
            Assert.Contains("取消", vm.InfoMessage);
        }
        Assert.DoesNotContain("操作已成功", vm.InfoMessage);
    }

    private static Task Execute(MainViewModel vm, string operation, bool bulk) => (operation, bulk) switch
    {
        (nameof(IWslcClient.StartAsync), false) => vm.StartCommand.ExecuteAsync(null),
        (nameof(IWslcClient.StopAsync), false) => vm.StopCommand.ExecuteAsync(null),
        (nameof(IWslcClient.RestartAsync), false) => vm.RestartCommand.ExecuteAsync(null),
        (nameof(IWslcClient.DeleteContainerAsync), false) => vm.DeleteContainerCommand.ExecuteAsync(null),
        (nameof(IWslcClient.StartAsync), true) => vm.BulkStartCommand.ExecuteAsync(null),
        (nameof(IWslcClient.StopAsync), true) => vm.BulkStopCommand.ExecuteAsync(null),
        (nameof(IWslcClient.DeleteContainerAsync), true) => vm.BulkDeleteCommand.ExecuteAsync(null),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    private static ContainerInfo Container(string id, string status) =>
        new() { Name = "web", Id = id, Status = status };

    private static void WithoutSynchronizationContext(Action test)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { test(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private sealed class Fixture : IDisposable
    {
        public MainViewModel Vm { get; }
        public MutationClientProxy Backend { get; }
        public ConfirmationDialog Dialogs { get; }
        public ContainerInfo Original { get; }

        public Fixture(string operation, bool bulk, bool confirmation = true)
        {
            var client = DispatchProxy.Create<IWslcClient, MutationClientProxy>();
            Backend = (MutationClientProxy)client;
            Dialogs = new ConfirmationDialog(confirmation);
            Vm = new MainViewModel(client, Dialogs);
            var status = operation == nameof(IWslcClient.StartAsync) ? "Exited" : "Running";
            Backend.Snapshot = new[] { Container(OriginalId, status) };
            Vm.UpdateContainersInPlace(Backend.Snapshot);
            Original = Assert.Single(Vm.Containers);
            Original.MountsLoaded = true;
            Vm.SelectedContainer = Original;
            if (bulk) Vm.IsSelectMode = true;
            Vm.SetBulkSelection(new[] { "web" });
        }

        public void Dispose() => Vm.Dispose();
    }

    private sealed class ConfirmationDialog(bool result) : IDialogService
    {
        public int Calls { get; private set; }

        public Task<bool> ConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    public class MutationClientProxy : DispatchProxy
    {
        public List<(string Method, string Id, CancellationToken Token)> Mutations { get; } = new();
        public List<(string Method, CancellationToken Token)> Refreshes { get; } = new();
        public TaskCompletionSource Completion { get; } = new();
        public string RefreshFailureStage { get; set; } = "none";
        public IReadOnlyList<ContainerInfo> Snapshot { get; set; } = Array.Empty<ContainerInfo>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod!.Name;
            var input = args!;
            if (method is nameof(IWslcClient.StartAsync) or nameof(IWslcClient.StopAsync) or
                nameof(IWslcClient.RestartAsync) or nameof(IWslcClient.DeleteContainerAsync))
            {
                Mutations.Add((method, (string)input[0]!, (CancellationToken)input[1]!));
                Snapshot = new[] { Container(ReplacementId, "Running") };
                return Completion.Task;
            }

            var token = (CancellationToken)input[0]!;
            Refreshes.Add((method, token));
            token.ThrowIfCancellationRequested();
            if (method == nameof(IWslcClient.ListContainersAsync))
                return RefreshFailureStage == "containers"
                    ? Task.FromException<IReadOnlyList<ContainerInfo>>(RefreshFailure("containers"))
                    : Task.FromResult(Snapshot);
            if (method == nameof(IWslcClient.ListVolumesAsync))
                return RefreshFailureStage == "volumes"
                    ? Task.FromException<IReadOnlyList<VolumeInfo>>(RefreshFailure("volumes"))
                    : Task.FromResult<IReadOnlyList<VolumeInfo>>(Array.Empty<VolumeInfo>());
            if (method == nameof(IWslcClient.GetStatsAsync))
                return RefreshFailureStage == "stats"
                    ? Task.FromException<IReadOnlyList<StatInfo>>(RefreshFailure("stats"))
                    : Task.FromResult<IReadOnlyList<StatInfo>>(Array.Empty<StatInfo>());
            throw new InvalidOperationException($"Unexpected backend call: {method}");
        }

        private static Exception RefreshFailure(string stage) => new InvalidOperationException($"模拟{stage}刷新异常");
    }
}
