using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class FakeLogsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static async Task<ContainerInfo> WebAsync(FakeWslcClient client) =>
        (await client.ListContainersAsync()).Single(c => c.Name == "web");

    [Fact]
    public async Task History_ReturnsSyntheticTailAndRequiresTrustedId()
    {
        var client = new FakeWslcClient();
        var web = await WebAsync(client);
        var result = await client.GetContainerLogsAsync(
            new ContainerLogQuery { ContainerId = web.Id, TailLines = 3 });
        Assert.Equal(3, result.Lines.Count);
        Assert.Contains("#12", result.Lines[^1].Text);
        Assert.All(result.Lines, l => Assert.Contains("[fake]", l.Text));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetContainerLogsAsync(
            new ContainerLogQuery { ContainerId = "web", TailLines = 3 }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetContainerLogsAsync(
            new ContainerLogQuery { ContainerId = "000000000000", TailLines = 3 }));
    }

    [Fact]
    public async Task History_EmptyErrorAndCancellationAreControllable()
    {
        var client = new FakeWslcClient();
        var web = await WebAsync(client);
        var query = new ContainerLogQuery { ContainerId = web.Id, TailLines = 5 };

        client.EmptyLogs = true;
        Assert.Empty((await client.GetContainerLogsAsync(query)).Lines);
        client.EmptyLogs = false;

        client.FailNextLogHistory = true;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetContainerLogsAsync(query));
        Assert.Contains("模拟读取历史日志失败", failure.Message);
        Assert.False(client.FailNextLogHistory);

        client.NextLogHistoryError = new InvalidOperationException("custom-failure");
        var custom = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.GetContainerLogsAsync(query));
        Assert.Equal("custom-failure", custom.Message);
        Assert.Null(client.NextLogHistoryError);

        client.LogHistoryGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var pending = client.GetContainerLogsAsync(query, cts.Token);
        await Task.Delay(30);
        Assert.False(pending.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));
        client.LogHistoryGate = null;
    }

    [Fact]
    public async Task Follow_ReplaysTailThenLiveAppendAndNormalCompletion()
    {
        var client = new FakeWslcClient();
        var web = await WebAsync(client);
        using var cts = new CancellationTokenSource();
        var query = new ContainerLogQuery { ContainerId = web.Id, TailLines = 2 };
        await using var enumerator = client.FollowContainerLogsAsync(query, cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(ContainerLogStreamEventKind.Line, enumerator.Current.Kind);
        Assert.Contains("#11", enumerator.Current.Line!.Text);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Contains("#12", enumerator.Current.Line!.Text);
        await client.WaitForLogFollowerAsync().WaitAsync(Timeout);
        Assert.Equal(1, client.ActiveLogFollowerCount);

        Assert.True(client.AppendFakeLog(web.Id, "实时追加-中文🙂"));
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal("实时追加-中文🙂", enumerator.Current.Line!.Text);

        Assert.True(client.CompleteFakeLogStream(web.Id, 0));
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout));
        Assert.Equal(ContainerLogStreamEventKind.Completed, enumerator.Current.Kind);
        Assert.Equal(0, enumerator.Current.ExitCode);
        Assert.False(await enumerator.MoveNextAsync());
        await enumerator.DisposeAsync();
        Assert.Equal(0, client.ActiveLogFollowerCount);
        Assert.Single(client.LogFollowQueries);
    }

    [Fact]
    public async Task Follow_FailureExitsWithDiagnosticAndAllowsRestart()
    {
        var client = new FakeWslcClient();
        var web = await WebAsync(client);
        using var cts = new CancellationTokenSource();
        var query = new ContainerLogQuery { ContainerId = web.Id, TailLines = 1 };
        await using var enumerator = client.FollowContainerLogsAsync(query, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await enumerator.MoveNextAsync()); // initial line
        Assert.True(client.FailFakeLogStream(web.Id, 7, "模拟异常退出原因"));

        var events = new List<ContainerLogStreamEvent>();
        while (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout))
            events.Add(enumerator.Current);
        Assert.Equal(ContainerLogStreamEventKind.Diagnostic, events[0].Kind);
        Assert.Contains("模拟异常退出原因", events[0].Text);
        Assert.Equal(ContainerLogStreamEventKind.Completed, events[1].Kind);
        Assert.Equal(7, events[1].ExitCode);
        await enumerator.DisposeAsync();
        Assert.Equal(0, client.ActiveLogFollowerCount);
    }

    [Fact]
    public async Task Follow_CancellationRemovesFollowerAndRejectsDuplicateConcurrentFollow()
    {
        var client = new FakeWslcClient();
        var web = await WebAsync(client);
        using var cts = new CancellationTokenSource();
        var query = new ContainerLogQuery { ContainerId = web.Id, TailLines = 1 };
        await using var first = client.FollowContainerLogsAsync(query, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await first.MoveNextAsync());

        await using var second = client.FollowContainerLogsAsync(query, cts.Token).GetAsyncEnumerator(cts.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.MoveNextAsync().AsTask());

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.MoveNextAsync().AsTask());
        await first.DisposeAsync();
        Assert.Equal(0, client.ActiveLogFollowerCount);

        using var nextCts = new CancellationTokenSource();
        await using var third = client.FollowContainerLogsAsync(query, nextCts.Token).GetAsyncEnumerator(nextCts.Token);
        Assert.True(await third.MoveNextAsync());
        Assert.Equal(1, client.ActiveLogFollowerCount);
        nextCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third.MoveNextAsync().AsTask());
        await third.DisposeAsync();
        Assert.Equal(0, client.ActiveLogFollowerCount);
    }

    [Fact]
    public async Task Follow_StartFailureHooksAndGateAreControllable()
    {
        var client = new FakeWslcClient();
        var web = await WebAsync(client);
        var query = new ContainerLogQuery { ContainerId = web.Id, TailLines = 1 };

        client.FailNextLogFollowStart = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.FollowContainerLogsAsync(query)) { }
        });
        Assert.Equal(0, client.ActiveLogFollowerCount);

        client.NextLogFollowStartError = new InvalidOperationException("follow-start-custom");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.FollowContainerLogsAsync(query)) { }
        });
        Assert.Equal("follow-start-custom", ex.Message);

        client.LogFollowStartGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var pending = Task.Run(async () =>
        {
            await foreach (var _ in client.FollowContainerLogsAsync(query, cts.Token)) { }
        });
        await Task.Delay(30);
        Assert.Equal(0, client.ActiveLogFollowerCount);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout));
        client.LogFollowStartGate = null;
    }

    [Fact]
    public async Task FakeLogs_WorkWithoutRealWslcExecutable()
    {
        var previous = Environment.GetEnvironmentVariable(WslcCli.ExeEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(WslcCli.ExeEnvVar,
                Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing-wslc.exe"));
            var client = new FakeWslcClient();
            var web = await WebAsync(client);
            var query = new ContainerLogQuery { ContainerId = web.Id, TailLines = 1 };
            var history = await client.GetContainerLogsAsync(query);
            Assert.NotEmpty(history.Lines);
            using var cts = new CancellationTokenSource();
            await using var enumerator = client.FollowContainerLogsAsync(query, cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.True(await enumerator.MoveNextAsync());
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());
        }
        finally
        {
            Environment.SetEnvironmentVariable(WslcCli.ExeEnvVar, previous);
        }
    }
}
