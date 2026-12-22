using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;
using wslcUI.Models;
using wslcUI.Services;

namespace wslcUI.ViewModels;

/// <summary>
/// 构建页的页面级 ViewModel（<c>wslc build -t</c>）。
///
/// <para>
/// 从 <see cref="MainViewModel"/> 拆出来的第二个子 VM。构建流程只需要
/// <see cref="IWslcClient.BuildImageAsync"/> 一条命令和一个取消令牌，
/// 与容器 / 镜像 / 网络 / 卷的状态完全无关。
/// </para>
///
/// <para>
/// 与外壳的耦合全部走上抛：忙碌联动进度条（<see cref="BusyChanged"/>）、
/// 状态栏文案（<see cref="StatusRequested"/>）、错误格式化（<see cref="ErrorRaised"/>）、
/// 成功时收起提示条（<see cref="Succeeded"/>）。子 VM 不碰 InfoBar 的具体状态。
/// </para>
/// </summary>
public sealed partial class BuildViewModel : ObservableObject
{
    private readonly IWslcClient _client;
    private readonly IResourceAccess _resources;
    private readonly Action<Exception> _observerErrorLogger;
    private bool _globalBusy;

    /// <summary>忙碌状态变化（联动外壳的进度条与全局命令可用性）。</summary>
    public event EventHandler<bool>? BusyChanged;

    /// <summary>请求写状态栏文本。</summary>
    public event EventHandler<string>? StatusRequested;

    /// <summary>请求收起提示条（操作成功）。</summary>
    public event EventHandler? Succeeded;

    /// <summary>请求按统一规则报错。</summary>
    public event EventHandler<Exception>? ErrorRaised;

    /// <summary>Owner window handle，FolderPicker 必须挂在窗口上（WinUI 3 unpackaged）。</summary>
    public IntPtr OwnerHandle { get; set; }

    [ObservableProperty] public partial string BuildContext { get; set; } = "";
    [ObservableProperty] public partial string BuildTag { get; set; } = "myimage:latest";
    [ObservableProperty] public partial string BuildOutput { get; set; } = "";

    [ObservableProperty] public partial bool HasBuildOutput { get; set; }
    [ObservableProperty] public partial bool CanBuild { get; set; }
    [ObservableProperty] public partial ImageInfo? BuiltImage { get; set; }
    [ObservableProperty] public partial bool CanRunBuiltImage { get; set; }
    private bool _isBuilding;
    public bool IsBuilding
    {
        get => _isBuilding;
        set
        {
            if (_isBuilding == value) return;
            OnPropertyChanging();
            _isBuilding = value;
            RecomputeCanBuild();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCancel));
        }
    }

    /// <summary>构建进行中时显示「取消」。</summary>
    public bool CanCancel => IsBuilding && _cts is not null && !_cts.IsCancellationRequested;

    // 构建自己的取消链：与主刷新互不干扰（同主 VM 的 BeginOp 语义）。
    private CancellationTokenSource? _cts;

    public BuildViewModel(IWslcClient client, IResourceAccess resources)
        : this(client, resources, ex => AppLog.Error("构建界面通知异常", ex)) { }

    internal BuildViewModel(IWslcClient client, IResourceAccess resources, Action<Exception> observerErrorLogger)
    {
        _client = client;
        _resources = resources;
        _observerErrorLogger = observerErrorLogger;
    }

    public void SetGlobalBusy(bool busy)
    {
        _globalBusy = busy;
        RecomputeCanBuild();
    }

    partial void OnBuildOutputChanged(string value) => HasBuildOutput = !string.IsNullOrEmpty(value);

    partial void OnBuildContextChanged(string value) => RecomputeCanBuild();

    partial void OnBuildTagChanged(string value) => RecomputeCanBuild();

    private void RecomputeCanBuild() =>
        CanBuild = !IsBuilding && _cts is null && !_globalBusy && !_resources.IsBusy
                   && !string.IsNullOrWhiteSpace(BuildContext)
                   && !string.IsNullOrWhiteSpace(BuildTag);

    [RelayCommand]
    private async Task PickBuildContextAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        // WinUI 3 unpackaged: the picker must be parented to our window.
        if (OwnerHandle != IntPtr.Zero)
            InitializeWithWindow.Initialize(picker, OwnerHandle);
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
            BuildContext = folder.Path;
    }

    [RelayCommand]
    private async Task BuildImageAsync()
    {
        var ctx = BuildContext.Trim();
        var tag = BuildTag.Trim();
        if (_cts is not null || IsBuilding || _globalBusy || _resources.IsBusy ||
            string.IsNullOrWhiteSpace(ctx) || string.IsNullOrWhiteSpace(tag)) return;

        // Claim the operation before IsBuilding's synchronous property-change
        // notifications can reenter this command.
        var operation = new CancellationTokenSource();
        _cts = operation;
        var ct = operation.Token;
        var acceptingProgress = true;
        BufferedLineProgress? progress = null;
        var completionErrors = new DeferredObserverError(_observerErrorLogger);
        var outcome = "构建未完成";
        var backendStarted = false;
        var backendSucceeded = false;
        try
        {
            // Publish global busy before IsBuilding's notifications can start an
            // operation on another page. _cts already guards this page's reentry.
            BusyEventNotifier.Publish(this, BusyChanged, true, _observerErrorLogger);
            IsBuilding = true;
            StatusRequested?.Invoke(this, $"构建 {tag} …");
            BuildOutput = "";
            BuiltImage = null;
            CanRunBuiltImage = false;
            progress = new BufferedLineProgress(lines =>
            {
                if (!acceptingProgress || !ReferenceEquals(_cts, operation) || ct.IsCancellationRequested) return;
                BuildOutput = BoundedOutput.Append(BuildOutput, lines);
                var last = lines.TrimEnd('\n', '\r');
                if (last.Length > 200) last = last[^200..];
                StatusRequested?.Invoke(this, $"构建 {tag}: {last}");
            }, _observerErrorLogger);
            ct.ThrowIfCancellationRequested();
            backendStarted = true;
            await _client.BuildImageAsync(ctx, tag, progress, ct);
            backendSucceeded = true;
            // The build has succeeded: a synchronous output or success observer
            // must not prevent the independent image refresh or be reported as
            // a backend failure. Deliver the remaining completion signals first.
            completionErrors.Try(() => progress!.Complete());
            acceptingProgress = false;
            outcome = $"镜像 {tag} 构建完成";
            completionErrors.Publish(this, Succeeded);
            Exception? refreshFailure = null;
            try
            {
                await _resources.RefreshImagesAsync();
            }
            catch (Exception ex)
            {
                refreshFailure = ex;
            }
            if (refreshFailure is null)
            {
                outcome = ct.IsCancellationRequested
                    ? $"镜像 {tag} 已构建完成（取消未生效）"
                    : $"镜像 {tag} 构建完成";
                completionErrors.Publish(this, StatusRequested, outcome);
            }
            else
            {
                outcome = $"镜像 {tag} 构建完成，但镜像列表刷新失败：{refreshFailure.Message}";
                completionErrors.Publish(this, StatusRequested, $"镜像 {tag} 构建完成，但镜像列表刷新失败");
                completionErrors.Publish<Exception>(this, ErrorRaised,
                    new InvalidOperationException("镜像构建已成功，但镜像列表刷新失败。", refreshFailure));
            }
            BuiltImage = FindBuiltImage(tag);
            CanRunBuiltImage = BuiltImage?.IsRunnable == true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            completionErrors.Try(() => progress?.Complete());
            outcome = "构建已取消";
            completionErrors.Publish(this, StatusRequested, outcome);
        }
        catch (Exception ex)
        {
            completionErrors.Try(() => progress?.Complete());
            outcome = $"构建未完成：{ex.Message}";
            ObserverErrorLog.Write(_observerErrorLogger, ex);
            completionErrors.Publish(this, ErrorRaised, ex);
        }
        finally
        {
            completionErrors.Try(() => progress?.Complete());
            acceptingProgress = false;
            if (backendStarted && !backendSucceeded)
            {
                // A failed or canceled build may have created an image before
                // the backend returned. Refresh independently of its token and
                // retain both the operation and refresh diagnoses.
                try { await _resources.RefreshImagesAsync(); }
                catch (Exception ex)
                {
                    var message = $"{outcome}；镜像状态可能已变化，但镜像列表刷新失败";
                    outcome = $"{message}：{ex.Message}";
                    completionErrors.Publish(this, StatusRequested, message);
                    completionErrors.Publish<Exception>(this, ErrorRaised, new InvalidOperationException(message, ex));
                }
            }
            completionErrors.Try(() => IsBuilding = false);
            _isBuilding = false;
            completionErrors.Publish(this, BusyChanged, false);
            if (ReferenceEquals(_cts, operation)) _cts = null;
            completionErrors.Try(operation.Dispose);
            completionErrors.Try(RecomputeCanBuild);
        }
        completionErrors.Report(this, ErrorRaised, outcome);
    }

    /// <summary>
    /// 取消进行中的构建（能力吸收自 wslstack 的任务取消）：取消令牌会让
    /// <see cref="WslcCli"/> 杀掉整个 wslc 进程树。取消以「操作已取消」提示呈现，
    /// 不当错误上报（<see cref="MainViewModel.ShowError"/> 已区分）。
    /// </summary>
    [RelayCommand]
    private void CancelBuild()
    {
        var operation = _cts;
        if (operation is null || operation.IsCancellationRequested) return;
        operation.Cancel();
        if (!ReferenceEquals(_cts, operation)) return;
        OnPropertyChanged(nameof(CanCancel));
        StatusRequested?.Invoke(this, "已请求取消，等待构建进程退出…");
    }

    private ImageInfo? FindBuiltImage(string tag)
    {
        var matches = _resources.Images.Where(i =>
            i.SourceKind == ImageSourceKind.CliDefaultSession &&
            string.Equals(i.Reference, tag, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}

// Completion notifications are external code. Preserve their first exception,
// but do not let it suppress an already-required refresh or later diagnostics.
internal sealed class DeferredObserverError
{
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _first;
    private readonly Action<Exception>? _logger;

    internal DeferredObserverError(Action<Exception>? logger = null) => _logger = logger;

    internal void Try(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            _first ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            if (_logger is not null) ObserverErrorLog.Write(_logger, ex);
        }
    }

    internal void Publish(object sender, EventHandler? handlers)
    {
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
            Try(() => handler(sender, EventArgs.Empty));
    }

    internal void Publish<T>(object sender, EventHandler<T>? handlers, T value)
    {
        if (handlers is null) return;
        foreach (EventHandler<T> handler in handlers.GetInvocationList())
            Try(() => handler(sender, value));
    }

    internal void ThrowIfAny() => _first?.Throw();

    // Report once, after cleanup. Wrapping an observer's OperationCanceledException
    // prevents the shell from confusing it with cancellation of the operation.
    internal void Report(object sender, EventHandler<Exception>? handlers, string outcome)
    {
        if (_first is null) return;
        var first = _first.SourceException;
        Publish<Exception>(sender, handlers,
            new InvalidOperationException($"{outcome}；界面通知发生异常：{first.Message}。详见日志。", first));
    }
}

internal static class ObserverErrorLog
{
    internal static void Write(Action<Exception> logger, Exception ex)
    {
        try { logger(ex); }
        catch (Exception logError)
        {
            AppLog.Error("界面通知异常", ex);
            AppLog.Error("记录界面通知异常失败", logError);
        }
    }
}

// One throwing observer must not prevent the shell (or another observer) from
// receiving the matching busy release. Preserve the first error after delivery.
internal static class BusyEventNotifier
{
    internal static void Publish(object sender, EventHandler<bool>? handlers, bool busy, Action<Exception>? logger = null)
    {
        Exception? first = null;
        if (handlers is not null)
        {
            foreach (EventHandler<bool> handler in handlers.GetInvocationList())
            {
                try { handler(sender, busy); }
                catch (Exception ex)
                {
                    first ??= ex;
                    if (logger is not null) ObserverErrorLog.Write(logger, ex);
                }
            }
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}

/// <summary>Keep both the UI log and the queued background-to-UI batch bounded.</summary>
internal static class BoundedOutput
{
    internal const int MaxChars = 64 * 1024;
    private const string Prefix = "…较早的输出已截断…\n";

    internal static string Append(string text, string addition)
    {
        if (addition.Length >= MaxChars - Prefix.Length)
            return Prefix + addition[^(MaxChars - Prefix.Length)..];
        var combined = text + addition;
        if (combined.Length <= MaxChars) return combined;
        return Prefix + combined[^(MaxChars - Prefix.Length)..];
    }
}

/// <summary>Coalesces fast CLI output into at most one pending UI callback.</summary>
internal sealed class BufferedLineProgress : IProgress<string>
{
    private readonly SynchronizationContext _context = SynchronizationContext.Current ?? new SynchronizationContext();
    private readonly Action<string> _consume;
    private readonly Action<Exception> _logger;
    private readonly object _sync = new();
    private string _pending = "";
    private bool _scheduled;
    private bool _complete;
    private long _scheduleGeneration;
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _failure;

    internal BufferedLineProgress(Action<string> consume, Action<Exception>? logger = null)
    {
        _consume = consume;
        _logger = logger ?? (ex => AppLog.Error("进度通知异常", ex));
    }

    public void Report(string line)
    {
        long generation;
        lock (_sync)
        {
            if (_complete) return;
            if (line.Length >= BoundedOutput.MaxChars)
                line = line[^BoundedOutput.MaxChars..];
            _pending = BoundedOutput.Append(_pending, line + "\n");
            if (_scheduled) return;
            _scheduled = true;
            generation = ++_scheduleGeneration;
        }
        try { _context.Post(_ => Drain(generation), null); }
        catch (Exception ex)
        {
            lock (_sync)
            {
                // A context may enqueue and then throw; invalidate only this
                // post, not a newer one created by a reentrant delivery.
                if (_scheduleGeneration == generation) _scheduled = false;
                RecordFailure(ex);
            }
        }
    }

    private void Drain(long generation)
    {
        lock (_sync)
        {
            if (_complete || !_scheduled || _scheduleGeneration != generation) return;
            var batch = _pending;
            _pending = "";
            _scheduled = false;
            // Serialize delivery with Complete even when no UI synchronization
            // context was installed and callbacks run on different threads.
            if (batch.Length != 0) Consume(batch);
        }
    }

    private void Consume(string batch)
    {
        try { _consume(batch); }
        catch (Exception ex)
        {
            // A posted callback must never propagate an observer exception to
            // the dispatcher. Complete delivers the first one synchronously.
            RecordFailure(ex);
        }
    }

    private void RecordFailure(Exception ex)
    {
        _failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
        ObserverErrorLog.Write(_logger, ex);
    }

    internal void Complete()
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure;
        lock (_sync)
        {
            if (_complete) return;
            _complete = true;
            var batch = _pending;
            _pending = "";
            if (batch.Length != 0) Consume(batch);
            failure = _failure;
        }
        failure?.Throw();
    }
}
