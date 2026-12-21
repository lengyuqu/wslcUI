using System.Reflection;
using Microsoft.UI.Xaml.Controls;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

public class ContainerBulkRefreshFailureTests
{
    private const string GoodId = "0123456789ab";
    private const string FailedId = "abcdef012345";
    private const string StaleId = "fedcba987654";
    private const string ReplacementId = "aaaaaaaaaaaa";
    private const string IneligibleId = "bbbbbbbbbbbb";
    private const string CanceledId = "111111111111";
    private const string PendingId = "222222222222";

    [Theory]
    [InlineData(nameof(IWslcClient.StartAsync), "启动", "Exited", 2)]
    [InlineData(nameof(IWslcClient.StopAsync), "停止", "Running", 2)]
    [InlineData(nameof(IWslcClient.DeleteContainerAsync), "删除", "Running", 1)]
    public void PartialSuccessAndRefreshFailureKeepItemFailureAndSkippedCounts(
        string operation, string label, string status, int skipped)
    {
        WithoutSynchronizationContext(() =>
        {
            var client = DispatchProxy.Create<IWslcClient, BulkClientProxy>();
            var backend = (BulkClientProxy)client;
            using var vm = new MainViewModel(client);
            var items = new List<ContainerInfo>
            {
                Container("good", GoodId, status),
                Container("failed", FailedId, status),
                Container("stale", StaleId, status),
            };
            if (operation != nameof(IWslcClient.DeleteContainerAsync))
                items.Add(Container("ineligible", IneligibleId, status == "Running" ? "Exited" : "Running"));
            vm.UpdateContainersInPlace(items);
            var names = items.Select(item => item.Name).ToArray();
            vm.IsSelectMode = true;
            vm.SetBulkSelection(names);
            var stale = vm.Containers.Single(item => item.Name == "stale");

            backend.OperationHandler = (_, id, _) =>
            {
                if (id == GoodId) stale.Id = ReplacementId;
                return id == FailedId
                    ? Task.FromException(new InvalidOperationException("操作被拒绝"))
                    : Task.CompletedTask;
            };

            Execute(vm, operation);

            Assert.Equal(new[] { GoodId, FailedId }, backend.Calls.Select(call => call.Id).ToArray());
            Assert.All(backend.Calls, call => Assert.Equal(operation, call.Method));
            AssertResult(vm, backend, label, $"{label}：成功 1，失败 1，跳过 {skipped}，刷新失败");
            Assert.True(vm.IsSelectMode);
            Assert.True(vm.SelectedNames.SetEquals(names));
        });
    }

    [Theory]
    [InlineData(nameof(IWslcClient.StartAsync), "启动", "Exited")]
    [InlineData(nameof(IWslcClient.StopAsync), "停止", "Running")]
    [InlineData(nameof(IWslcClient.DeleteContainerAsync), "删除", "Running")]
    public void CanceledTargetAndRemainingTargetStayReportedWhenRefreshAlsoFails(
        string operation, string label, string status)
    {
        WithoutSynchronizationContext(() =>
        {
            var client = DispatchProxy.Create<IWslcClient, BulkClientProxy>();
            var backend = (BulkClientProxy)client;
            using var vm = new MainViewModel(client);
            var items = new[]
            {
                Container("good", GoodId, status),
                Container("failed", FailedId, status),
                Container("stale", StaleId, status),
                Container("canceled", CanceledId, status),
                Container("pending", PendingId, status),
            };
            vm.UpdateContainersInPlace(items);
            vm.SetBulkSelection(items.Select(item => item.Name));
            var stale = vm.Containers.Single(item => item.Name == "stale");

            backend.OperationHandler = (_, id, _) =>
            {
                if (id == GoodId) stale.Id = ReplacementId;
                if (id == FailedId) return Task.FromException(new InvalidOperationException("操作被拒绝"));
                if (id == CanceledId) return Task.FromCanceled(new CancellationToken(canceled: true));
                return Task.CompletedTask;
            };

            Execute(vm, operation);

            Assert.Equal(new[] { GoodId, FailedId, CanceledId }, backend.Calls.Select(call => call.Id).ToArray());
            Assert.All(backend.Calls, call => Assert.Equal(operation, call.Method));
            AssertResult(vm, backend, label,
                $"{label}：成功 1，失败 1，跳过 1，取消或未处理 2，刷新失败");
        });
    }

    private static void AssertResult(MainViewModel vm, BulkClientProxy backend, string label, string expectedStatus)
    {
        Assert.Equal(CancellationToken.None, Assert.Single(backend.RefreshTokens));
        Assert.Equal(expectedStatus, vm.Status);
        Assert.StartsWith(expectedStatus + "\n", vm.InfoMessage);
        Assert.Contains($"{label}失败：\nfailed：操作被拒绝", vm.InfoMessage);
        Assert.Contains("刷新失败：容器列表连接失败。请手动刷新。", vm.InfoMessage);
        Assert.Equal(InfoBarSeverity.Warning, vm.InfoSeverity);
        Assert.True(vm.IsInfoBarOpen);
        Assert.False(vm.IsBusy);
        Assert.False(((IResourceAccess)vm).IsBusy);
    }

    private static ContainerInfo Container(string name, string id, string status) =>
        new() { Name = name, Id = id, Status = status };

    private static void Execute(MainViewModel vm, string operation)
    {
        var task = operation switch
        {
            nameof(IWslcClient.StartAsync) => vm.BulkStartCommand.ExecuteAsync(null),
            nameof(IWslcClient.StopAsync) => vm.BulkStopCommand.ExecuteAsync(null),
            nameof(IWslcClient.DeleteContainerAsync) => vm.BulkDeleteCommand.ExecuteAsync(null),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        task.GetAwaiter().GetResult();
    }

    private static void WithoutSynchronizationContext(Action test)
    {
        var original = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { test(); }
        finally { SynchronizationContext.SetSynchronizationContext(original); }
    }

    public class BulkClientProxy : DispatchProxy
    {
        public Func<string, string, CancellationToken, Task>? OperationHandler { get; set; }
        public List<(string Method, string Id)> Calls { get; } = new();
        public List<CancellationToken> RefreshTokens { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod!.Name;
            var input = args!;
            if (method is nameof(IWslcClient.StartAsync) or nameof(IWslcClient.StopAsync) or nameof(IWslcClient.DeleteContainerAsync))
            {
                var id = (string)input[0]!;
                var token = (CancellationToken)input[1]!;
                Calls.Add((method, id));
                return OperationHandler!(method, id, token);
            }
            if (method == nameof(IWslcClient.ListContainersAsync))
            {
                RefreshTokens.Add((CancellationToken)input[0]!);
                return Task.FromException<IReadOnlyList<ContainerInfo>>(
                    new InvalidOperationException("容器列表连接失败"));
            }
            throw new InvalidOperationException($"Unexpected backend call: {method}");
        }
    }
}
