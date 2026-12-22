using System.Diagnostics;
using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class EventStreamServiceTests
{
    private static ProcessStartInfo Command(string command)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("/d");
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add(command);
        return psi;
    }

    [Fact]
    public async Task ReportsFastNaturalExitsAndCanRestart()
    {
        using var service = new EventStreamService(_ => Command("exit /b 23"));
        for (var i = 0; i < 8; i++)
        {
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<int> handler = (_, code) => exited.TrySetResult(code);
            service.Exited += handler;
            service.Start();
            Assert.Equal(23, await exited.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(service.IsRunning);
            service.Exited -= handler;
        }
    }

    [Fact]
    public async Task NaturalExitDeliversTrailingOutputBeforeExitNotification()
    {
        using var service = new EventStreamService(_ => Command(
            "echo 2026-10-02T20:09:46.000000000+08:00 image pull abc123& echo final-stderr 1>&2& exit /b 23"));
        var callbacks = new List<string>();
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EventReceived += (_, _) => callbacks.Add("event");
        service.ErrorReceived += (_, _) => callbacks.Add("stderr");
        service.Exited += (_, _) => { callbacks.Add("exit"); exited.TrySetResult(); };

        service.Start();
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("event", callbacks);
        Assert.Contains("stderr", callbacks);
        Assert.Equal("exit", callbacks[^1]);
    }

    [Fact]
    public async Task ReceivesOutputAndCancellationStopsOnlyItsOwnRun()
    {
        using var service = new EventStreamService(_ => Command(
            "echo 2026-10-02T20:09:46.000000000+08:00 container start 123abc& pause >nul"));
        using var oldCancellation = new CancellationTokenSource();
        var received = new TaskCompletionSource<ContainerEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EventReceived += (_, ev) => received.TrySetResult(ev);

        service.Start(ct: oldCancellation.Token);
        Assert.Equal("container", (await received.Task.WaitAsync(TimeSpan.FromSeconds(10))).Category);
        Assert.True(service.IsRunning);
        Assert.Throws<InvalidOperationException>(() => service.Start());
        service.Stop();
        Assert.False(service.IsRunning);

        await service.StartAsync();
        oldCancellation.Cancel();
        Assert.True(service.IsRunning);
        service.Stop();
        service.Stop();
        Assert.False(service.IsRunning);
    }

    [Fact]
    public async Task CancelAndPreCanceledStartAreSafe()
    {
        using var service = new EventStreamService(_ => Command("pause >nul"));
        using var cancellation = new CancellationTokenSource();
        service.Start(ct: cancellation.Token);
        Assert.True(service.IsRunning);
        await Task.Run(cancellation.Cancel).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(service.IsRunning);
        service.Start(ct: cancellation.Token);
        Assert.False(service.IsRunning);
    }
}
