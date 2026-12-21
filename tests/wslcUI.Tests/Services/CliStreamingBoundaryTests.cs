using System.Collections.Concurrent;
using System.Diagnostics;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class CliStreamingBoundaryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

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

    private static Process IndependentHandle(Process process)
    {
        Process? handle = null;
        try
        {
            handle = Process.GetProcessById(process.Id);
            _ = handle.Handle; // Keep this process even if its PID is reused.
            return handle;
        }
        catch
        {
            handle?.Dispose();
            // If acquiring the independent handle fails, do not lose the child.
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    private static async Task StopAndDisposeAsync(Process? process)
    {
        if (process is null) return;
        using (process)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            await process.WaitForExitAsync().WaitAsync(Timeout);
        }
    }

    private static Task ObserveAsync(Task task) =>
        task.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default).WaitAsync(Timeout);

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    [Fact]
    public async Task Streaming_CancellationWhileStartLockHeldDoesNotLaunch()
    {
        using var cts = new CancellationTokenSource();
        using var releaseStart = new ManualResetEventSlim();
        var enteredStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration signalRegistration = default;
        Task? cancelTask = null;
        var invalid = Command("");
        invalid.FileName = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.exe");
        var operation = Task.Run(() => WslcCli.RunStreamingProcessAsync(invalid, null, "test", cts.Token,
            beforeStart: () =>
            {
                // Registered last, this signals before the streaming cancellation
                // callback blocks on the start lock.
                signalRegistration = cts.Token.Register(() => cancellationStarted.TrySetResult());
                enteredStart.TrySetResult();
                if (!releaseStart.Wait(Timeout)) throw new TimeoutException("start gate not released");
            }));
        try
        {
            await enteredStart.Task.WaitAsync(Timeout);
            cancelTask = Task.Run(cts.Cancel);
            await cancellationStarted.Task.WaitAsync(Timeout);
            releaseStart.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(Timeout));
            await cancelTask.WaitAsync(Timeout);
        }
        finally
        {
            releaseStart.Set();
            cancelTask ??= Task.Run(cts.Cancel);
            try { await cancelTask.WaitAsync(Timeout); }
            finally
            {
                try { await ObserveAsync(operation); }
                finally { signalRegistration.Dispose(); }
            }
        }
    }

    [Fact]
    public async Task Streaming_RefusedCancellationWaitsAndPreservesNaturalSuccess()
    {
        using var cts = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var killAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new ConcurrentQueue<string>();
        Process? observed = null;
        StreamWriter? input = null;
        var operation = WslcCli.RunStreamingProcessAsync(
            Command("echo READY& set /p answer= & echo DONE"),
            new InlineProgress(line => { lines.Enqueue(line); if (line == "READY") ready.TrySetResult(); }),
            "test", cts.Token,
            _ => { killAttempted.TrySetResult(); throw new InvalidOperationException("simulated refusal"); },
            process =>
            {
                observed = IndependentHandle(process);
                input = process.StandardInput;
                input.AutoFlush = true;
                return process.WaitForExitAsync();
            });
        try
        {
            await ready.Task.WaitAsync(Timeout);
            cts.Cancel();
            await killAttempted.Task.WaitAsync(Timeout);
            Assert.NotNull(observed);
            Assert.NotNull(input);
            Assert.False(observed.HasExited);
            Assert.False(operation.IsCompleted);
            await input.WriteLineAsync("continue");
            await operation.WaitAsync(Timeout);
            Assert.True(observed.HasExited);
            Assert.Contains("DONE", lines);
        }
        finally
        {
            cts.Cancel();
            try { await StopAndDisposeAsync(observed); }
            finally { await ObserveAsync(operation); }
        }
    }

    [Fact]
    public async Task Streaming_SuccessfulCancellationWaitsForParentExit()
    {
        using var cts = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Process? observed = null;
        var operation = WslcCli.RunStreamingProcessAsync(
            Command("echo READY& set /p answer="),
            new InlineProgress(line => { if (line == "READY") ready.TrySetResult(); }),
            "test", cts.Token, waitForExit: process =>
            {
                observed = IndependentHandle(process);
                return process.WaitForExitAsync();
            });
        try
        {
            await ready.Task.WaitAsync(Timeout);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(Timeout));
            Assert.NotNull(observed);
            Assert.True(observed.HasExited);
        }
        finally
        {
            cts.Cancel();
            try { await StopAndDisposeAsync(observed); }
            finally { await ObserveAsync(operation); }
        }
    }

    [Fact]
    public async Task Streaming_AsyncWaitFaultAndRefusedKillStillAwaitParent()
    {
        var waitFailure = new InvalidOperationException("simulated async wait failure");
        var killAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Process? observed = null;
        var operation = WslcCli.RunStreamingProcessAsync(
            Command("echo READY & set /p answer="), null, "test", CancellationToken.None,
            _ => { killAttempted.TrySetResult(); throw new InvalidOperationException("simulated refusal"); },
            process =>
            {
                observed = IndependentHandle(process);
                return Task.FromException(waitFailure);
            });
        try
        {
            await killAttempted.Task.WaitAsync(Timeout);
            Assert.NotNull(observed);
            Assert.False(observed.HasExited);
            Assert.False(operation.IsCompleted);
            observed.Kill(entireProcessTree: true);
            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => operation.WaitAsync(Timeout));
            Assert.Same(waitFailure, actual);
            Assert.True(observed.HasExited);
        }
        finally
        {
            try { await StopAndDisposeAsync(observed); }
            finally { await ObserveAsync(operation); }
        }
    }

    [Fact]
    public async Task Streaming_AsyncWaitFaultKillsParentAndPreservesOriginalError()
    {
        using var cts = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitFailure = new InvalidOperationException("simulated async wait failure");
        Process? observed = null;
        var operation = WslcCli.RunStreamingProcessAsync(
            Command("echo READY& set /p answer="),
            new InlineProgress(line => { if (line == "READY") ready.TrySetResult(); }),
            "test", cts.Token, waitForExit: process =>
            {
                observed = IndependentHandle(process);
                return waitGate.Task;
            });
        try
        {
            await ready.Task.WaitAsync(Timeout);
            waitGate.TrySetException(waitFailure);
            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => operation.WaitAsync(Timeout));
            Assert.Same(waitFailure, actual);
            Assert.NotNull(observed);
            Assert.True(observed.HasExited);
        }
        finally
        {
            waitGate.TrySetException(waitFailure);
            cts.Cancel();
            try { await StopAndDisposeAsync(observed); }
            finally { await ObserveAsync(operation); }
        }
    }

    [Fact]
    public async Task Streaming_LongOutputRemainsBoundedAndRetainsErrorTail()
    {
        using var cts = new CancellationTokenSource();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lines = new ConcurrentQueue<string>();
        Process? observed = null;
        StreamWriter? input = null;
        const string text = "01234567890123456789012345678901234567890123456789";
        var command = "echo READY& set /p answer= & echo BEGINERR 1>&2 & " +
                      $"(for /L %i in (1,1,1200) do @(<nul set /p \"={text}\"&echo {text} 1>&2))" +
                      " & echo ENDOUT & echo ENDERR 1>&2 & exit /b 7";
        var operation = WslcCli.RunStreamingProcessAsync(Command(command),
            new InlineProgress(line =>
            {
                lines.Enqueue(line);
                if (line == "READY") ready.TrySetResult();
                else throw new InvalidOperationException("simulated observer failure");
            }),
            "test", cts.Token, waitForExit: process =>
            {
                observed = IndependentHandle(process);
                input = process.StandardInput;
                input.AutoFlush = true;
                return process.WaitForExitAsync();
            });
        try
        {
            await ready.Task.WaitAsync(Timeout);
            Assert.NotNull(input);
            await input.WriteLineAsync("continue");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operation.WaitAsync(Timeout));
            Assert.Contains("exit 7", error.Message);
            Assert.Contains("ENDERR", error.Message);
            Assert.DoesNotContain("BEGINERR", error.Message);
            Assert.True(error.Message.Length < 33000);
            Assert.All(lines, line => Assert.True(line.Length <= 8192));
            Assert.Contains(lines, line => line.Length == 8192);
            Assert.NotNull(observed);
            Assert.True(observed.HasExited);
        }
        finally
        {
            cts.Cancel();
            try { await StopAndDisposeAsync(observed); }
            finally { await ObserveAsync(operation); }
        }
    }
}
