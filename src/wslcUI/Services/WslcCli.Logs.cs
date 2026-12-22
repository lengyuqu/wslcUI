using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// v1.8.0 容器日志：结构化参数、一次性历史读取与实时跟踪进程。
/// 只使用本机 wslc 3.1.0.0 <c>logs --help</c> 实际声明的选项：
/// <c>--since</c> / <c>--until</c> / <c>-n</c> / <c>-f</c> 与容器目标。
/// 不使用 shell 拼接，全部经 <see cref="ProcessStartInfo.ArgumentList"/>。
/// </summary>
internal static partial class WslcCli
{
    internal static IReadOnlyList<string> BuildLogsArguments(ContainerLogQuery query, bool follow)
    {
        ArgumentNullException.ThrowIfNull(query);
        var id = NormalizeContainerId(query.ContainerId);
        if (!ContainerIdMatcher.IsUsable(id) || id.Length > 64)
            throw new ArgumentException("日志目标必须是 12–64 位十六进制容器 ID。", nameof(query));
        if (query.TailLines is < ContainerLogLimits.MinTailLines or > ContainerLogLimits.MaxTailLines)
            throw new ArgumentOutOfRangeException(nameof(query),
                $"最近行数必须在 {ContainerLogLimits.MinTailLines}–{ContainerLogLimits.MaxTailLines} 之间。");

        var args = new List<string> { "logs" };
        var since = (query.Since ?? "").Trim();
        var until = (query.Until ?? "").Trim();
        if (ContainsControl(since)) throw new ArgumentException("--since 不能包含控制字符。", nameof(query));
        if (ContainsControl(until)) throw new ArgumentException("--until 不能包含控制字符。", nameof(query));
        if (since.Length > 0)
        {
            args.Add("--since");
            args.Add(since);
        }
        if (until.Length > 0)
        {
            args.Add("--until");
            args.Add(until);
        }
        args.Add("-n");
        args.Add(query.TailLines.ToString(CultureInfo.InvariantCulture));
        if (follow) args.Add("-f");
        args.Add(id);
        return args;
    }

    private static bool ContainsControl(string value)
    {
        foreach (var c in value)
            if (char.IsControl(c)) return true;
        return false;
    }

    private static ProcessStartInfo BuildLogStartInfo(ContainerLogQuery query, bool follow)
    {
        EnsureExe();
        var psi = new ProcessStartInfo
        {
            FileName = ExePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // 不设置 StandardOutputEncoding：日志按原始字节读取，由有状态 UTF-8 解码器
            // 处理跨块字符、CRLF 与不完整末行。
        };
        foreach (var arg in BuildLogsArguments(query, follow))
            psi.ArgumentList.Add(arg);
        return psi;
    }

    /// <summary>一次性读取最近 N 行历史日志（受行数/字符/单行容量约束）。</summary>
    public static Task<ContainerLogReadResult> GetContainerLogsAsync(
        ContainerLogQuery query, CancellationToken ct) =>
        ReadLogProcessAsync(BuildLogStartInfo(query, follow: false), query, ct);

    internal static async Task<ContainerLogReadResult> ReadLogProcessAsync(
        ProcessStartInfo psi, ContainerLogQuery query, CancellationToken ct,
        Action<Process>? terminate = null, Func<Process, Task>? waitForExit = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!psi.RedirectStandardOutput || !psi.RedirectStandardError)
            throw new ArgumentException("进程必须重定向 stdout 与 stderr。", nameof(psi));
        if (query.TailLines is < ContainerLogLimits.MinTailLines or > ContainerLogLimits.MaxTailLines)
            throw new ArgumentOutOfRangeException(nameof(query));

        using var proc = new Process { StartInfo = psi };
        var gate = new object();
        var killedForCancellation = false;
        void TryKill(bool forCancellation)
        {
            lock (gate)
            {
                try
                {
                    if (proc.HasExited) return;
                    if (terminate is null) proc.Kill(entireProcessTree: true);
                    else terminate(proc);
                    if (forCancellation) killedForCancellation = true;
                }
                catch { /* 系统拒绝或退出竞态：继续等待回收，不提前返回。 */ }
            }
        }

        using var registration = ct.Register(() => TryKill(true));
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!proc.Start()) throw new InvalidOperationException("无法启动 wslc 日志进程。");
            if (ct.IsCancellationRequested) TryKill(true);
        }

        async Task WaitForParentAsync()
        {
            try
            {
                await (waitForExit is null ? proc.WaitForExitAsync() : waitForExit(proc)).ConfigureAwait(false);
            }
            catch (Exception asyncWaitError)
            {
                TryKill(false);
                try { await Task.Run(() => proc.WaitForExit()).ConfigureAwait(false); }
                catch (Exception syncWaitError)
                {
                    throw new AggregateException("无法确认 wslc 日志进程已退出。", asyncWaitError, syncWaitError);
                }
                throw;
            }
        }

        var buffer = new LogBuffer(query.TailLines, ContainerLogLimits.MaxBufferChars,
            ContainerLogLimits.MaxLineChars);
        var diagnostics = new StringBuilder();

        async Task DrainStdoutAsync()
        {
            var decoder = new LogLineDecoder(ContainerLogLimits.MaxLineChars);
            var bytes = new byte[8192];
            var emitted = new List<DecodedLogLine>();
            try
            {
                while (true)
                {
                    var count = await proc.StandardOutput.BaseStream
                        .ReadAsync(bytes.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                    if (count == 0) break;
                    decoder.Feed(bytes.AsSpan(0, count), emitted.Add);
                    if (emitted.Count > 0)
                    {
                        buffer.AddRange(ToLogLines(emitted));
                        emitted.Clear();
                    }
                }
                decoder.Complete(emitted.Add);
                if (emitted.Count > 0) buffer.AddRange(ToLogLines(emitted));
            }
            catch
            {
                TryKill(false);
                throw;
            }
        }

        async Task DrainStderrAsync()
        {
            var decoder = new LogLineDecoder(Math.Min(ContainerLogLimits.MaxLineChars, 2048));
            var bytes = new byte[4096];
            var emitted = new List<DecodedLogLine>();
            try
            {
                while (true)
                {
                    var count = await proc.StandardError.BaseStream
                        .ReadAsync(bytes.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                    if (count == 0) break;
                    decoder.Feed(bytes.AsSpan(0, count), emitted.Add);
                    if (emitted.Count > 0)
                    {
                        AppendDiagnostics(diagnostics, emitted);
                        emitted.Clear();
                    }
                }
                decoder.Complete(emitted.Add);
                if (emitted.Count > 0) AppendDiagnostics(diagnostics, emitted);
            }
            catch
            {
                TryKill(false);
                throw;
            }
        }

        var stdoutTask = DrainStdoutAsync();
        var stderrTask = DrainStderrAsync();
        var exitTask = WaitForParentAsync();
        var allTasks = Task.WhenAll(stdoutTask, stderrTask, exitTask);
        try
        {
            await allTasks.ConfigureAwait(false);
        }
        catch
        {
            if (allTasks.Exception is { InnerExceptions.Count: > 1 } errors)
                throw errors;
            throw;
        }

        var exitCode = proc.ExitCode;
        if ((killedForCancellation && exitCode != 0) || ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);
        var diagnosticsText = diagnostics.ToString().Trim();
        if (exitCode != 0)
        {
            var reason = diagnosticsText.Length > 0 ? diagnosticsText : "无 stderr 输出";
            throw new InvalidOperationException($"wslc logs 失败 (exit {exitCode}): {reason}");
        }

        return new ContainerLogReadResult(
            buffer.Snapshot(), diagnosticsText, buffer.DroppedLines, buffer.DroppedChars,
            buffer.TruncatedLines);
    }

    private static List<LogLine> ToLogLines(List<DecodedLogLine> decoded)
    {
        var lines = new List<LogLine>(decoded.Count);
        foreach (var line in decoded) lines.Add(new LogLine(line.Text, line.Truncated));
        return lines;
    }

    private static void AppendDiagnostics(StringBuilder target, List<DecodedLogLine> decoded)
    {
        foreach (var line in decoded)
        {
            if (target.Length >= ContainerLogLimits.MaxDiagnosticsChars) return;
            var remaining = ContainerLogLimits.MaxDiagnosticsChars - target.Length;
            var text = line.Text;
            if (text.Length > remaining) text = text[..remaining];
            target.Append(text);
            if (line.Truncated && target.Length < ContainerLogLimits.MaxDiagnosticsChars)
                target.Append(" …[已截断]");
            if (target.Length < ContainerLogLimits.MaxDiagnosticsChars) target.Append('\n');
        }
    }

    /// <summary>实时跟踪：并发排空 stdout/stderr，stdout 解码为日志行；stderr 仅作诊断。</summary>
    public static IAsyncEnumerable<ContainerLogStreamEvent> FollowContainerLogsAsync(
        ContainerLogQuery query, CancellationToken ct = default) =>
        FollowLogProcessAsync(BuildLogStartInfo(query, follow: true),
            ContainerLogLimits.MaxLineChars, ct);

    internal static async IAsyncEnumerable<ContainerLogStreamEvent> FollowLogProcessAsync(
        ProcessStartInfo psi, int maxLineChars,
        [EnumeratorCancellation] CancellationToken ct,
        Action<Process>? terminate = null, Func<Process, Task>? waitForExit = null)
    {
        if (!psi.RedirectStandardOutput || !psi.RedirectStandardError)
            throw new ArgumentException("进程必须重定向 stdout 与 stderr。", nameof(psi));
        if (maxLineChars < 1) throw new ArgumentOutOfRangeException(nameof(maxLineChars));
        ct.ThrowIfCancellationRequested();

        // 有界通道：消费者（VM 后台泵）暂时跟不上时对 stdout/stderr 读取施加背压，
        // 不把进程输出无限堆进内存；VM 到 UI 之间另有丢最旧的有界队列。
        var channel = Channel.CreateBounded<ContainerLogStreamEvent>(
            new BoundedChannelOptions(512)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Process? proc = null;
        var gate = new object();
        var killedForCancellation = false;
        void TryKill(bool forCancellation)
        {
            lock (gate)
            {
                try
                {
                    if (proc is null || proc.HasExited) return;
                    if (terminate is null) proc.Kill(entireProcessTree: true);
                    else terminate(proc);
                    if (forCancellation) killedForCancellation = true;
                }
                catch { /* 继续等待父进程退出；不提前宣称已回收。 */ }
            }
        }

        using var registration = linked.Token.Register(() => TryKill(true));
        try
        {
            lock (gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                proc = new Process { StartInfo = psi };
                if (!proc.Start()) throw new InvalidOperationException("无法启动 wslc 日志进程。");
                if (linked.IsCancellationRequested) TryKill(true);
            }
        }
        catch
        {
            proc?.Dispose();
            throw;
        }

        var process = proc;
        Exception? stdoutError = null;
        Exception? stderrError = null;
        Exception? exitError = null;
        var stderrText = new StringBuilder();

        async Task ReadStdoutAsync()
        {
            var decoder = new LogLineDecoder(maxLineChars);
            var bytes = new byte[8192];
            var emitted = new List<DecodedLogLine>();
            try
            {
                while (true)
                {
                    var count = await process.StandardOutput.BaseStream
                        .ReadAsync(bytes.AsMemory(), linked.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    decoder.Feed(bytes.AsSpan(0, count), emitted.Add);
                    if (emitted.Count > 0)
                    {
                        foreach (var line in emitted)
                            await channel.Writer.WriteAsync(
                                ContainerLogStreamEvent.FromLine(new LogLine(line.Text, line.Truncated)),
                                linked.Token).ConfigureAwait(false);
                        emitted.Clear();
                    }
                }
                decoder.Complete(emitted.Add);
                foreach (var line in emitted)
                    await channel.Writer.WriteAsync(
                        ContainerLogStreamEvent.FromLine(new LogLine(line.Text, line.Truncated)),
                        linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (linked.IsCancellationRequested &&
                ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
                // 取消/关闭路径：finally 会等待父进程退出后统一清理。
            }
            catch (Exception ex)
            {
                stdoutError = ex;
                TryKill(false);
            }
        }

        async Task ReadStderrAsync()
        {
            var decoder = new LogLineDecoder(Math.Min(maxLineChars, 2048));
            var bytes = new byte[4096];
            var emitted = new List<DecodedLogLine>();
            try
            {
                while (true)
                {
                    var count = await process.StandardError.BaseStream
                        .ReadAsync(bytes.AsMemory(), linked.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    decoder.Feed(bytes.AsSpan(0, count), emitted.Add);
                    if (emitted.Count > 0)
                    {
                        AppendDiagnostics(stderrText, emitted);
                        emitted.Clear();
                    }
                }
                decoder.Complete(emitted.Add);
                if (emitted.Count > 0) AppendDiagnostics(stderrText, emitted);
            }
            catch (Exception ex) when (linked.IsCancellationRequested &&
                ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
            }
            catch (Exception ex)
            {
                stderrError = ex;
                TryKill(false);
            }
        }

        async Task WaitForExitAsync()
        {
            try
            {
                await (waitForExit is null ? process.WaitForExitAsync() : waitForExit(process))
                    .ConfigureAwait(false);
            }
            catch (Exception asyncWaitError)
            {
                TryKill(false);
                try { await Task.Run(() => process.WaitForExit()).ConfigureAwait(false); }
                catch (Exception syncWaitError)
                {
                    exitError = new AggregateException("无法确认 wslc 日志进程已退出。",
                        asyncWaitError, syncWaitError);
                    return;
                }
                exitError = asyncWaitError;
            }
        }

        var stdoutTask = Task.Run(ReadStdoutAsync);
        var stderrTask = Task.Run(ReadStderrAsync);
        var exitTask = Task.Run(WaitForExitAsync);
        var pumpTask = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(stdoutTask, stderrTask, exitTask).ConfigureAwait(false);
                var readError = stdoutError ?? stderrError;
                if (readError is not null)
                {
                    channel.Writer.TryComplete(readError);
                    return;
                }
                if (exitError is not null)
                {
                    channel.Writer.TryComplete(exitError);
                    return;
                }
                var diagnostics = stderrText.ToString().Trim();
                if (diagnostics.Length > 0)
                {
                    await channel.Writer.WriteAsync(
                        ContainerLogStreamEvent.FromDiagnostic(diagnostics), linked.Token).ConfigureAwait(false);
                }
                int exitCode;
                try { exitCode = process.ExitCode; }
                catch (InvalidOperationException) { exitCode = -1; }
                await channel.Writer.WriteAsync(
                    ContainerLogStreamEvent.FromExit(exitCode), linked.Token).ConfigureAwait(false);
                channel.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                _ = killedForCancellation;
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        });

        try
        {
            await foreach (var ev in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return ev;
        }
        finally
        {
            // 无论是正常完成、消费者提前退出还是取消，都先终止并等待父进程，
            // 再等待三个读取/退出任务，保证迭代结束时没有遗留子进程或后台任务。
            linked.Cancel();
            TryKill(true);
            try { await exitTask.ConfigureAwait(false); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask, pumpTask).ConfigureAwait(false); } catch { }
            registration.Dispose();
            process.Dispose();
        }
    }
}
