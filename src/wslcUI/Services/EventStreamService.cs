using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// <c>wslc events</c> 长驻事件流服务。
///
/// <para>
/// <b>为什么必须用异步逐行读</b>：<c>wslc events</c> 是**永不结束**的长驻进程
/// （实测 2026-10-02：即使带 <c>--since</c> / <c>--until</c>，回放完历史后它会
/// **继续流式输出、绝不自行退出**）。因此：
/// </para>
/// <list type="number">
///   <item><b>绝不能 <c>ReadToEndAsync</c></b> —— 事件流永不 EOF，那会永久挂死
///         （且 <c>WaitForExit</c> 永远等不到）。</item>
///   <item>必须 <c>OutputDataReceived</c> + <c>BeginOutputReadLine()</c> 逐行读
///         （写法照抄 <c>WslcCli.BuildImageAsync</c>）。</item>
///   <item><b>stderr 也必须并发排空</b>（<c>BeginErrorReadLine</c>）—— 这是本实现
///         最容易漏掉的一处：只读 stdout 而不管 stderr，wslc 报错时写满 stderr 的
///         4 KB 管道缓冲就会永久阻塞在写侧，UI 表现为「事件流突然不再更新」，
///         而且没有任何报错。<c>WslcCli.RunAsync</c> 用的是「两个 ReadToEndAsync
///         先启动再 WhenAll」，对一次性命令足够，但长驻流只能靠异步事件排空。</item>
/// </list>
///
/// <para>
/// <b>停止</b>：<see cref="Stop"/> 先摘掉事件处理器（防止 kill 之后仍有回调打到
/// 已释放的对象），再尽力 <c>Kill(entireProcessTree: true)</c> 并在后台回收父进程。
/// 系统拒绝终止或子进程已脱离时不能保证整个进程树退出。可重复调用（幂等）。
/// </para>
///
/// <para>
/// <b>为什么不进 <see cref="IWslcClient"/></b>：长驻资源不适合做成接口方法 ——
/// 接口方法应是「调一次、拿到结果、返回」。流服务的生命周期（Start/Stop/IsRunning）
/// 由应用窗口统一管理，留在具体类里由 ViewModel 直接持有。
/// 一次性历史回读走 <c>IWslcClient.ListEventsAsync</c>。
/// </para>
/// </summary>
internal sealed class EventStreamService : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<string?, ProcessStartInfo> _createStartInfo;
    private readonly Func<Process, Task> _reapStopped;
    private readonly Action<Process> _terminate;
    private Process? _proc;
    private CancellationTokenRegistration? _ctReg;
    private TaskCompletionSource? _stdoutEof;
    private TaskCompletionSource? _stderrEof;
    // Stop 不同步等待退出；新一轮启动必须等上一进程真正退出，而不只是摘掉引用。
    private Task _stopping = Task.CompletedTask;
    private bool _disposed;

    public EventStreamService() : this(CreateStartInfo) { }

    // 允许测试用短命令替代真实 wslc，避免启动引擎或依赖机器状态。
    internal EventStreamService(Func<string?, ProcessStartInfo> createStartInfo,
        Func<Process, Task>? reapStopped = null, Action<Process>? terminate = null)
    {
        _createStartInfo = createStartInfo;
        _reapStopped = reapStopped ?? ReapStoppedAsync;
        _terminate = terminate ?? Terminate;
    }

    /// <summary>本轮流尚未终止（自然退出由 Exited 回调确认）。</summary>
    public bool IsRunning
    {
        get { lock (_gate) return _proc is not null; }
    }

    /// <summary>每收到一条可解析事件时触发（在**后台线程**，订阅方需自行切 UI 线程）。</summary>
    public event EventHandler<ContainerEvent>? EventReceived;

    /// <summary>子进程写到 stderr 的内容（非空才触发），用于把 wslc 的错误透给 UI。</summary>
    public event EventHandler<string>? ErrorReceived;

    /// <summary>子进程意外退出时触发（参数为退出码）。用户主动 <see cref="Stop"/> 不会触发。</summary>
    public event EventHandler<int>? Exited;

    /// <summary>
    /// 启动事件流（长驻）。
    /// </summary>
    /// <param name="since">
    /// 历史回读窗口（如 <c>5m</c> / <c>2h</c>）。<c>null</c> = 只收新事件。
    /// 回读的历史与后续实时事件走同一条回调，UI 无需区分。
    /// </param>
    /// <param name="ct">取消令牌：取消等价于 <see cref="Stop"/>（杀进程），不抛异常。</param>
    /// <exception cref="InvalidOperationException">已在运行。</exception>
    /// <exception cref="FileNotFoundException">找不到 wslc.exe（与其它 CLI 桥接一致的引导文案）。</exception>
    public void Start(string? since = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (ct.IsCancellationRequested) return;
            if (!_stopping.IsCompleted)
                throw new InvalidOperationException("上一轮事件流仍在停止，请等待后重试。");
            if (!_stopping.IsCompletedSuccessfully)
                throw new InvalidOperationException("无法确认上一轮事件流已停止，拒绝重启。", _stopping.Exception?.GetBaseException());
            if (_proc is not null)
                throw new InvalidOperationException("事件流已在运行中，请先 Stop()。");

            var proc = Process.Start(_createStartInfo(since))
                ?? throw new InvalidOperationException("无法启动 wslc 进程。");
            _proc = proc;
            _stdoutEof = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _stderrEof = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                proc.OutputDataReceived += OnOutput;
                proc.ErrorDataReceived += OnError;
                // 先注册 Exited 再启用：短命进程可能早在这里之前就已退出。
                proc.Exited += OnExited;
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine(); // stderr 必须与 stdout 并发排空

                if (ct.CanBeCanceled)
                {
                    // 回调只停止它自己的进程，不会误杀已重启的新一轮。
                    var reg = ct.Register(static state =>
                    {
                        var (service, process) = ((EventStreamService, Process))state!;
                        service.Stop(process);
                    }, (this, proc));
                    // Register 在令牌已取消时可能同步执行回调。
                    if (ReferenceEquals(_proc, proc)) _ctReg = reg;
                    else reg.Unregister();
                }
                if (ReferenceEquals(_proc, proc)) proc.EnableRaisingEvents = true;
            }
            catch
            {
                Stop(proc);
                throw;
            }
        }
    }

    /// <summary>异步等上一轮结束后再启动；取消等待不会启动新进程。</summary>
    public async Task StartAsync(string? since = null, CancellationToken ct = default)
    {
        while (true)
        {
            Task stopping;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ct.ThrowIfCancellationRequested();
                stopping = _stopping;
                if (stopping.IsCompleted)
                {
                    // 在同一把锁下检查并创建进程，防止与 Stop/另一启动交错。
                    Start(since, ct);
                    return;
                }
            }
            // 不占用 UI 线程；即使等待失败，也回到 Start 的统一失败分支。
            try { await stopping.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* Start 会提供明确错误，并拒绝并发重启。 */ }
        }
    }

    private static ProcessStartInfo CreateStartInfo(string? since)
    {
        WslcCli.EnsureExe();
        var psi = new ProcessStartInfo
        {
            FileName = WslcCli.ExePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // GUI 进程没有控制台，必须显式 UTF-8 才能正确读取中文。
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("events");
        if (!string.IsNullOrWhiteSpace(since))
        {
            psi.ArgumentList.Add("--since");
            psi.ArgumentList.Add(since);
        }
        return psi;
    }

    /// <summary>
    /// 停止事件流并回收子进程。<b>幂等</b>：未运行时直接返回，可安全在
    /// 用户停止监听或窗口关闭时重复调用；页面切换不停止监听。
    /// </summary>
    public void Stop() => Stop(expected: null);

    private void Stop(Process? expected)
    {
        Process? proc;
        CancellationTokenRegistration? reg;
        TaskCompletionSource? stopped = null;
        Exception? terminationError = null;
        lock (_gate)
        {
            if (expected is not null && !ReferenceEquals(expected, _proc)) return;
            proc = _proc;
            reg = _ctReg;
            _proc = null;
            _ctReg = null;
            // 如果自然退出正在等待管道 EOF，让它尽快醒来并发现本轮已停止。
            _stdoutEof?.TrySetResult();
            _stderrEof?.TrySetResult();
            _stdoutEof = null;
            _stderrEof = null;
            if (proc is not null)
            {
                Detach(proc);
                // 先发布屏障；即使下面的进程树终止调用耗时，也不能启动下一轮。
                stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _stopping = stopped.Task;
                // 与摘除进程同锁，使并发的第二次 Stop 返回时也能确认已发起终止。
                // Kill(true) 不等待退出，但进程树枚举是同步系统操作，耗时无法严格保证。
                try { _terminate(proc); }
                catch (Exception ex) { terminationError = ex; }
            }
        }
        // Unregister 非阻塞，既避免回调等待自己，也避免锁之间的相互等待。
        if (reg is { } r) r.Unregister();
        if (proc is null) return;
        if (terminationError is null)
        {
            try
            {
                _ = CompleteReapingAsync(_reapStopped(proc), stopped!);
                return;
            }
            catch (Exception ex) { terminationError = ex; }
        }
        // 无法确认终止时 fail closed；不得让下一轮与可能存活的旧进程并发。
        AppLog.Warn("无法终止或回收事件监听进程，后续启动已禁用", terminationError);
        stopped!.TrySetException(terminationError);
        _ = Task.Run(proc.Dispose);
    }

    private void Detach(Process proc)
    {
        proc.OutputDataReceived -= OnOutput;
        proc.ErrorDataReceived -= OnError;
        proc.Exited -= OnExited;
    }

    private static void Terminate(Process proc)
    {
        if (proc.HasExited) return;
        try { proc.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (proc.HasExited) { }
        catch (System.ComponentModel.Win32Exception) when (proc.HasExited) { }
    }

    private static async Task CompleteReapingAsync(Task reaping, TaskCompletionSource stopped)
    {
        try
        {
            await reaping.ConfigureAwait(false);
            stopped.TrySetResult();
        }
        catch (Exception ex)
        {
            AppLog.Warn("无法确认事件监听进程已停止，后续启动已禁用", ex);
            stopped.TrySetException(ex);
        }
    }

    private static Task ReapStoppedAsync(Process proc)
    {
        // 只在后台确认父进程退出；不等待被继承的 stdout/stderr 管道 EOF。
        return Task.Run(() =>
        {
            try
            {
                while (!proc.HasExited) proc.WaitForExit(2000);
            }
            finally { proc.Dispose(); }
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
        lock (_gate)
        {
            EventReceived = null;
            ErrorReceived = null;
            Exited = null;
        }
    }

    // ---- 进程事件回调（均在后台线程）----

    private void OnOutput(object? sender, DataReceivedEventArgs e)
    {
        // 进程退出通知可能早于最后一行；自然退出前等待两条管道的 EOF。
        if (e.Data is null)
        {
            lock (_gate)
                if (ReferenceEquals(sender, _proc)) _stdoutEof?.TrySetResult();
            return;
        }
        // 解析失败返回 null（脏行不炸流），直接丢弃。
        var ev = EventLineParser.Parse(e.Data);
        if (ev is null) return;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(sender, _proc)) return;
            try { EventReceived?.Invoke(this, ev); }
            catch (Exception ex) { Debug.WriteLine($"[wslcUI] 事件订阅方处理失败: {ex}"); }
        }
    }

    private void OnError(object? sender, DataReceivedEventArgs e)
    {
        if (e.Data is null)
        {
            lock (_gate)
                if (ReferenceEquals(sender, _proc)) _stderrEof?.TrySetResult();
            return;
        }
        if (string.IsNullOrWhiteSpace(e.Data)) return;
        Debug.WriteLine($"[wslcUI] wslc events stderr: {e.Data}");
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(sender, _proc)) return;
            try { ErrorReceived?.Invoke(this, e.Data); }
            catch (Exception ex) { Debug.WriteLine($"[wslcUI] 错误订阅方处理失败: {ex}"); }
        }
    }

    private void OnExited(object? sender, EventArgs e)
    {
        if (sender is not Process proc) return;
        int code;
        Task drained;
        lock (_gate)
        {
            // 旧进程延迟到达的退出事件不能把新进程清空。
            if (_disposed || !ReferenceEquals(proc, _proc)) return;
            try { code = proc.ExitCode; }
            catch (InvalidOperationException) { code = -1; }
            drained = Task.WhenAll(_stdoutEof!.Task, _stderrEof!.Task);
        }
        _ = FinishNaturalExitAsync(proc, code, drained);
    }

    private async Task FinishNaturalExitAsync(Process proc, int code, Task drained)
    {
        // 子进程可能继承了管道句柄，不能无限等 EOF；正常退出则先送完尾部输出和错误。
        try { await drained.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { }

        CancellationTokenRegistration? reg;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(proc, _proc)) return;
            _proc = null;
            reg = _ctReg;
            _ctReg = null;
            _stdoutEof = null;
            _stderrEof = null;
            Detach(proc);
            try { Exited?.Invoke(this, code); }
            catch (Exception ex) { Debug.WriteLine($"[wslcUI] 退出订阅方处理失败: {ex}"); }
        }
        if (reg is { } r) r.Unregister();
        // 已确认进程自然退出；在后台释放句柄而不阻塞事件回调。
        _ = Task.Run(proc.Dispose);
    }
}
