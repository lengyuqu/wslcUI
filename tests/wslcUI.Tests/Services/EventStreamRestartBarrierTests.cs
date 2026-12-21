using System.Diagnostics;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class EventStreamRestartBarrierTests
{
    private static ProcessStartInfo SleepingCommand()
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
        psi.ArgumentList.Add("pause >nul");
        return psi;
    }

    [Fact]
    public async Task RestartWaitsForReapAndCanceledWaitNeverStartsProcess()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reapTasks = new List<Task>();
        var starts = 0;
        var terminations = 0;
        async Task ReapCore(Process process)
        {
            try
            {
                await release.Task;
                await process.WaitForExitAsync();
            }
            finally { process.Dispose(); }
        }
        Task Reap(Process process)
        {
            var task = ReapCore(process);
            reapTasks.Add(task);
            return task;
        }

        using var service = new EventStreamService(_ =>
        {
            Interlocked.Increment(ref starts);
            return SleepingCommand();
        }, Reap, process =>
        {
            Interlocked.Increment(ref terminations);
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        });
        try
        {
            service.Start();
            service.Stop();
            Assert.Equal(1, Volatile.Read(ref terminations)); // Stop 返回前已调用终止
            var reaping = Assert.Single(reapTasks);
            Assert.False(reaping.IsCompleted); // Stop 不等待后台回收
            using var cancellation = new CancellationTokenSource();
            var canceledStart = service.StartAsync(ct: cancellation.Token);
            Assert.False(canceledStart.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledStart);
            Assert.Equal(1, Volatile.Read(ref starts));

            var restart = service.StartAsync();
            Assert.False(restart.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref starts));
            release.TrySetResult();
            await restart.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, Volatile.Read(ref starts));
            Assert.True(service.IsRunning);
        }
        finally
        {
            release.TrySetResult();
            service.Stop();
            await Task.WhenAll(reapTasks).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task FailedTerminationFailsClosedWithoutStartingAnotherProcess()
    {
        var starts = 0;
        Process? cleanupProcess = null;
        using var service = new EventStreamService(_ =>
        {
            Interlocked.Increment(ref starts);
            return SleepingCommand();
        }, terminate: process =>
        {
            cleanupProcess = Process.GetProcessById(process.Id);
            _ = cleanupProcess.Handle; // 独立持有原进程句柄，避免 PID 重用。
            throw new InvalidOperationException("termination denied");
        });
        try
        {
            service.Start();
            service.Stop();
            Assert.NotNull(cleanupProcess);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync());
            Assert.Contains("无法确认", exception.Message);
            Assert.Equal(1, Volatile.Read(ref starts));
        }
        finally
        {
            // 测试故意模拟拒杀；使用独立句柄清理其真实 cmd 进程。
            service.Stop();
            if (cleanupProcess is { } process)
            {
                using (process)
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }
    }
}
