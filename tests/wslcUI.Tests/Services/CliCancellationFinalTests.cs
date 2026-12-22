using System.Diagnostics;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class CliCancellationFinalTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static IReadOnlyList<string> NoImages(object _) => Array.Empty<string>();
    private static Task<IReadOnlyList<string>> NoCliImages(CancellationToken _) =>
        Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    private static Task<IReadOnlyList<string>> SharedCliImage(CancellationToken _) =>
        Task.FromResult<IReadOnlyList<string>>(new[] { "shared:tag" });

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
        var handle = Process.GetProcessById(process.Id);
        _ = handle.Handle; // Retain the original process, not just a reusable PID.
        return handle;
    }

    private static Task TrackParentAsync(Process process, Action<Process> capture)
    {
        capture(IndependentHandle(process));
        return process.WaitForExitAsync();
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

    [Fact]
    public async Task DeleteImage_PreCanceledDoesNotAcquireSessionOrUseCli()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var acquired = false;
        var cliCalled = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WslcSdkClient.DeleteImageAsync("unused", _ =>
            {
                acquired = true;
                return Task.FromResult(new object());
            }, NoImages, NoCliImages, (_, _) => { }, (_, _) =>
            {
                cliCalled = true;
                return Task.CompletedTask;
            }, cts.Token));
        Assert.False(acquired);
        Assert.False(cliCalled);
    }

    [Fact]
    public async Task DeleteImage_CanceledWhileWaitingForSessionDoesNotFallBack()
    {
        using var cts = new CancellationTokenSource();
        var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquired = false;
        var cliCalled = false;
        var operation = WslcSdkClient.DeleteImageAsync("unused", token =>
        {
            acquired = true;
            return pending.Task.WaitAsync(token);
        }, NoImages, NoCliImages, (_, _) => { }, (_, _) =>
        {
            cliCalled = true;
            return Task.CompletedTask;
        }, cts.Token);
        Assert.True(acquired);
        Assert.False(operation.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(Timeout));
        Assert.False(cliCalled);
    }

    [Fact]
    public async Task DeleteImage_UnavailableSessionPreservesErrorAndDoesNotUseCli()
    {
        var failure = new InvalidOperationException("session unavailable");
        var lookupCalled = false;
        var cliCalled = false;
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WslcSdkClient.DeleteImageAsync("shared:tag", _ => Task.FromException<object>(failure),
                _ => { lookupCalled = true; return Array.Empty<string>(); }, NoCliImages, (_, _) => { }, (_, _) =>
                {
                    cliCalled = true;
                    return Task.CompletedTask;
                }, CancellationToken.None));
        Assert.Same(failure, actual);
        Assert.False(lookupCalled);
        Assert.False(cliCalled);
    }

    [Fact]
    public async Task DeleteImage_LookupFailureOrMissingSessionDoesNotUseCli()
    {
        var failure = new InvalidOperationException("lookup failed");
        var cliCalled = false;
        Task DeleteCli(string _, CancellationToken __) { cliCalled = true; return Task.CompletedTask; }
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WslcSdkClient.DeleteImageAsync("shared:tag", _ => Task.FromResult(new object()),
                _ => throw failure, NoCliImages, (_, _) => { }, DeleteCli, CancellationToken.None));
        Assert.Same(failure, actual);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WslcSdkClient.DeleteImageAsync("shared:tag", _ => Task.FromResult<object>(null!),
                NoImages, NoCliImages, (_, _) => { }, DeleteCli, CancellationToken.None));
        Assert.False(cliCalled);
    }

    [Fact]
    public async Task DeleteImage_ConfirmedNoSdkMatchUsesCli()
    {
        var session = new object();
        var lookupCalled = false;
        var sdkDeleteCalled = false;
        string? cliReference = null;
        await WslcSdkClient.DeleteImageAsync("shared:tag", _ => Task.FromResult(session), actual =>
        {
            Assert.Same(session, actual);
            lookupCalled = true;
            return Array.Empty<string>();
        }, SharedCliImage, (_, _) => sdkDeleteCalled = true, (name, _) =>
        {
            cliReference = name;
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.True(lookupCalled);
        Assert.False(sdkDeleteCalled);
        Assert.Equal("shared:tag", cliReference);
    }

    [Fact]
    public async Task DeleteImage_DisposedSessionDoesNotFallBack()
    {
        var cliCalled = false;
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            WslcSdkClient.DeleteImageAsync("unused", _ =>
                Task.FromException<object>(new ObjectDisposedException("client")),
                NoImages, NoCliImages, (_, _) => { }, (_, _) =>
                {
                    cliCalled = true;
                    return Task.CompletedTask;
                }, CancellationToken.None));
        Assert.False(cliCalled);
    }

    [Fact]
    public async Task DeleteImage_CanceledAsSessionArrivesDoesNotQueryOrDelete()
    {
        using var cts = new CancellationTokenSource();
        var lookupCalled = false;
        var sdkDeleteCalled = false;
        var cliCalled = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WslcSdkClient.DeleteImageAsync("unused", _ =>
            {
                cts.Cancel();
                return Task.FromResult(new object());
            }, _ =>
            {
                lookupCalled = true;
                return new[] { "unused" };
            }, NoCliImages, (_, _) => sdkDeleteCalled = true, (_, _) =>
            {
                cliCalled = true;
                return Task.CompletedTask;
            }, cts.Token));
        Assert.False(lookupCalled);
        Assert.False(sdkDeleteCalled);
        Assert.False(cliCalled);
    }

    [Fact]
    public async Task DeleteImage_CanceledAfterLookupDoesNotStartSdkDeletion()
    {
        using var cts = new CancellationTokenSource();
        var sdkDeleteCalled = false;
        var cliCalled = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WslcSdkClient.DeleteImageAsync("unused", _ => Task.FromResult(new object()), _ =>
            {
                cts.Cancel();
                return new[] { "unused" };
            }, NoCliImages, (_, _) => sdkDeleteCalled = true, (_, _) =>
            {
                cliCalled = true;
                return Task.CompletedTask;
            }, cts.Token));
        Assert.False(sdkDeleteCalled);
        Assert.False(cliCalled);
    }

    [Fact]
    public async Task DeleteImage_CancelDuringSynchronousDeleteDoesNotPretendItStopped()
    {
        using var cts = new CancellationTokenSource();
        var sdkDeleteCalled = false;
        var cliCalled = false;
        await WslcSdkClient.DeleteImageAsync("unused", _ => Task.FromResult(new object()), _ => new[] { "unused" }, NoCliImages,
            (_, _) => { sdkDeleteCalled = true; cts.Cancel(); }, (_, _) =>
            {
                cliCalled = true;
                return Task.CompletedTask;
            }, cts.Token);
        Assert.True(sdkDeleteCalled);
        Assert.False(cliCalled);
    }

    [Fact]
    public async Task CapturedProcess_PreCanceledDoesNotLaunch()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var impossible = new ProcessStartInfo { FileName = "not-a-real-program.exe" };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WslcCli.RunCapturedProcessAsync(impossible, null, cts.Token));
    }

    [Fact]
    public async Task CapturedProcess_DrainsBothPipesBeforeFeedingInput()
    {
        using var cts = new CancellationTokenSource();
        Process? observed = null;
        var command = "for /L %i in (1,1,3000) do @(echo out-01234567890123456789&echo err-01234567890123456789 1>&2)" +
                      " & set /p answer= & echo DONE";
        var operation = WslcCli.RunCapturedProcessAsync(Command(command), "input\n", cts.Token,
            waitForExit: process => TrackParentAsync(process, handle => observed = handle));
        try
        {
            var result = await operation.WaitAsync(Timeout);
            Assert.Equal(0, result.Exit);
            Assert.Contains("out-01234567890123456789", result.Stdout);
            Assert.Contains("DONE", result.Stdout);
            Assert.Contains("err-01234567890123456789", result.Stderr);
            Assert.True(result.Stdout.Length > 40000);
            Assert.True(result.Stderr.Length > 40000);
        }
        finally
        {
            cts.Cancel();
            await StopAndDisposeAsync(observed);
            await operation.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default).WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task CapturedProcess_CancelKillsAndWaitsForTheParent()
    {
        using var cts = new CancellationTokenSource();
        Process? observed = null;
        var operation = WslcCli.RunCapturedProcessAsync(Command("pause >nul"), null, cts.Token,
            process => process.Kill(entireProcessTree: true),
            process => TrackParentAsync(process, handle => observed = handle));
        try
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(Timeout));
            Assert.NotNull(observed);
            Assert.True(observed.HasExited);
        }
        finally
        {
            cts.Cancel();
            await StopAndDisposeAsync(observed);
            await operation.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default).WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task CapturedProcess_DeniedKillKeepsWaitingUntilParentActuallyExits()
    {
        using var cts = new CancellationTokenSource();
        Process? observed = null;
        var operation = WslcCli.RunCapturedProcessAsync(Command("pause >nul"), null, cts.Token,
            _ => throw new InvalidOperationException("simulated kill refusal"),
            process => TrackParentAsync(process, handle => observed = handle));
        try
        {
            cts.Cancel();
            Assert.NotNull(observed);
            Assert.False(observed.HasExited);
            Assert.False(operation.IsCompleted);
            observed.Kill(entireProcessTree: true); // Test-only cleanup of the independently held process.
            var result = await operation.WaitAsync(Timeout);
            Assert.True(observed.HasExited);
            Assert.NotEqual(0, result.Exit); // No claim that our refused Kill succeeded.
        }
        finally
        {
            cts.Cancel();
            await StopAndDisposeAsync(observed);
            await operation.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default).WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task CapturedProcess_DeniedKillAllowsNaturalSuccess()
    {
        using var cts = new CancellationTokenSource();
        Process? observed = null;
        var operation = WslcCli.RunCapturedProcessAsync(Command("pause >nul & echo DONE"), null, cts.Token,
            process =>
            {
                process.StandardInput.WriteLine("continue");
                throw new InvalidOperationException("simulated kill refusal");
            }, process => TrackParentAsync(process, handle => observed = handle));
        try
        {
            cts.Cancel();
            var result = await operation.WaitAsync(Timeout);
            Assert.NotNull(observed);
            Assert.True(observed.HasExited);
            Assert.Equal(0, result.Exit);
            Assert.Contains("DONE", result.Stdout);
        }
        finally
        {
            cts.Cancel();
            await StopAndDisposeAsync(observed);
            await operation.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default).WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task CapturedProcess_AsyncWaitFailureStillReapsParentBeforeReporting()
    {
        Process? observed = null;
        var operation = WslcCli.RunCapturedProcessAsync(Command("pause >nul"), null, CancellationToken.None,
            _ => throw new InvalidOperationException("simulated kill refusal"),
            process =>
            {
                observed = IndependentHandle(process);
                return Task.FromException(new InvalidOperationException("simulated async wait failure"));
            });
        try
        {
            Assert.NotNull(observed);
            Assert.False(observed.HasExited);
            Assert.False(operation.IsCompleted);
            observed.Kill(entireProcessTree: true);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operation.WaitAsync(Timeout));
            Assert.Contains("simulated async wait failure", error.Message);
            Assert.True(observed.HasExited);
        }
        finally
        {
            await StopAndDisposeAsync(observed);
            await operation.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default).WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task CapturedProcess_FailedInputStillJoinsParentWait()
    {
        var releaseWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Process? observed = null;
        async Task WaitAfterRelease(Process process)
        {
            observed = IndependentHandle(process);
            await releaseWait.Task;
            await process.WaitForExitAsync();
        }
        // The process cannot exit until input begins, so WaitAfterRelease captures
        // a live handle before the intentionally oversized write breaks its pipe.
        var operation = WslcCli.RunCapturedProcessAsync(Command("pause >nul & exit /b 7"), new string('x', 8 * 1024 * 1024),
            CancellationToken.None, waitForExit: WaitAfterRelease);
        try
        {
            Assert.NotNull(observed);
            await observed.WaitForExitAsync().WaitAsync(Timeout);
            Assert.False(operation.IsCompleted);
            releaseWait.TrySetResult();
            await Assert.ThrowsAnyAsync<IOException>(() => operation.WaitAsync(Timeout));
            Assert.True(observed.HasExited);
        }
        finally
        {
            releaseWait.TrySetResult();
            await StopAndDisposeAsync(observed);
            await operation.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default).WaitAsync(Timeout);
        }
    }
}
