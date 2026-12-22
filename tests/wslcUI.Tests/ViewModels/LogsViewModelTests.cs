using System.Diagnostics;
using System.Reflection;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;
using Xunit.Sdk;

namespace wslcUI.Tests.ViewModels;

internal sealed class ManualLogUiScheduler : ILogUiScheduler
{
    private readonly object _gate = new();
    private Action? _flush;
    private bool _hasFlush;

    public int FlushRequests { get; private set; }
    public bool HasPendingFlush
    {
        get { lock (_gate) return _hasFlush; }
    }

    public void Post(Action action) => action();

    public void RequestFlush(Action flush)
    {
        lock (_gate)
        {
            _flush = flush;
            _hasFlush = true;
            FlushRequests++;
        }
    }

    public bool RunFlush()
    {
        Action? callback;
        lock (_gate)
        {
            if (!_hasFlush) return false;
            callback = _flush;
            _flush = null;
            _hasFlush = false;
        }
        callback?.Invoke();
        return true;
    }

    public int DrainFlushes(int max = 100_000)
    {
        var count = 0;
        while (RunFlush())
        {
            if (++count > max) throw new XunitException("日志批量刷新未收敛");
        }
        return count;
    }

    public void Dispose() { }
}

public class LogsViewModelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static async Task WaitUntilAsync(Func<bool> condition, string because, int timeoutMs = 10000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs)
                throw new XunitException($"等待超时：{because}");
            await Task.Delay(10);
        }
    }

    private static async Task WaitForFlushAsync(ManualLogUiScheduler scheduler)
    {
        await WaitUntilAsync(() => scheduler.HasPendingFlush, "后台日志行应进入 UI 批量刷新");
        scheduler.DrainFlushes();
    }

    private static async Task<(FakeWslcClient Client, ManualLogUiScheduler Scheduler, LogsViewModel Vm, ContainerInfo Web)>
        OpenWebAsync()
    {
        var client = new FakeWslcClient();
        var scheduler = new ManualLogUiScheduler();
        var vm = new LogsViewModel(client, scheduler);
        var web = (await client.ListContainersAsync()).Single(c => c.Name == "web");
        await vm.OpenTargetAsync(web);
        return (client, scheduler, vm, web);
    }

    // ---------------- history & states ----------------

    [Fact]
    public async Task OpenTarget_LoadsHistoryWithTrustedIdAndTailSelection()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        using (vm)
        {
            Assert.Equal(LogConnectionState.Ready, vm.ConnectionState);
            Assert.Contains("web", vm.TargetDisplay);
            Assert.Contains(web.Id[..12], vm.TargetDisplay);
            Assert.Contains(web.Id, vm.TargetTooltip);
            Assert.Equal(12, vm.BufferedLineCount);
            Assert.Equal(12, vm.VisibleLines.Count);
            Assert.Equal(500, Assert.Single(client.LogHistoryQueries).TailLines);
            Assert.Equal(web.Id, client.LogHistoryQueries[0].ContainerId);
            Assert.Equal("历史日志已加载（12 行）", vm.ConnectionStatusText);
            Assert.True(scheduler.FlushRequests > 0 || vm.BufferedLineCount == 12);

            vm.SelectedTailIndex = 2; // 1000
            await vm.LoadHistoryCommand.ExecuteAsync(null);
            Assert.Equal(1000, client.LogHistoryQueries[^1].TailLines);
            Assert.Equal(2, client.LogHistoryCalls);
            Assert.Equal(LogConnectionState.Ready, vm.ConnectionState);
        }
    }

    [Fact]
    public async Task History_EmptyRunningStoppedFailureAndInvalidTargetAreDistinct()
    {
        var client = new FakeWslcClient { EmptyLogs = true };
        var scheduler = new ManualLogUiScheduler();
        using var vm = new LogsViewModel(client, scheduler);
        var containers = await client.ListContainersAsync();
        var web = containers.Single(c => c.Name == "web");
        var db = containers.Single(c => c.Name == "db");

        await vm.OpenTargetAsync(web);
        Assert.Equal(LogConnectionState.Ready, vm.ConnectionState);
        Assert.True(vm.ShowEmptyState);
        Assert.Contains("没有日志输出", vm.EmptyStateText);
        Assert.Contains("容器正在运行", vm.EmptyStateText);

        await vm.OpenTargetAsync(db);
        Assert.Equal(LogConnectionState.Ready, vm.ConnectionState);
        Assert.True(vm.ShowEmptyState);
        Assert.Contains("没有可显示的日志", vm.EmptyStateText);
        Assert.Contains("已退出或停止", vm.EmptyStateText);

        client.EmptyLogs = false;
        client.FailNextLogHistory = true;
        await vm.OpenTargetAsync(web);
        Assert.Equal(LogConnectionState.Failed, vm.ConnectionState);
        Assert.True(vm.ShowEmptyState);
        Assert.Contains("读取日志失败", vm.EmptyStateText);
        Assert.Contains("模拟读取历史日志失败", vm.EmptyStateText);

        var callsBeforeInvalid = client.LogHistoryCalls;
        await vm.OpenTargetAsync(new ContainerInfo { Name = "broken", Id = "", Status = "Running" });
        Assert.Equal(LogConnectionState.TargetInvalid, vm.ConnectionState);
        Assert.False(vm.CanStartFollow);
        Assert.False(vm.CanLoadHistory);
        Assert.Contains("ID", vm.EmptyStateText);
        Assert.Equal(callsBeforeInvalid, client.LogHistoryCalls);
    }

    [Fact]
    public async Task History_ListQueryFailureIsNotTreatedAsMissingResource()
    {
        var client = new FakeWslcClient();
        var scheduler = new ManualLogUiScheduler();
        using var vm = new LogsViewModel(client, scheduler);
        var web = (await client.ListContainersAsync()).Single(c => c.Name == "web");
        client.ListContainersHandler = _ =>
            Task.FromException<IReadOnlyList<ContainerInfo>>(new InvalidOperationException("列表查询离线"));

        await vm.OpenTargetAsync(web);
        Assert.Equal(LogConnectionState.VerificationFailed, vm.ConnectionState);
        Assert.True(vm.ShowEmptyState);
        Assert.Contains("列表查询失败", vm.EmptyStateText);
        Assert.Contains("列表查询离线", vm.EmptyStateText);
        Assert.DoesNotContain("不存在", vm.EmptyStateText);
        Assert.Equal(0, client.LogHistoryCalls);
        Assert.True(vm.CanLoadHistory);
    }

    [Fact]
    public void UnsupportedBackendIsExplicitAndBlocksLogCommands()
    {
        var proxy = DispatchProxy.Create<IWslcClient, ContainerIdentityRaceTests.ControlledClientProxy>();
        var scheduler = new ManualLogUiScheduler();
        using var vm = new LogsViewModel(proxy, scheduler);
        vm.SetUnsupportedTarget(new ContainerInfo { Name = "web", Id = "0123456789abcdef0123456789abcdef", Status = "Running" });
        Assert.Equal(LogConnectionState.Unsupported, vm.ConnectionState);
        Assert.False(vm.CanStartFollow);
        Assert.False(vm.CanLoadHistory);
        Assert.Contains("不支持", vm.EmptyStateText);
        Assert.Contains("web", vm.TargetDisplay);
    }

    // ---------------- follow lifecycle ----------------

    [Fact]
    public async Task Follow_StreamsTailThenLiveAppendAndRequiresManualRetryAfterFailure()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        using (vm)
        {
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following,
                "开始跟踪后应进入 Following");
            Assert.Equal(1, client.ActiveLogFollowerCount);
            Assert.Equal(1, client.LogFollowCalls);
            Assert.Equal(500, client.LogFollowQueries[0].TailLines);

            await WaitForFlushAsync(scheduler);
            Assert.Equal(12, vm.BufferedLineCount); // buffer reset + follow replay: no duplicated history

            client.AppendFakeLog(web.Id, "live-alpha-中文");
            await WaitForFlushAsync(scheduler);
            Assert.Equal("live-alpha-中文", vm.VisibleLines[^1].Text);

            client.FailFakeLogStream(web.Id, 7, "boom reason");
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Failed,
                "异常退出后应进入 Failed");
            scheduler.DrainFlushes();
            Assert.Contains("退出码 7", vm.ConnectionStatusText);
            Assert.Contains("boom reason", vm.ConnectionStatusText);
            Assert.Equal("重试跟踪", vm.StartButtonText);
            Assert.True(vm.CanStartFollow);
            Assert.Equal(1, client.LogFollowCalls); // no silent auto reconnect
            Assert.Equal(0, client.ActiveLogFollowerCount);
            Assert.Contains("boom reason", vm.DiagnosticsText);

            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following,
                "手动重试后应重新进入 Following");
            Assert.Equal(2, client.LogFollowCalls);
            scheduler.DrainFlushes();
            // Fake 的历史已包含 live-alpha，重试会重新载入 tail 而不重复旧缓冲。
            Assert.Equal(1, vm.VisibleLines.Count(l => l.Text == "live-alpha-中文"));

            await vm.StartFollowCommand.ExecuteAsync(null); // duplicate start ignored
            Assert.Equal(2, client.LogFollowCalls);

            await vm.StopFollowCommand.ExecuteAsync(null);
            Assert.Equal(LogConnectionState.Stopped, vm.ConnectionState);
            Assert.Equal(0, client.ActiveLogFollowerCount);
            Assert.Contains("日志进程已回收", vm.ConnectionStatusText);
            Assert.Equal(13, vm.BufferedLineCount);
        }
    }

    [Fact]
    public async Task Follow_StartFailureShowsReasonAndAllowsManualRetry()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        using (vm)
        {
            client.FailNextLogFollowStart = true;
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Failed,
                "启动失败应进入 Failed");
            Assert.Contains("跟踪失败", vm.ConnectionStatusText);
            Assert.Contains("模拟启动实时跟踪失败", vm.ConnectionStatusText);
            Assert.Equal(0, client.ActiveLogFollowerCount);
            Assert.True(vm.CanStartFollow);
            Assert.Equal(1, client.LogFollowCalls);

            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following,
                "手动重试应成功开始跟踪");
            Assert.Equal(2, client.LogFollowCalls);
            await vm.StopFollowCommand.ExecuteAsync(null);
            Assert.Equal(LogConnectionState.Stopped, vm.ConnectionState);
        }
    }

    [Fact]
    public async Task Follow_StopReapsTaskAndRepeatedStartStopAreIdempotent()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        using (vm)
        {
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following, "Following");
            await WaitForFlushAsync(scheduler);
            client.AppendFakeLog(web.Id, "retained-after-stop");
            await WaitForFlushAsync(scheduler);

            await vm.StopFollowCommand.ExecuteAsync(null);
            await vm.StopFollowCommand.ExecuteAsync(null);
            Assert.Equal(LogConnectionState.Stopped, vm.ConnectionState);
            Assert.Equal(0, client.ActiveLogFollowerCount);
            Assert.Contains("retained-after-stop", vm.VisibleLines[^1].Text);
            Assert.True(vm.CanStartFollow);
            Assert.False(vm.CanStopFollow);
            Assert.Equal("重试跟踪", vm.StartButtonText);
        }
    }

    // ---------------- identity & async races ----------------

    [Fact]
    public async Task TargetSwitch_DiscardsLateOutputAndStopsOldFollower()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        using (vm)
        {
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following, "web Following");
            client.AppendFakeLog(web.Id, "old-web-late-output");
            // Do not flush A's queue: switching target must detach/discard it.
            var db = (await client.ListContainersAsync()).Single(c => c.Name == "db");
            await vm.OpenTargetAsync(db);
            scheduler.DrainFlushes();
            Assert.Equal(LogConnectionState.Ready, vm.ConnectionState);
            Assert.Contains("db", vm.TargetDisplay);
            Assert.Equal(0, client.ActiveLogFollowerCount);
            Assert.Equal(4, vm.BufferedLineCount);
            Assert.DoesNotContain(vm.VisibleLines, l => l.Text.Contains("old-web-late-output"));
            Assert.All(vm.VisibleLines, l => Assert.Contains("db", l.Text));
        }
    }

    [Fact]
    public async Task TargetSwitch_OldPendingHistoryCannotOverwriteNewTarget()
    {
        var client = new FakeWslcClient();
        var scheduler = new ManualLogUiScheduler();
        using var vm = new LogsViewModel(client, scheduler);
        var containers = await client.ListContainersAsync();
        var web = containers.Single(c => c.Name == "web");
        var db = containers.Single(c => c.Name == "db");
        client.LogHistoryGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var openWeb = vm.OpenTargetAsync(web);
        await WaitUntilAsync(() => client.LogHistoryQueries.Count == 1, "web 历史读取已启动");
        var openDb = vm.OpenTargetAsync(db);
        await WaitUntilAsync(() => client.LogHistoryQueries.Count == 2, "db 历史读取已启动");
        client.LogHistoryGate.TrySetResult(true);
        await Task.WhenAll(openWeb, openDb).WaitAsync(Timeout);
        scheduler.DrainFlushes();
        Assert.Equal(LogConnectionState.Ready, vm.ConnectionState);
        Assert.Contains("db", vm.TargetDisplay);
        Assert.Equal(4, vm.BufferedLineCount);
        Assert.All(vm.VisibleLines, l => Assert.Contains("db", l.Text));
        Assert.Equal(2, client.LogHistoryCalls);
        Assert.Equal(0, client.ActiveLogFollowerCount);
    }

    [Fact]
    public async Task ExternalSameNameReplacementRejectsOldHistoryAndStopsFollow()
    {
        var client = new FakeWslcClient();
        var scheduler = new ManualLogUiScheduler();
        using var vm = new LogsViewModel(client, scheduler);
        var web = (await client.ListContainersAsync()).Single(c => c.Name == "web");
        var newId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var replacement = new ContainerInfo { Name = "web", Id = newId, Status = "Running" };

        // Replacement while history read is in flight: old result must be discarded.
        client.LogHistoryGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = vm.OpenTargetAsync(web);
        await WaitUntilAsync(() => client.LogHistoryQueries.Count == 1, "web 历史读取已启动");
        client.ReplaceContainerSameNameForTests(replacement);
        client.LogHistoryGate.TrySetResult(true);
        await open.WaitAsync(Timeout);
        Assert.Equal(LogConnectionState.TargetInvalid, vm.ConnectionState);
        Assert.True(vm.ShowEmptyState);
        Assert.Contains("不存在或已被替换", vm.EmptyStateText);
        Assert.Equal(0, vm.BufferedLineCount);
        Assert.False(vm.CanStartFollow);
        Assert.False(vm.CanLoadHistory);
        client.LogHistoryGate = null;

        // Fresh replacement target works, then external removal ends its follow.
        await vm.OpenTargetAsync(replacement);
        Assert.Equal(LogConnectionState.Ready, vm.ConnectionState);
        await vm.StartFollowCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following, "replacement Following");
        client.RemoveContainerForTests(newId);
        await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.TargetInvalid,
            "容器删除后跟踪应失效");
        Assert.Equal(0, client.ActiveLogFollowerCount);
        Assert.Contains("不存在或已被替换", vm.ConnectionStatusText + vm.EmptyStateText);
        Assert.DoesNotContain(vm.VisibleLines, l => l.Text.Contains("new-container"));
    }

    [Fact]
    public async Task SameNameReplacementWhileFollowingStopsOldFollowerAndRejectsNewLogs()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        using (vm)
        {
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following, "web Following");
            await WaitForFlushAsync(scheduler);
            var newId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            var replacement = new ContainerInfo { Name = "web", Id = newId, Status = "Running" };
            client.ReplaceContainerSameNameForTests(replacement);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.TargetInvalid,
                "同名重建后旧跟踪应失效", timeoutMs: 10000);
            Assert.Equal(0, client.ActiveLogFollowerCount);
            Assert.True(client.AppendFakeLog(newId, "replacement-only-log"));
            scheduler.DrainFlushes();
            Assert.DoesNotContain(vm.VisibleLines, l => l.Text.Contains("replacement-only-log"));
            Assert.False(vm.CanStartFollow);
            Assert.False(vm.CanLoadHistory);
            Assert.Contains("不存在或已被替换", vm.ConnectionStatusText + vm.EmptyStateText);
        }
    }

    [Fact]
    public async Task MissingOrAmbiguousIdAndListFailureRefuseToStart()
    {
        var client = new FakeWslcClient();
        var scheduler = new ManualLogUiScheduler();
        using var vm = new LogsViewModel(client, scheduler);
        var web = (await client.ListContainersAsync()).Single(c => c.Name == "web");
        var callsBefore = client.LogHistoryCalls;

        await vm.OpenTargetAsync(new ContainerInfo { Name = "web", Id = "123", Status = "Running" });
        Assert.Equal(LogConnectionState.TargetInvalid, vm.ConnectionState);
        Assert.Equal(callsBefore, client.LogHistoryCalls);

        client.AddContainerForTests(new ContainerInfo
        {
            Name = "other", Id = web.Id, Status = "Running",
        });
        await vm.OpenTargetAsync(web);
        Assert.Equal(LogConnectionState.TargetInvalid, vm.ConnectionState);
        Assert.Equal(callsBefore, client.LogHistoryCalls);
        Assert.Equal(0, client.LogFollowCalls);
    }

    [Fact]
    public async Task Follow_ListQueryFailureStopsBeforeStartingProcess()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        using (vm)
        {
            client.ListContainersHandler = _ =>
                Task.FromException<IReadOnlyList<ContainerInfo>>(new InvalidOperationException("离线"));
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.VerificationFailed,
                "验证失败应进入 VerificationFailed");
            Assert.Contains("列表查询失败", vm.ConnectionStatusText + vm.EmptyStateText);
            Assert.Equal(0, client.LogFollowCalls);
            Assert.Equal(0, client.ActiveLogFollowerCount);
            Assert.True(vm.CanStartFollow);
            client.ListContainersHandler = null;
        }
    }

    [Fact]
    public async Task MarkTargetRemovedStopsFollowAndIgnoresLateOutput()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        using (vm)
        {
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following, "Following");
            await WaitForFlushAsync(scheduler);
            client.AppendFakeLog(web.Id, "after-removed");
            await vm.MarkTargetRemovedAsync();
            scheduler.DrainFlushes();
            Assert.Equal(LogConnectionState.TargetInvalid, vm.ConnectionState);
            Assert.Equal(0, client.ActiveLogFollowerCount);
            Assert.False(vm.CanStartFollow);
            Assert.False(vm.CanLoadHistory);
            Assert.DoesNotContain(vm.VisibleLines, l => l.Text == "after-removed");
        }
    }

    // ---------------- capacity / batching ----------------

    [Fact]
    public async Task Follow_HighVolumeBurstIsBatchedBoundedAndReportsDropsAndTruncation()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        using (vm)
        {
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following, "Following");
            scheduler.DrainFlushes();

            for (var i = 0; i < 10_000; i++)
                Assert.True(client.AppendFakeLog(web.Id, $"burst-{i:D5} " + new string('a', 20)));
            var longLine = new string('长', 5000);
            Assert.True(client.AppendFakeLog(web.Id, longLine));
            Assert.True(client.CompleteFakeLogStream(web.Id, 0));
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Completed,
                "高速输出后应正常完成并排空", timeoutMs: 15000);
            scheduler.DrainFlushes();

            Assert.True(vm.BufferedLineCount <= ContainerLogLimits.MaxBufferLines);
            Assert.True(vm.VisibleLines.Count <= ContainerLogLimits.MaxBufferLines);
            Assert.True(vm.DroppedLineCount > 0);
            Assert.True(vm.QueueDroppedLineCount > 0);
            Assert.True(vm.TruncatedLineCount >= 1);
            Assert.Contains("容量限制", vm.CapacityNotice);
            Assert.Contains("UI 更新队列已满", vm.CapacityNotice);
            Assert.Contains("截断单行", vm.CapacityNotice);
            var last = vm.VisibleLines[^1];
            Assert.Equal(ContainerLogLimits.MaxLineChars, last.Text.Length);
            Assert.True(last.Truncated);
            Assert.Contains("已截断", last.DisplayText);
        }
    }

    // ---------------- scroll / search / clear ----------------

    [Fact]
    public async Task ScrollPauseSearchAndClearBufferPreserveFollowAndBufferSemantics()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        using (vm)
        {
            var autoScrollEvents = 0;
            vm.AutoScrollRequested += (_, _) => autoScrollEvents++;
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following, "Following");
            scheduler.DrainFlushes();
            autoScrollEvents = 0;

            vm.SetUserReadingOldLogs(true);
            Assert.True(vm.IsScrollPaused);
            Assert.Contains("仍在读取并缓冲", vm.ScrollPauseNotice);
            client.AppendFakeLog(web.Id, "while-reading-old");
            await WaitForFlushAsync(scheduler);
            Assert.Contains(vm.VisibleLines, l => l.Text == "while-reading-old");
            Assert.Equal(0, autoScrollEvents);
            Assert.Equal(LogConnectionState.Following, vm.ConnectionState);

            vm.ResumeAutoScrollCommand.Execute(null);
            Assert.False(vm.IsScrollPaused);
            Assert.Equal("", vm.ScrollPauseNotice);
            Assert.True(autoScrollEvents > 0);

            autoScrollEvents = 0;
            vm.AutoScroll = false;
            Assert.True(vm.IsScrollPaused);
            Assert.Contains("自动滚动已关闭", vm.ScrollPauseNotice);
            Assert.Contains("仍在读取并缓冲", vm.ScrollPauseNotice);
            client.AppendFakeLog(web.Id, "while-auto-off");
            await WaitForFlushAsync(scheduler);
            Assert.Contains(vm.VisibleLines, l => l.Text == "while-auto-off");
            Assert.Equal(0, autoScrollEvents);

            vm.AutoScroll = true;
            Assert.True(autoScrollEvents > 0);

            await vm.StopFollowCommand.ExecuteAsync(null);
            Assert.Equal(LogConnectionState.Stopped, vm.ConnectionState);

            var bufferedBeforeSearch = vm.BufferedLineCount;
            vm.SearchText = "while-auto-off";
            Assert.Single(vm.VisibleLines);
            Assert.Equal("while-auto-off", vm.VisibleLines[0].Text);
            Assert.Equal(bufferedBeforeSearch, vm.BufferedLineCount);
            Assert.Contains("匹配 1 /", vm.SearchSummary);
            Assert.Contains("仅当前缓冲区", vm.SearchSummary);

            vm.SearchText = "zzz-no-such-log";
            Assert.Empty(vm.VisibleLines);
            Assert.True(vm.ShowEmptyState);
            Assert.Contains("没有匹配", vm.EmptyStateText);
            Assert.Contains("已加载缓冲区", vm.EmptyStateText);
            Assert.Equal(bufferedBeforeSearch, vm.BufferedLineCount);
            Assert.True(vm.CanClearSearch);

            vm.ClearSearchCommand.Execute(null);
            Assert.Equal("", vm.SearchText);
            Assert.Equal(bufferedBeforeSearch, vm.VisibleLines.Count);
            Assert.False(vm.ShowEmptyState);

            // 清空显示缓冲区：不停止跟踪、不删除后端日志；新日志继续出现。
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following, "Following again");
            scheduler.DrainFlushes();
            var statuses = new List<string>();
            vm.StatusRequested += (_, s) => statuses.Add(s);
            vm.ClearBufferCommand.Execute(null);
            Assert.Empty(vm.VisibleLines);
            Assert.Equal(0, vm.BufferedLineCount);
            Assert.Equal(LogConnectionState.Following, vm.ConnectionState);
            Assert.Equal(1, client.ActiveLogFollowerCount);
            Assert.Contains("不会删除容器后端日志", vm.EmptyStateText);
            Assert.Contains("仍在继续", vm.EmptyStateText);
            Assert.Contains(statuses, s => s.Contains("不会删除容器后端日志"));

            client.AppendFakeLog(web.Id, "after-clear");
            await WaitForFlushAsync(scheduler);
            Assert.Contains(vm.VisibleLines, l => l.Text == "after-clear");

            await vm.StopFollowCommand.ExecuteAsync(null);
            vm.ClearBufferCommand.Execute(null);
            Assert.Equal(LogConnectionState.Stopped, vm.ConnectionState);
            Assert.Empty(vm.VisibleLines);
            Assert.Contains("不会删除容器后端日志", vm.EmptyStateText);
        }
    }

    // ---------------- close / dispose / MainViewModel integration ----------------

    [Fact]
    public async Task CloseAndDisposeStopFollowAndResetState()
    {
        var (client, scheduler, vm, web) = await OpenWebAsync();
        try
        {
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following, "Following");
            await vm.CloseAsync();
            Assert.Equal(LogConnectionState.Idle, vm.ConnectionState);
            Assert.Equal("未选择容器", vm.TargetDisplay);
            Assert.Equal(0, client.ActiveLogFollowerCount);
            Assert.Empty(vm.VisibleLines);

            await vm.OpenTargetAsync(web);
            await vm.StartFollowCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.ConnectionState == LogConnectionState.Following, "Following again");
            vm.Dispose();
            vm.Dispose();
            Assert.Equal(0, client.ActiveLogFollowerCount);
            await vm.StartFollowCommand.ExecuteAsync(null);
            Assert.Equal(2, client.LogFollowCalls);
        }
        finally
        {
            vm.Dispose();
        }
    }

    [Fact]
    public async Task MainViewModel_LogsDrawerFollowsSelectionSwitchAndContainerRemoval()
    {
        var client = new FakeWslcClient();
        var scheduler = new ManualLogUiScheduler();
        using var shell = new MainViewModel(client, null, scheduler);
        shell.UpdateContainersInPlace(await client.ListContainersAsync());
        var web = shell.Containers.Single(c => c.Name == "web");
        var db = shell.Containers.Single(c => c.Name == "db");
        shell.SelectedContainer = web;
        shell.IsLogPaneOpen = true;
        await WaitUntilAsync(() => shell.LogsPanel.ConnectionState == LogConnectionState.Ready,
            "打开抽屉后历史日志加载完成");
        Assert.Contains("web", shell.LogsPanel.TargetDisplay);
        Assert.Equal(web.Id, client.LogHistoryQueries[0].ContainerId);

        await shell.LogsPanel.StartFollowCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => shell.LogsPanel.ConnectionState == LogConnectionState.Following, "Following");
        await WaitForFlushAsync(scheduler);
        client.AppendFakeLog(web.Id, "ui-live-line");
        await WaitForFlushAsync(scheduler);
        Assert.Contains(shell.LogsPanel.VisibleLines, l => l.Text == "ui-live-line");

        // 快速切换 A → B：A 的迟到行不得污染 B。
        client.AppendFakeLog(web.Id, "stale-web-line");
        shell.SelectedContainer = db;
        await WaitUntilAsync(() => shell.LogsPanel.ConnectionState == LogConnectionState.Ready &&
                                  shell.LogsPanel.TargetDisplay.Contains("db"),
            "切换到 db 后加载 db 历史");
        scheduler.DrainFlushes();
        Assert.Equal(0, client.ActiveLogFollowerCount);
        Assert.DoesNotContain(shell.LogsPanel.VisibleLines, l => l.Text == "stale-web-line");
        Assert.All(shell.LogsPanel.VisibleLines, l => Assert.Contains("db", l.Text));

        await shell.LogsPanel.StartFollowCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => shell.LogsPanel.ConnectionState == LogConnectionState.Following, "db Following");
        client.RemoveContainerForTests(db.Id);
        shell.UpdateContainersInPlace(await client.ListContainersAsync());
        await WaitUntilAsync(() => shell.LogsPanel.ConnectionState == LogConnectionState.TargetInvalid,
            "删除选中容器后日志目标失效");
        Assert.Null(shell.SelectedContainer);
        Assert.Equal(0, client.ActiveLogFollowerCount);
        Assert.Contains("不存在或已被替换", shell.LogsPanel.EmptyStateText + shell.LogsPanel.ConnectionStatusText);

        shell.IsLogPaneOpen = false;
        await WaitUntilAsync(() => shell.LogsPanel.ConnectionState == LogConnectionState.Idle,
            "关闭抽屉后重置日志状态");
        shell.Dispose();
        Assert.Equal(0, client.ActiveLogFollowerCount);
    }

    [Fact]
    public async Task MainViewModel_LegacyBackendStillUsesOneShotFallbackAndShowsUnsupportedPanel()
    {
        var proxy = DispatchProxy.Create<IWslcClient, ContainerIdentityRaceTests.ControlledClientProxy>();
        var scheduler = new ManualLogUiScheduler();
        using var shell = new MainViewModel(proxy, null, scheduler);
        shell.UpdateContainersInPlace(new[]
        {
            new ContainerInfo { Name = "legacy", Id = "0123456789ab", Status = "Running" },
        });
        shell.SelectedContainer = shell.Containers.Single();
        shell.IsLogPaneOpen = true;
        Assert.Equal(LogConnectionState.Unsupported, shell.LogsPanel.ConnectionState);
        Assert.Contains("不支持", shell.LogsPanel.EmptyStateText);
        var proxyInstance = (ContainerIdentityRaceTests.ControlledClientProxy)proxy;
        var pending = Assert.Single(proxyInstance.Logs);
        Assert.Equal("0123456789ab", pending.Query);
        pending.Completion.SetResult("legacy one-shot logs");
        await WaitUntilAsync(() => shell.Logs == "legacy one-shot logs", "旧一次性日志路径仍兼容");
        Assert.Equal("legacy one-shot logs", shell.Logs);
    }
}
