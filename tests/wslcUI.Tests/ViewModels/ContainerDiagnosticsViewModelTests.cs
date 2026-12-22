using System.Reflection;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

/// <summary>v1.9.0 容器诊断 ViewModel：状态、刷新、共享 inspect、身份竞态与隐私。</summary>
public class ContainerDiagnosticsViewModelTests
{
    private const string IdA = "0123456789ab";
    private const string IdB = "abcdef012345";
    private const string IdC = "fedcba987654";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    public interface ITestDiagnosticsBackend : IWslcClient, IContainerDiagnosticsClient { }

    public sealed record PendingDiagnostic(
        string Query, CancellationToken Token, TaskCompletionSource<ContainerInspectSnapshot> Completion);

    public class DiagnosticsProxy : DispatchProxy
    {
        public List<ContainerInfo> Containers { get; set; } = new();
        public Func<CancellationToken, Task<IReadOnlyList<ContainerInfo>>>? ListHandler { get; set; }
        public int ListCalls { get; private set; }
        public List<PendingDiagnostic> Diagnostics { get; } = new();
        private readonly FakeWslcClient _fallback = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod!;
            var input = args ?? Array.Empty<object?>();
            if (method.Name == nameof(IWslcClient.ListContainersAsync))
            {
                ListCalls++;
                if (ListHandler is not null)
                    return ListHandler(input.Length > 0 ? (CancellationToken)input[0]! : CancellationToken.None);
                return Task.FromResult<IReadOnlyList<ContainerInfo>>(Containers.ToList());
            }
            if (method.Name == nameof(IContainerDiagnosticsClient.InspectContainerDetailsAsync))
            {
                var query = (string)input[0]!;
                var token = input.Length > 1 ? (CancellationToken)input[1]! : CancellationToken.None;
                var pending = new PendingDiagnostic(query, token,
                    new TaskCompletionSource<ContainerInspectSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously));
                Diagnostics.Add(pending);
                return pending.Completion.Task;
            }
            try { return method.Invoke(_fallback, args); }
            catch (TargetInvocationException ex) when (ex.InnerException is not null) { throw ex.InnerException; }
        }
    }

    private static (ContainerDiagnosticsViewModel Vm, DiagnosticsProxy Proxy) CreateProxy()
    {
        var client = DispatchProxy.Create<ITestDiagnosticsBackend, DiagnosticsProxy>();
        var proxy = (DiagnosticsProxy)client;
        return (new ContainerDiagnosticsViewModel(client), proxy);
    }

    private static ContainerInfo Container(string name, string id, string status = "Running") =>
        new() { Name = name, Id = id, Status = status };

    private static ContainerInspectSnapshot Snapshot(
        string id, string name, ContainerDiagnosticsState state = ContainerDiagnosticsState.Success,
        bool running = true, int exitCode = 0, ContainerHealthStatus health = ContainerHealthStatus.Healthy,
        string? image = "synthetic:latest", bool mountsAvailable = true,
        ContainerMount[]? mounts = null)
    {
        var list = mounts ?? new[] { new ContainerMount { Name = "data", Destination = "/data", Source = "data", Type = "volume", ReadWrite = true } };
        var parsed = state == ContainerDiagnosticsState.NotConfigured && health == ContainerHealthStatus.Healthy
            ? ContainerHealthStatus.NotConfigured
            : health;
        var d = new ContainerDiagnosticsSnapshot
        {
            TargetId = id,
            TargetName = name,
            InspectId = id,
            InspectName = name,
            IsRunning = running,
            StateStatus = running ? "running" : "exited",
            ExitCodeAvailability = DiagnosticFieldAvailability.Available,
            ExitCode = exitCode,
            StartedAtAvailability = DiagnosticFieldAvailability.Available,
            StartedAt = new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.FromHours(8)),
            FinishedAtAvailability = running ? DiagnosticFieldAvailability.Unavailable : DiagnosticFieldAvailability.Available,
            FinishedAt = running ? null : new DateTimeOffset(2026, 12, 22, 11, 0, 0, TimeSpan.FromHours(8)),
            RestartCountAvailability = DiagnosticFieldAvailability.Available,
            RestartCount = exitCode == 0 ? 0 : 2,
            HealthStatus = parsed,
            LastHealthExitCode = parsed == ContainerHealthStatus.Unhealthy ? 1 : 0,
            LastHealthCheckedAt = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.FromHours(8)),
            HealthFailingStreak = parsed == ContainerHealthStatus.Unhealthy ? 2 : 0,
            Image = image,
            NetworksAvailable = true,
            Networks = new[] { new ContainerNetworkSummary { Name = "bridge", IpAddress = "172.18.0.2" } },
            NetworkMode = "bridge",
            PortsAvailable = true,
            Ports = new[] { new ContainerPortSummary { ContainerPort = "80/tcp", HostIp = "127.0.0.1", HostPort = "8080" } },
            MountsAvailable = mountsAvailable,
            Mounts = mountsAvailable ? list : Array.Empty<ContainerMount>(),
            MountSummaries = mountsAvailable ? ContainerInspectParser.BuildMountSummaries(list) : Array.Empty<string>(),
            ResourceConfigAvailable = true,
            ResourceLimitLines = new[] { "内存限制：512 MiB", "CPU 限制：1.5 核" },
            MissingFields = state == ContainerDiagnosticsState.Partial ? new[] { "FinishedAt" } : Array.Empty<string>(),
            InvalidFields = Array.Empty<string>(),
            Notes = state == ContainerDiagnosticsState.Partial
                ? new[] { "部分字段类型或取值无效，已忽略，未据此猜测状态。" }
                : Array.Empty<string>(),
            HasRecognizedFields = true,
            ParsedState = state,
        };
        return new ContainerInspectSnapshot { Diagnostics = d };
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, double seconds = 5)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("等待超时：" + what);
    }

    private static void AssertNoSensitiveText(ContainerDiagnosticsViewModel vm, params string[] sentinels)
    {
        var strings = typeof(ContainerDiagnosticsViewModel)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string) && p.GetIndexParameters().Length == 0)
            .Select(p => p.GetValue(vm) as string ?? "");
        var all = string.Join("\n", strings);
        foreach (var sentinel in sentinels)
            Assert.DoesNotContain(sentinel, all);
    }

    [Fact]
    public async Task FakeScenarios_ExposeDistinctDiagnosticStatesAndSafeTexts()
    {
        var client = new FakeWslcClient();
        var containers = await client.ListContainersAsync();
        var web = containers.Single(c => c.Name == "web");
        using var vm = new ContainerDiagnosticsViewModel(client);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.HealthyRunning);
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
        Assert.Equal("诊断可用", vm.StateTitle);
        Assert.Equal("健康", vm.HealthStatusText);
        Assert.Equal("运行中", vm.SummaryStatusText);
        Assert.Equal("运行中（尚未退出）", vm.ExitCodeText);
        Assert.Equal("运行中（尚未结束）", vm.FinishedAtText);
        Assert.Equal("0", vm.RestartCountText);
        Assert.Equal("nginx:latest", vm.ImageText);
        Assert.Contains("bridge", vm.NetworksText);
        Assert.Contains("127.0.0.1:8080 → 80/tcp", vm.PortsText);
        Assert.Contains("卷 web-data", vm.MountsText);
        Assert.Contains("内存限制：512 MiB", vm.ResourceLimitsText);
        Assert.True(vm.HasCollectedAt);
        Assert.NotEqual("尚未采集", vm.CollectedAtText);
        Assert.False(vm.ShowSuggestions);
        Assert.Equal(1, client.DiagnosticCalls);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.UnhealthyRunning);
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
        Assert.Equal("不健康", vm.HealthStatusText);
        Assert.Contains("退出码 1", vm.HealthSummaryText);
        Assert.Contains("失败", vm.HealthSummaryText);
        Assert.Contains("输出原文已隐藏", vm.HealthSummaryText);
        Assert.True(vm.ShowSuggestions);
        Assert.Contains("不代表已确认根因", vm.SuggestionsText);
        Assert.Contains("查看日志", vm.SuggestionsText);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.Starting);
        await vm.OpenTargetAsync(web);
        Assert.Equal("检查中", vm.HealthStatusText);
        Assert.Contains("暂无最近检查记录", vm.HealthSummaryText);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.NoHealthCheck);
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.NotConfigured, vm.State);
        Assert.Equal("未配置健康检查", vm.StateTitle);
        Assert.Equal("未配置健康检查", vm.HealthStatusText);
        Assert.Contains("未配置健康检查", vm.HealthSummaryText);
        Assert.True(vm.HasSnapshot);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.StoppedClean);
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.NotConfigured, vm.State);
        Assert.Equal("已停止（正常退出）", vm.SummaryStatusText);
        Assert.Equal("0", vm.ExitCodeText);
        Assert.NotEqual("不可用", vm.FinishedAtText);
        Assert.True(vm.HasSnapshot);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.AbnormalExit);
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
        Assert.Equal("异常退出（退出码 137）", vm.SummaryStatusText);
        Assert.Equal("137", vm.ExitCodeText);
        Assert.Equal("2", vm.RestartCountText);
        Assert.Equal("不健康", vm.HealthStatusText);
        Assert.True(vm.ShowSuggestions);
        Assert.Contains("非零退出码", vm.SuggestionsText);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.MissingFields);
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.Partial, vm.State);
        Assert.True(vm.HasSnapshot);
        Assert.Equal("不可用", vm.ImageText);
        Assert.Equal("不可用", vm.NetworksText);
        Assert.Equal("不可用", vm.PortsText);
        Assert.Equal("不可用", vm.MountsText);
        Assert.Equal("不可用", vm.ResourceLimitsText);
        Assert.True(vm.HasPartialNotice);
        Assert.Contains("不可用字段", vm.PartialNotice);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.PartialFailure);
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.Partial, vm.State);
        Assert.Equal("137", vm.ExitCodeText);
        Assert.Equal("数据无效", vm.FinishedAtText);
        Assert.Equal("数据无效", vm.RestartCountText);
        Assert.Equal("不可用", vm.HealthStatusText);
        Assert.Equal("不可用", vm.PortsText);
        Assert.Contains("bridge", vm.NetworksText);
        Assert.Contains("无效字段", vm.PartialNotice);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.QueryFailed);
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.QueryFailed, vm.State);
        Assert.Null(vm.Snapshot);
        Assert.False(vm.HasSnapshot);
        Assert.Equal("不可用", vm.ExitCodeText);
        Assert.Equal("尚未采集", vm.CollectedAtText);
        Assert.True(vm.CanRefresh);
        Assert.True(vm.HasRelatedTarget);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.Unsupported);
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.Unsupported, vm.State);
        Assert.Null(vm.Snapshot);
        Assert.False(vm.CanRefresh);
        Assert.True(vm.HasRelatedTarget);
    }

    [Fact]
    public async Task ManualRefresh_ClearsOldValuesWhileLoading_ThenRecoversFromFailure()
    {
        var client = new FakeWslcClient();
        var web = (await client.ListContainersAsync()).Single(c => c.Name == "web");
        using var vm = new ContainerDiagnosticsViewModel(client, () => new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.FromHours(8)));
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
        Assert.Equal("2026-12-22 12:00:00 +08:00", vm.CollectedAtText);
        Assert.Equal(1, client.DiagnosticCalls);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DiagnosticGate = gate;
        client.FailNextDiagnostic = true;
        var refreshTask = vm.RefreshAsync();
        Assert.Equal(ContainerDiagnosticsState.Loading, vm.State);
        Assert.Null(vm.Snapshot);
        Assert.False(vm.HasSnapshot);
        Assert.Equal("尚未采集", vm.CollectedAtText);
        Assert.Equal("不可用", vm.ExitCodeText);
        Assert.Equal("不可用", vm.HealthStatusText);
        gate.TrySetResult(true);
        await refreshTask.WaitAsync(Timeout);
        Assert.Equal(ContainerDiagnosticsState.QueryFailed, vm.State);
        Assert.Null(vm.Snapshot);
        Assert.True(vm.CanRefresh);
        Assert.Equal(2, client.DiagnosticCalls);

        client.DiagnosticGate = null;
        client.FailNextDiagnostic = false;
        await vm.RefreshAsync();
        Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
        Assert.NotNull(vm.Snapshot);
        Assert.Equal("健康", vm.HealthStatusText);
        Assert.Equal(3, client.DiagnosticCalls);
    }

    [Fact]
    public async Task SharedInspect_UpdatesMountsAndPreservesOldMountsOnPartialFailure()
    {
        var client = new FakeWslcClient();
        using var shell = new MainViewModel(client);
        shell.UpdateContainersInPlace(await client.ListContainersAsync());
        var web = shell.Containers.Single(c => c.Name == "web");
        shell.SelectedContainer = web;
        await WaitUntilAsync(() => shell.DiagnosticsPanel.State == ContainerDiagnosticsState.Success, "诊断加载成功");
        Assert.Equal(1, client.DiagnosticCalls);
        Assert.True(web.MountsLoaded);
        Assert.False(web.MountsFailed);
        Assert.Contains(web.Mounts, m => m.Name == "web-data");
        // db 尚未被选中/inspect，卷反查应把它计入未检查；web 成功后再增一。
        Assert.Equal(1, VolumeReverseMapping.Match(shell.Containers, "web-data").NotInspected);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.PartialFailure);
        await shell.DiagnosticsPanel.RefreshAsync();
        Assert.Equal(2, client.DiagnosticCalls);
        Assert.True(web.MountsLoaded);
        Assert.Contains(web.Mounts, m => m.Name == "web-data");

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.MissingFields);
        await shell.DiagnosticsPanel.RefreshAsync();
        Assert.Equal(ContainerDiagnosticsState.Partial, shell.DiagnosticsPanel.State);
        Assert.Equal(3, client.DiagnosticCalls);
        Assert.False(web.MountsLoaded);
        Assert.True(web.MountsFailed);
        Assert.Contains(web.Mounts, m => m.Name == "web-data");
        Assert.Equal(2, VolumeReverseMapping.Match(shell.Containers, "web-data").NotInspected);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.HealthyRunning);
        shell.RetryContainerMountsCommand.Execute(null);
        await shell.DiagnosticsPanel.WaitForIdleAsync().WaitAsync(Timeout);
        Assert.True(web.MountsLoaded);
        Assert.False(web.MountsFailed);
        Assert.Equal(ContainerDiagnosticsState.Success, shell.DiagnosticsPanel.State);
        Assert.Equal(4, client.DiagnosticCalls);
    }

    [Fact]
    public async Task TargetSwitch_AB_LateResultsAndErrorsAreIgnored()
    {
        var (vm, proxy) = CreateProxy();
        using (vm)
        {
            var a = Container("a", IdA);
            var b = Container("b", IdB);
            proxy.Containers = new List<ContainerInfo> { a, b };

            var openA = vm.OpenTargetAsync(a);
            var openB = vm.OpenTargetAsync(b);
            Assert.Equal(2, proxy.Diagnostics.Count);
            Assert.Equal(new[] { IdA, IdB }, proxy.Diagnostics.Select(p => p.Query));
            Assert.True(proxy.Diagnostics[0].Token.IsCancellationRequested);

            proxy.Diagnostics[0].Completion.SetResult(Snapshot(IdA, "a"));
            await openA.WaitAsync(Timeout);
            Assert.Equal(ContainerDiagnosticsState.Loading, vm.State);

            proxy.Diagnostics[1].Completion.SetResult(Snapshot(IdB, "b"));
            await openB.WaitAsync(Timeout);
            Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
            Assert.Equal("b", vm.TargetName);
            Assert.Equal("b", vm.Snapshot!.TargetName);

            var openA2 = vm.OpenTargetAsync(a);
            var openB2 = vm.OpenTargetAsync(b);
            Assert.Equal(4, proxy.Diagnostics.Count);
            Assert.True(proxy.Diagnostics[2].Token.IsCancellationRequested);
            proxy.Diagnostics[2].Completion.SetException(new InvalidOperationException("old A error"));
            await openA2.WaitAsync(Timeout);
            proxy.Diagnostics[3].Completion.SetResult(Snapshot(IdB, "b", running: false, exitCode: 0));
            await openB2.WaitAsync(Timeout);
            Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
            Assert.Equal("b", vm.TargetName);
            Assert.Equal("0", vm.ExitCodeText);
        }
    }

    [Fact]
    public async Task SameNameRebuild_DeletedTarget_AndQueryFailuresAreDistinct()
    {
        var (vm, proxy) = CreateProxy();
        using (vm)
        {
            var original = Container("a", IdA);
            var replacement = Container("a", IdB);
            proxy.Containers = new List<ContainerInfo> { original };

            var open = vm.OpenTargetAsync(original);
            var pending = Assert.Single(proxy.Diagnostics);
            proxy.Containers = new List<ContainerInfo> { replacement };
            pending.Completion.SetResult(Snapshot(IdA, "a"));
            await open.WaitAsync(Timeout);
            Assert.Equal(ContainerDiagnosticsState.TargetInvalid, vm.State);
            Assert.Null(vm.Snapshot);
            Assert.False(vm.CanRefresh);
            Assert.False(vm.HasRelatedTarget);
            Assert.Contains("不存在或已被同名重建", vm.StateMessage);
            Assert.Equal("不可用", vm.ExitCodeText);

            var openReplacement = vm.OpenTargetAsync(replacement);
            var pendingReplacement = proxy.Diagnostics[^1];
            pendingReplacement.Completion.SetResult(Snapshot(IdB, "a"));
            await openReplacement.WaitAsync(Timeout);
            Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
            Assert.Equal("a", vm.TargetName);

            proxy.Containers = new List<ContainerInfo>();
            var openDeleted = vm.OpenTargetAsync(replacement);
            await openDeleted.WaitAsync(Timeout);
            Assert.Equal(ContainerDiagnosticsState.TargetInvalid, vm.State);
            Assert.Null(vm.Snapshot);
        }
    }

    [Fact]
    public async Task ListQueryFailureBeforeInspect_IsQueryFailedNotMissing_AndCanRecover()
    {
        var (vm, proxy) = CreateProxy();
        using (vm)
        {
            var a = Container("a", IdA);
            proxy.Containers = new List<ContainerInfo> { a };
            proxy.ListHandler = _ => Task.FromException<IReadOnlyList<ContainerInfo>>(
                new InvalidOperationException("LIST_SECRET_SENTINEL"));
            await vm.OpenTargetAsync(a);
            Assert.Equal(ContainerDiagnosticsState.QueryFailed, vm.State);
            Assert.Empty(proxy.Diagnostics);
            Assert.True(vm.CanRefresh);
            Assert.True(vm.HasRelatedTarget);
            AssertNoSensitiveText(vm, "LIST_SECRET_SENTINEL");
            Assert.Contains("查询失败不等于容器不存在", vm.StateMessage);

            proxy.ListHandler = null;
            var refresh = vm.RefreshAsync();
            var pending = Assert.Single(proxy.Diagnostics);
            pending.Completion.SetResult(Snapshot(IdA, "a"));
            await refresh.WaitAsync(Timeout);
            Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
            Assert.NotNull(vm.Snapshot);
        }
    }

    [Fact]
    public async Task ListQueryFailureAfterInspect_DiscardsResultAsQueryFailed()
    {
        var (vm, proxy) = CreateProxy();
        using (vm)
        {
            var a = Container("a", IdA);
            proxy.Containers = new List<ContainerInfo> { a };
            var calls = 0;
            proxy.ListHandler = _ =>
            {
                calls++;
                if (calls == 1) return Task.FromResult<IReadOnlyList<ContainerInfo>>(proxy.Containers.ToList());
                return Task.FromException<IReadOnlyList<ContainerInfo>>(new InvalidOperationException("post-verify failed"));
            };
            var open = vm.OpenTargetAsync(a);
            var pending = Assert.Single(proxy.Diagnostics);
            pending.Completion.SetResult(Snapshot(IdA, "a"));
            await open.WaitAsync(Timeout);
            Assert.Equal(ContainerDiagnosticsState.QueryFailed, vm.State);
            Assert.Null(vm.Snapshot);
            Assert.Contains("无法复核目标身份", vm.StateMessage);
            Assert.True(vm.CanRefresh);
        }
    }

    [Fact]
    public async Task RefreshOverlap_IsOrderedAndLateResultCannotOverwriteNewer()
    {
        var (vm, proxy) = CreateProxy();
        using (vm)
        {
            var a = Container("a", IdA);
            proxy.Containers = new List<ContainerInfo> { a };
            var open = vm.OpenTargetAsync(a);
            var first = Assert.Single(proxy.Diagnostics);

            var refresh1 = vm.RefreshAsync();
            var second = proxy.Diagnostics[1];
            Assert.True(first.Token.IsCancellationRequested);
            first.Completion.SetResult(Snapshot(IdA, "a", exitCode: 9));
            await open.WaitAsync(Timeout);
            Assert.Equal(ContainerDiagnosticsState.Loading, vm.State);
            second.Completion.SetResult(Snapshot(IdA, "a", running: false, exitCode: 0));
            await refresh1.WaitAsync(Timeout);
            Assert.Equal("0", vm.ExitCodeText);

            var refresh2 = vm.RefreshAsync();
            var refresh3 = vm.RefreshAsync();
            var third = proxy.Diagnostics[2];
            var fourth = proxy.Diagnostics[3];
            Assert.True(third.Token.IsCancellationRequested);
            fourth.Completion.SetResult(Snapshot(IdA, "a", exitCode: 137, running: false));
            await refresh3.WaitAsync(Timeout);
            third.Completion.SetResult(Snapshot(IdA, "a", exitCode: 0, running: false));
            await refresh2.WaitAsync(Timeout);
            Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
            Assert.Equal("137", vm.ExitCodeText);
            Assert.Equal(4, proxy.Diagnostics.Count);
        }
    }

    [Fact]
    public async Task ClearTargetAndDispose_CancelAndIgnoreLateResult()
    {
        var (vm, proxy) = CreateProxy();
        var a = Container("a", IdA);
        proxy.Containers = new List<ContainerInfo> { a };
        var open1 = vm.OpenTargetAsync(a);
        var p1 = Assert.Single(proxy.Diagnostics);
        vm.ClearTarget();
        Assert.True(p1.Token.IsCancellationRequested);
        Assert.Equal(ContainerDiagnosticsState.Idle, vm.State);
        Assert.Null(vm.Snapshot);
        p1.Completion.SetResult(Snapshot(IdA, "a"));
        await open1.WaitAsync(Timeout);
        Assert.Equal(ContainerDiagnosticsState.Idle, vm.State);

        var open2 = vm.OpenTargetAsync(a);
        var p2 = proxy.Diagnostics[^1];
        vm.Dispose();
        Assert.True(p2.Token.IsCancellationRequested);
        p2.Completion.SetException(new InvalidOperationException("late error"));
        await open2.WaitAsync(Timeout);
        Assert.Null(vm.Snapshot);
        Assert.NotEqual(ContainerDiagnosticsState.QueryFailed, vm.State);
        var afterDispose = vm.RefreshAsync();
        Assert.True(afterDispose.IsCompleted);
        Assert.Equal(2, proxy.Diagnostics.Count);
    }

    [Fact]
    public async Task ContainerListStatusChange_AutoRefreshes_AndIdentityChangeInvalidates()
    {
        var client = new FakeWslcClient();
        var web = (await client.ListContainersAsync()).Single(c => c.Name == "web");
        using var vm = new ContainerDiagnosticsViewModel(client);
        await vm.OpenTargetAsync(web);
        Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
        Assert.Equal(1, client.DiagnosticCalls);

        vm.OnContainerListUpdated(new ContainerInfo { Name = "web", Id = web.Id, Status = "Running" });
        await Task.Delay(50);
        Assert.Equal(1, client.DiagnosticCalls);

        vm.OnContainerListUpdated(new ContainerInfo { Name = "web", Id = web.Id, Status = "Exited (137)" });
        await WaitUntilAsync(() => client.DiagnosticCalls == 2, "状态变化触发自动刷新");
        await vm.WaitForIdleAsync().WaitAsync(Timeout);

        vm.OnContainerListUpdated(new ContainerInfo { Name = "web", Id = IdC, Status = "Running" });
        Assert.Equal(ContainerDiagnosticsState.TargetInvalid, vm.State);
        Assert.Null(vm.Snapshot);
        Assert.False(vm.HasSnapshot);
    }

    [Fact]
    public async Task LegacyBackendWithoutDiagnosticsInterface_ShowsUnsupported_AndMountsStillWork()
    {
        var proxy = DispatchProxy.Create<IWslcClient, ContainerIdentityRaceTests.ControlledClientProxy>();
        var backend = (ContainerIdentityRaceTests.ControlledClientProxy)proxy;
        using var shell = new MainViewModel(proxy);
        shell.UpdateContainersInPlace(new[] { Container("legacy", IdA) });
        var target = Assert.Single(shell.Containers);
        shell.SelectedContainer = target;

        Assert.Equal(ContainerDiagnosticsState.Unsupported, shell.DiagnosticsPanel.State);
        Assert.Null(shell.DiagnosticsPanel.Snapshot);
        Assert.False(shell.DiagnosticsPanel.CanRefresh);
        Assert.True(shell.DiagnosticsPanel.HasRelatedTarget);
        Assert.Equal("后端不支持", shell.DiagnosticsPanel.StateTitle);

        var pending = Assert.Single(backend.Inspects);
        Assert.Equal(IdA, pending.Query);
        pending.Completion.SetResult(new[] { new ContainerMount { Name = "legacy-vol", Destination = "/data", Type = "volume", ReadWrite = true } });
        await WaitUntilAsync(() => target.MountsLoaded, "旧后端挂载兼容路径仍回填");
        Assert.Contains(target.Mounts, m => m.Name == "legacy-vol");
    }

    [Fact]
    public async Task Privacy_ExceptionMessagesAndMountPathsNeverEnterVmDisplayOrAppLog()
    {
        var logDir = Path.Combine(Path.GetTempPath(), "wslcui-diag-privacy-" + Guid.NewGuid().ToString("N"));
        AppLog.Initialize("test", logDir);
        try
        {
            var (vm, proxy) = CreateProxy();
            using (vm)
            {
                var a = Container("a", IdA);
                proxy.Containers = new List<ContainerInfo> { a };
                var open = vm.OpenTargetAsync(a);
                var pending = Assert.Single(proxy.Diagnostics);
                pending.Completion.SetException(new InvalidOperationException("INSPECT_SECRET_SENTINEL"));
                await open.WaitAsync(Timeout);
                Assert.Equal(ContainerDiagnosticsState.QueryFailed, vm.State);
                AssertNoSensitiveText(vm, "INSPECT_SECRET_SENTINEL");

                var mount = new ContainerMount
                {
                    Name = "", Destination = "/etc/cfg", Source = "/host/PRIVATE_PATH_SENTINEL/cfg",
                    Type = "bind", ReadWrite = false,
                };
                var refresh = vm.RefreshAsync();
                var pending2 = proxy.Diagnostics[^1];
                pending2.Completion.SetResult(Snapshot(IdA, "a", mounts: new[] { mount }));
                await refresh.WaitAsync(Timeout);
                Assert.Equal(ContainerDiagnosticsState.Success, vm.State);
                Assert.DoesNotContain("PRIVATE_PATH_SENTINEL", vm.MountsText);
                Assert.Contains("宿主路径已隐藏", vm.MountsText);
                AssertNoSensitiveText(vm, "INSPECT_SECRET_SENTINEL", "PRIVATE_PATH_SENTINEL");
            }
            var tail = AppLog.ReadTail();
            Assert.DoesNotContain("INSPECT_SECRET_SENTINEL", tail);
            Assert.DoesNotContain("PRIVATE_PATH_SENTINEL", tail);
        }
        finally
        {
            try { if (Directory.Exists(logDir)) Directory.Delete(logDir, true); } catch { /* best effort */ }
        }
    }
}
