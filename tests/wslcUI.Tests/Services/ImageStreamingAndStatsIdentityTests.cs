using System.Diagnostics;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class ImageStreamingAndStatsIdentityTests
{
    [Fact]
    public void StatsJson_UsesIdAndLeavesMissingOrNonStringIdEmpty()
    {
        const string data = "{\"Name\":\"one\",\"ID\":\"abcdef123456\"}\n" +
                            "{\"Name\":\"two\"}\n" +
                            "{\"Name\":\"three\",\"ID\":null}";
        var rows = WslcCli.ParseStatsJson(data);
        Assert.Equal(new[] { "abcdef123456", "", "" }, rows.Select(row => row.ContainerId));
    }

    [Theory]
    [InlineData("容器 ID", "名称", "CPU 百分比")]
    [InlineData("CONTAINER ID", "NAME", "CPU %")]
    public void StatsTable_UsesLocalizedIdColumn(string id, string name, string cpu)
    {
        var header = id.PadRight(18) + name.PadRight(18) + cpu.PadRight(18) + "PIDS";
        var row = "abcdef123456".PadRight(18) + "web".PadRight(18) + "1.00%".PadRight(18) + "1";
        var stat = Assert.Single(WslcCli.ParseStats(header + "\n" + row));
        Assert.Equal("abcdef123456", stat.ContainerId);
        Assert.Equal("web", stat.Container);
    }

    [Fact]
    public void StatsTable_WithoutIdLeavesIdentityEmpty()
    {
        var header = "NAME".PadRight(18) + "CPU %".PadRight(18) + "PIDS";
        var row = "web".PadRight(18) + "1.00%".PadRight(18) + "1";
        var stat = Assert.Single(WslcCli.ParseStats(header + "\n" + row));
        Assert.Equal("", stat.ContainerId);
        Assert.Equal("web", stat.Container);
    }

    [Fact]
    public async Task StreamingProcess_DrainsBothStreamsAndReportsExitFailure()
    {
        var lines = new List<string>();
        var progress = new InlineProgress(line => lines.Add(line));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WslcCli.RunStreamingProcessAsync(Command("echo first&echo problem 1>&2&exit /b 7"), progress, "test", CancellationToken.None));
        Assert.Contains("first", lines);
        Assert.Contains("problem", error.Message);
        Assert.Contains("exit 7", error.Message);
    }

    [Fact]
    public async Task StreamingProcess_CancelWaitsForChildExit()
    {
        using var cts = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new InlineProgress(line => { if (line.Contains("READY")) ready.TrySetResult(); });
        var operation = WslcCli.RunStreamingProcessAsync(
            Command("echo READY & ping -n 60 127.0.0.1 >nul"), progress, "test", cts.Token);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await operation.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            cts.Cancel();
            await operation.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task StreamingProcess_AlreadyCancelledDoesNotLaunch()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var impossible = new ProcessStartInfo { FileName = "not-a-real-program.exe" };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WslcCli.RunStreamingProcessAsync(impossible, null, "test", cts.Token));
    }

    private static ProcessStartInfo Command(string command)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("/d");
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add(command);
        return psi;
    }

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
