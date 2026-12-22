using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using wslcUI.Models;
using wslcUI.Services;

namespace wslcUI.ViewModels;

public enum LogConnectionState
{
    Idle,
    LoadingHistory,
    Ready,
    Starting,
    Following,
    Stopping,
    Stopped,
    Completed,
    Failed,
    TargetInvalid,
    VerificationFailed,
    Unsupported,
}

/// <summary>
/// 单容器日志查看/实时跟踪的页面级 ViewModel（v1.8.0）。
///
/// <para>
/// 职责：捕获并反复复验目标的可信 ID；区分历史读取、实时跟踪、主动停止、异常退出、
/// 目标失效与后端不支持；有界缓冲 + 后台有界队列 + 批量 UI 刷新；搜索/暂停滚动/清空显示；
/// 目标切换、抽屉关闭与 Dispose 时取消并等待日志任务/进程回收。
/// </para>
/// <para>
/// 旧 <see cref="IWslcClient"/> 实现若未实现 <see cref="IContainerLogsClient"/>，
/// 仍保留 MainViewModel 的一次性 GetLogsAsync 兼容路径；本 VM 对这类后端显示“不支持”。
/// </para>
/// </summary>
public partial class LogsViewModel : ObservableObject, IDisposable
{
    private sealed record TargetLease(string Name, string Id, bool IsRunning);

    private sealed class FollowSession
    {
        public FollowSession(long id, int generation, TargetLease lease, int tailLines)
        {
            Id = id;
            Generation = generation;
            Lease = lease;
            TailLines = tailLines;
            Queue = new BoundedLogQueue();
        }

        public long Id { get; }
        public int Generation { get; }
        public TargetLease Lease { get; set; }
        public int TailLines { get; }
        public CancellationTokenSource Cts { get; } = new();
        public BoundedLogQueue Queue { get; }
        public Task? Task { get; set; }
        public bool UserStopped { get; set; }
        public bool Finished { get; set; }
        public bool Discarded { get; set; }
        public bool CleanupFailed { get; set; }
        public Exception? Error { get; set; }
        public StringBuilder Diagnostics { get; } = new();
    }

    private enum TargetCheckStatus
    {
        Valid,
        InvalidId,
        Missing,
        Ambiguous,
        NameChanged,
        ListUnusable,
        QueryFailed,
    }

    private sealed record TargetCheck(
        TargetCheckStatus Status, TargetLease? Resolved, bool IsRunning, string Message);

    private sealed record FollowOutcome(
        LogConnectionState State, string StatusText, string EmptyMessage, bool InvalidateTarget);

    private static readonly int[] TailLineCounts = { 100, 500, 1000, 5000 };

    private readonly IWslcClient _client;
    private readonly IContainerLogsClient? _logsClient;
    private readonly ILogUiScheduler _ui;
    private readonly object _gate = new();
    private readonly object _uiGate = new();
    private readonly LogBuffer _buffer = new(
        ContainerLogLimits.MaxBufferLines,
        ContainerLogLimits.MaxBufferChars,
        ContainerLogLimits.MaxLineChars);

    private int _generation;
    private long _sessionSequence;
    private TargetLease? _target;
    private CancellationTokenSource? _historyCts;
    private Task? _historyTask;
    private FollowSession? _follow;
    private Task _cleanupTask = Task.CompletedTask;
    private bool _disposed;
    private bool _blocked;
    private bool _suppressSearchRebuild;

    private bool _hasValidTarget;
    private bool _targetRunning;
    private string _filter = "";
    private string _emptyMessage = "请选择一个容器后查看日志。";
    private long _preBufferDroppedLines;
    private long _preBufferDroppedChars;
    private long _queueDroppedLines;
    private long _queueDroppedChars;

    public ObservableCollection<LogLine> VisibleLines { get; } = new();
    public IReadOnlyList<string> TailLineOptions { get; } = new[]
    {
        "最近 100 行", "最近 500 行", "最近 1000 行", "最近 5000 行",
    };

    [ObservableProperty] public partial int SelectedTailIndex { get; set; } = 1;
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial bool AutoScroll { get; set; } = true;
    [ObservableProperty] public partial bool IsUserReadingOldLogs { get; set; }
    [ObservableProperty] public partial string TargetName { get; set; } = "";
    [ObservableProperty] public partial string TargetId { get; set; } = "";
    [ObservableProperty] public partial string TargetDisplay { get; set; } = "未选择容器";
    [ObservableProperty] public partial string TargetTooltip { get; set; } = "";
    [ObservableProperty] public partial string ConnectionStatusText { get; set; } = "未加载";
    [ObservableProperty] public partial LogConnectionState ConnectionState { get; set; } = LogConnectionState.Idle;
    [ObservableProperty] public partial string EmptyStateText { get; set; } = "请选择一个容器后查看日志。";
    [ObservableProperty] public partial bool ShowEmptyState { get; set; } = true;
    [ObservableProperty] public partial string CapacityNotice { get; set; } = "";
    [ObservableProperty] public partial bool HasCapacityNotice { get; set; }
    [ObservableProperty] public partial string SearchSummary { get; set; } = "当前缓冲区 0 行";
    [ObservableProperty] public partial string ScrollPauseNotice { get; set; } = "";
    [ObservableProperty] public partial string DiagnosticsText { get; set; } = "";
    [ObservableProperty] public partial bool HasDiagnostics { get; set; }

    public string SearchScopeText => "搜索仅作用于已加载缓冲区（不代表容器全部历史）";
    public int SelectedTailLines => TailLineCounts[Math.Clamp(SelectedTailIndex, 0, TailLineCounts.Length - 1)];
    public int BufferedLineCount => _buffer.Count;
    public int MatchedLineCount => VisibleLines.Count;
    public long DroppedLineCount =>
        _buffer.DroppedLines + _preBufferDroppedLines + _queueDroppedLines;
    public long QueueDroppedLineCount => _queueDroppedLines;
    public long TruncatedLineCount => _buffer.TruncatedLines;

    public bool IsFollowActive => ConnectionState is LogConnectionState.Starting
        or LogConnectionState.Following or LogConnectionState.Stopping;
    public bool IsHistoryLoading => ConnectionState == LogConnectionState.LoadingHistory;
    public bool HasTarget => _hasValidTarget;
    public bool CanStartFollow => _logsClient is not null && _hasValidTarget && !_blocked &&
        !IsHistoryLoading && !IsFollowActive;
    public bool CanStopFollow => ConnectionState is LogConnectionState.Starting or LogConnectionState.Following;
    public bool CanLoadHistory => _logsClient is not null && _hasValidTarget && !_blocked &&
        !IsHistoryLoading && !IsFollowActive;
    public bool CanClearBuffer => BufferedLineCount > 0 || HasCapacityNotice || HasDiagnostics;
    public bool CanClearSearch => !string.IsNullOrEmpty(SearchText);
    public string StartButtonText => ConnectionState is LogConnectionState.Failed
        or LogConnectionState.Completed or LogConnectionState.Stopped ? "重试跟踪" : "开始跟踪";
    public bool IsScrollPaused => !AutoScroll || IsUserReadingOldLogs;

    public event EventHandler? AutoScrollRequested;
    public event EventHandler<string>? StatusRequested;

    internal LogsViewModel(IWslcClient client, ILogUiScheduler? uiScheduler = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logsClient = client as IContainerLogsClient;
        _ui = uiScheduler ?? LogUiSchedulerFactory.CreateDefault();
        UpdateScrollPauseCore();
    }

    partial void OnSelectedTailIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedTailLines));
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanClearSearch));
        if (!_suppressSearchRebuild) ApplySearch();
    }

    partial void OnAutoScrollChanged(bool value)
    {
        if (value)
        {
            IsUserReadingOldLogs = false;
            RequestAutoScrollIfAllowedCore();
        }
        UpdateScrollPauseCore();
        NotifyComputed();
    }

    partial void OnIsUserReadingOldLogsChanged(bool value)
    {
        UpdateScrollPauseCore();
        NotifyComputed();
    }

    /// <summary>由日志列表滚动事件调用：用户向上阅读旧日志时暂停自动滚动，但仍继续读取/缓冲。</summary>
    public void SetUserReadingOldLogs(bool readingOldLogs)
    {
        if (_disposed) return;
        if (IsUserReadingOldLogs != readingOldLogs) IsUserReadingOldLogs = readingOldLogs;
    }

    /// <summary>打开抽屉/选中容器：捕获目标并验证后加载历史日志。</summary>
    public async Task OpenTargetAsync(ContainerInfo target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_disposed) return;
        var name = target.Name ?? "";
        var rawId = WslcCli.NormalizeContainerId(target.Id);
        var usable = ContainerIdMatcher.IsUsable(rawId) && rawId.Length <= 64;
        var lease = new TargetLease(name, rawId, target.IsRunning);
        int gen;
        CancellationTokenSource? cts = null;
        Task? oldFollowTask;
        Task? oldHistoryTask;
        lock (_gate)
        {
            if (_disposed) return;
            gen = ++_generation;
            oldHistoryTask = _historyTask;
            _historyTask = null;
            var oldHistoryCts = _historyCts;
            _historyCts = null;
            TryCancel(oldHistoryCts);
            oldFollowTask = DetachFollowLocked(markUserStopped: true);
            _target = usable ? lease : null;
            if (usable)
            {
                cts = new CancellationTokenSource();
                _historyCts = cts;
            }
        }

        PostForGeneration(gen, () =>
        {
            ResetTargetUiCore(name, rawId, usable);
            ResetBufferCore(clearSearch: true,
                usable ? "正在验证目标并加载历史日志…" : "容器 ID 缺失或不唯一，无法安全读取日志。请刷新后重新选择。");
            if (usable)
            {
                SetStateCore(LogConnectionState.LoadingHistory, "正在验证目标并加载历史日志…",
                    "正在验证目标并加载历史日志…");
            }
            else
            {
                _hasValidTarget = false;
                SetStateCore(LogConnectionState.TargetInvalid, "无法安全读取容器日志",
                    "容器 ID 缺失或不唯一，无法安全读取日志。请刷新后重新选择。");
                StatusRequested?.Invoke(this, "无法安全读取容器日志：目标身份无效");
            }
        });

        await TrackCleanupAsync(oldFollowTask, oldHistoryTask).ConfigureAwait(false);
        if (cts is null) return;
        if (!IsCurrent(gen) || cts.IsCancellationRequested)
        {
            lock (_gate) { if (ReferenceEquals(_historyCts, cts)) { _historyCts = null; _historyTask = null; } }
            cts.Dispose();
            return;
        }
        if (_blocked)
        {
            lock (_gate) { if (ReferenceEquals(_historyCts, cts)) { _historyCts = null; _historyTask = null; } }
            cts.Dispose();
            PostForGeneration(gen, () =>
            {
                _hasValidTarget = false;
                SetStateCore(LogConnectionState.Failed, "上一轮日志进程未确认回收，已拒绝启动新任务",
                    "无法确认上一轮日志进程已回收，已拒绝启动新任务；请重启应用。");
            });
            return;
        }

        var task = RunHistoryFlowAsync(lease, gen, SelectedTailLines, cts);
        lock (_gate)
        {
            if (gen == _generation && ReferenceEquals(_historyCts, cts)) _historyTask = task;
        }
        await task.ConfigureAwait(false);
    }

    /// <summary>关闭抽屉/取消选择：停止任何日志任务并清空界面状态。</summary>
    public async Task CloseAsync()
    {
        int gen;
        Task? followTask;
        Task? historyTask;
        lock (_gate)
        {
            if (_disposed) return;
            gen = ++_generation;
            historyTask = _historyTask;
            _historyTask = null;
            var oldHistoryCts = _historyCts;
            _historyCts = null;
            TryCancel(oldHistoryCts);
            followTask = DetachFollowLocked(markUserStopped: true);
            _target = null;
        }
        PostForGeneration(gen, () =>
        {
            ResetNoTargetUiCore();
            ResetBufferCore(clearSearch: true, "请选择一个容器后查看日志。");
            _hasValidTarget = false;
            SetStateCore(LogConnectionState.Idle, "未选择容器", "请选择一个容器后查看日志。");
        });
        await TrackCleanupAsync(followTask, historyTask).ConfigureAwait(false);
    }

    /// <summary>容器被删除/同名重建：停止并明确提示目标失效，不按名称回退。</summary>
    public async Task MarkTargetRemovedAsync()
    {
        int gen;
        Task? followTask;
        Task? historyTask;
        lock (_gate)
        {
            if (_disposed) return;
            gen = ++_generation;
            historyTask = _historyTask;
            _historyTask = null;
            var oldHistoryCts = _historyCts;
            _historyCts = null;
            TryCancel(oldHistoryCts);
            followTask = DetachFollowLocked(markUserStopped: true);
            _target = null;
        }
        const string message = "目标容器已不存在或已被替换，日志跟踪已停止；不会按名称重试。";
        PostForGeneration(gen, () =>
        {
            _hasValidTarget = false;
            SetStateCore(LogConnectionState.TargetInvalid, "目标已失效：" + message, message);
            StatusRequested?.Invoke(this, message);
        });
        await TrackCleanupAsync(followTask, historyTask).ConfigureAwait(false);
    }

    /// <summary>旧 IWslcClient 实现没有日志能力时的明确不支持状态。</summary>
    public void SetUnsupportedTarget(ContainerInfo? target)
    {
        if (_disposed) return;
        int gen;
        lock (_gate)
        {
            gen = ++_generation;
            TryCancel(_historyCts);
            _historyCts = null;
            _historyTask = null;
            DetachFollowLocked(markUserStopped: true);
            _target = null;
        }
        PostForGeneration(gen, () =>
        {
            if (target is null)
            {
                ResetNoTargetUiCore();
                ResetBufferCore(clearSearch: true, "请选择一个容器后查看日志。");
                _hasValidTarget = false;
                SetStateCore(LogConnectionState.Idle, "未选择容器", "请选择一个容器后查看日志。");
            }
            else
            {
                var id = WslcCli.NormalizeContainerId(target.Id);
                ResetTargetUiCore(target.Name ?? "", id, false);
                ResetBufferCore(clearSearch: true, "当前后端不支持容器日志查看与实时跟踪。");
                _hasValidTarget = false;
                SetStateCore(LogConnectionState.Unsupported, "当前后端不支持容器日志查看与实时跟踪",
                    "当前后端不支持容器日志查看与实时跟踪。");
            }
        });
    }

    [RelayCommand]
    private async Task LoadHistoryAsync()
    {
        if (_disposed || _blocked || _logsClient is null || !_hasValidTarget) return;
        TargetLease? lease;
        int gen;
        int tail;
        CancellationTokenSource? cts = null;
        lock (_gate)
        {
            if (_disposed || _blocked || _target is null || _follow is not null || _historyCts is not null)
                return;
            gen = ++_generation;
            tail = SelectedTailLines;
            lease = _target;
            cts = new CancellationTokenSource();
            _historyCts = cts;
            _historyTask = null;
        }
        PostForGeneration(gen, () =>
        {
            ResetBufferCore(clearSearch: false, "正在验证目标并加载历史日志…");
            SetStateCore(LogConnectionState.LoadingHistory, $"正在加载最近 {tail} 行…", "正在加载历史日志…");
        });
        var task = RunHistoryFlowAsync(lease!, gen, tail, cts!);
        lock (_gate)
        {
            if (gen == _generation && ReferenceEquals(_historyCts, cts)) _historyTask = task;
        }
        await task.ConfigureAwait(false);
    }

    [RelayCommand]
    private Task StartFollowAsync()
    {
        if (_disposed || _blocked || _logsClient is null || !CanStartFollow) return Task.CompletedTask;
        FollowSession session;
        int gen;
        lock (_gate)
        {
            if (_disposed || _blocked || _target is null || _follow is not null || _historyCts is not null)
                return Task.CompletedTask;
            gen = ++_generation;
            session = new FollowSession(++_sessionSequence, gen, _target, SelectedTailLines);
            _follow = session;
        }
        PostForGeneration(gen, () =>
        {
            // 开始/重试跟踪会重新执行 `logs -n N -f`，清空显示缓冲避免与历史重复；
            // 这不是静默重连：每次重试都明确重置缓冲并重新验证目标。
            ResetBufferCore(clearSearch: false, "正在启动实时跟踪…");
            if (AutoScroll) IsUserReadingOldLogs = false;
            SetStateCore(LogConnectionState.Starting, "正在验证目标并启动实时跟踪…", "正在启动实时跟踪…");
        });
        var task = RunFollowAsync(session);
        lock (_gate) { session.Task = task; }
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task StopFollowAsync()
    {
        FollowSession? session;
        lock (_gate)
        {
            session = _follow;
            if (session is null || session.UserStopped || session.Finished) return;
            session.UserStopped = true;
            TryCancel(session.Cts);
        }
        PostForGeneration(session.Generation, () =>
        {
            SetStateCore(LogConnectionState.Stopping, "正在停止跟踪并回收日志进程…");
        });
        if (session.Task is { } task)
        {
            try { await task.ConfigureAwait(false); } catch { }
        }
        lock (_gate)
        {
            if (ReferenceEquals(_follow, session)) _follow = null;
            session.Finished = true;
        }
        if (!IsCurrent(session.Generation)) return;
        if (session.CleanupFailed || _blocked)
        {
            PostForGeneration(session.Generation, () =>
            {
                DrainSessionAllCore(session);
                _hasValidTarget = false;
                SetStateCore(LogConnectionState.Failed, "停止跟踪失败：无法确认日志进程已回收",
                    "无法确认旧日志进程已停止，已拒绝后续启动；请重启应用。");
                StatusRequested?.Invoke(this, "停止跟踪失败：无法确认日志进程已回收");
            });
            return;
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(() =>
        {
            try
            {
                if (IsCurrent(session.Generation))
                {
                    lock (_uiGate)
                    {
                        DrainSessionAllCore(session);
                        SetStateCore(LogConnectionState.Stopped, "已停止跟踪（日志进程已回收）",
                            _buffer.Count > 0 ? "跟踪已停止。" : "跟踪已停止，缓冲区没有日志。");
                        StatusRequested?.Invoke(this, "已停止跟踪日志；当前显示缓冲区保留。");
                    }
                }
            }
            finally { done.TrySetResult(); }
        });
        await done.Task.ConfigureAwait(false);
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    [RelayCommand]
    private void ClearBuffer()
    {
        if (_disposed) return;
        FollowSession? session;
        lock (_gate) { session = _follow; }
        session?.Queue.Clear();
        lock (_uiGate)
        {
            _buffer.Clear();
            VisibleLines.Clear();
            _preBufferDroppedLines = 0;
            _preBufferDroppedChars = 0;
            _queueDroppedLines = 0;
            _queueDroppedChars = 0;
            DiagnosticsText = "";
            HasDiagnostics = false;
            var following = ConnectionState is LogConnectionState.Starting or LogConnectionState.Following;
            _emptyMessage = following
                ? "缓冲区已清空；实时跟踪仍在继续，等待新日志…（不会删除容器后端日志）"
                : "缓冲区已清空；不会删除容器后端日志。";
            UpdateBufferPresentationCore();
            StatusRequested?.Invoke(this, following
                ? "已清空当前显示缓冲区；实时跟踪继续，不会删除容器后端日志。"
                : "已清空当前显示缓冲区；不会删除容器后端日志。");
        }
    }

    [RelayCommand]
    private void ResumeAutoScroll()
    {
        AutoScroll = true;
        IsUserReadingOldLogs = false;
        RequestAutoScrollIfAllowedCore();
        UpdateScrollPauseCore();
        NotifyComputed();
    }

    // ---------------- history / follow pipelines ----------------

    private async Task RunHistoryFlowAsync(TargetLease lease, int gen, int tail,
        CancellationTokenSource cts)
    {
        try
        {
            var check = await VerifyTargetAsync(lease, cts.Token).ConfigureAwait(false);
            if (!IsCurrent(gen) || cts.IsCancellationRequested) return;
            if (check.Status != TargetCheckStatus.Valid)
            {
                PostTargetCheckFailure(gen, check);
                return;
            }
            var resolved = check.Resolved!;
            lock (_gate)
            {
                if (gen == _generation && _target is not null) _target = resolved;
            }
            PostForGeneration(gen, () =>
            {
                _targetRunning = resolved.IsRunning;
                SetStateCore(LogConnectionState.LoadingHistory, $"正在加载最近 {tail} 行…",
                    $"正在加载最近 {tail} 行历史日志…");
            });
            var result = await _logsClient!.GetContainerLogsAsync(
                new ContainerLogQuery { ContainerId = resolved.Id, TailLines = tail }, cts.Token)
                .ConfigureAwait(false);
            if (!IsCurrent(gen) || cts.IsCancellationRequested) return;

            // 关键异步边界再次复验：外部同名重建/删除时旧结果不得落到新目标。
            var after = await VerifyTargetAsync(resolved, cts.Token).ConfigureAwait(false);
            if (!IsCurrent(gen) || cts.IsCancellationRequested) return;
            if (after.Status != TargetCheckStatus.Valid)
            {
                PostTargetCheckFailure(gen, after);
                return;
            }
            var verified = after.Resolved!;
            lock (_gate)
            {
                if (gen == _generation && _target is not null) _target = verified;
            }
            PostForGeneration(gen, () =>
            {
                ApplyHistoryResultCore(result, verified.IsRunning, tail);
                var status = result.Lines.Count == 0
                    ? "历史日志为空"
                    : $"历史日志已加载（{result.Lines.Count} 行）";
                SetStateCore(LogConnectionState.Ready, status,
                    HistoryEmptyMessage(result.Lines.Count, verified.IsRunning, tail));
                StatusRequested?.Invoke(this, status);
                RequestAutoScrollIfAllowedCore();
            });
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!IsCurrent(gen)) return;
            var check = await VerifyTargetAsync(lease, CancellationToken.None).ConfigureAwait(false);
            if (!IsCurrent(gen)) return;
            if (IsInvalidTargetStatus(check.Status))
            {
                PostTargetCheckFailure(gen, check, readFailure: ex.Message);
                return;
            }
            var message = $"读取日志失败：{ex.Message}";
            PostForGeneration(gen, () =>
            {
                _hasValidTarget = true;
                SetStateCore(LogConnectionState.Failed, "历史日志读取失败", message);
                StatusRequested?.Invoke(this, message);
            });
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_historyCts, cts))
                {
                    _historyCts = null;
                    _historyTask = null;
                }
            }
            cts.Dispose();
        }
    }

    private async Task RunFollowAsync(FollowSession session)
    {
        var gen = session.Generation;
        var cts = session.Cts;
        try
        {
            // 启动进程前复验目标身份。
            var check = await VerifyTargetAsync(session.Lease, cts.Token).ConfigureAwait(false);
            if (!IsCurrent(gen) || cts.IsCancellationRequested || session.UserStopped) return;
            if (check.Status != TargetCheckStatus.Valid)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_follow, session)) _follow = null;
                    session.Finished = true;
                }
                PostTargetCheckFailure(gen, check);
                return;
            }
            var resolved = check.Resolved!;
            lock (_gate)
            {
                if (gen == _generation && _target is not null && !session.UserStopped)
                    _target = resolved;
            }
            if (!IsSessionCurrent(session) || cts.IsCancellationRequested || session.UserStopped) return;
            PostForGeneration(gen, () =>
            {
                _targetRunning = resolved.IsRunning;
                SetStateCore(LogConnectionState.Following,
                    $"正在实时跟踪（最近 {session.TailLines} 行 + 新增）", "正在实时跟踪，等待日志输出…");
                StatusRequested?.Invoke(this, $"正在实时跟踪 {resolved.Name}");
            });

            int? exitCode = null;
            Exception? followError = null;
            try
            {
                var query = new ContainerLogQuery
                {
                    ContainerId = resolved.Id,
                    TailLines = session.TailLines,
                };
                await foreach (var ev in _logsClient!.FollowContainerLogsAsync(query, cts.Token)
                                   .ConfigureAwait(false))
                {
                    if (!IsCurrent(gen) || cts.IsCancellationRequested || session.UserStopped) break;
                    switch (ev.Kind)
                    {
                        case ContainerLogStreamEventKind.Line:
                            if (ev.Line is not null)
                            {
                                session.Queue.Enqueue(ev.Line);
                                _ui.RequestFlush(() => FlushSessionCore(session));
                            }
                            break;
                        case ContainerLogStreamEventKind.Diagnostic:
                            AppendSessionDiagnostics(session, ev.Text ?? "");
                            break;
                        case ContainerLogStreamEventKind.Completed:
                            exitCode = ev.ExitCode;
                            break;
                    }
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex)
            {
                followError = ex;
                session.Error = ex;
            }

            if (!IsCurrent(gen) || cts.IsCancellationRequested || session.UserStopped) return;
            var outcome = await ClassifyFollowEndAsync(session, resolved, exitCode, followError, cts.Token)
                .ConfigureAwait(false);
            if (!IsCurrent(gen) || cts.IsCancellationRequested || session.UserStopped) return;
            lock (_gate)
            {
                if (ReferenceEquals(_follow, session)) _follow = null;
                session.Finished = true;
            }
            PostForGeneration(gen, () =>
            {
                DrainSessionAllCore(session);
                SetSessionDiagnosticsCore(session.Diagnostics.ToString().Trim());
                if (outcome.InvalidateTarget) _hasValidTarget = false;
                SetStateCore(outcome.State, outcome.StatusText, outcome.EmptyMessage);
                if (!string.IsNullOrWhiteSpace(outcome.StatusText))
                    StatusRequested?.Invoke(this, outcome.StatusText);
            });
        }
        catch (Exception ex)
        {
            session.Error ??= ex;
            if (ex is AggregateException)
            {
                session.CleanupFailed = true;
                _blocked = true;
                AppLog.Warn("无法确认日志跟踪进程已回收，后续启动已禁用", ex);
            }
            lock (_gate)
            {
                if (ReferenceEquals(_follow, session)) _follow = null;
                session.Finished = true;
            }
            if (IsCurrent(gen) && !cts.IsCancellationRequested && !session.UserStopped)
            {
                var message = ex is AggregateException
                    ? "跟踪失败：无法确认日志进程已回收，后续启动已禁用。"
                    : $"跟踪失败：{ex.Message}";
                PostForGeneration(gen, () =>
                {
                    DrainSessionAllCore(session);
                    SetSessionDiagnosticsCore(session.Diagnostics.ToString().Trim());
                    if (ex is AggregateException) _hasValidTarget = false;
                    SetStateCore(LogConnectionState.Failed, message, message);
                    StatusRequested?.Invoke(this, message);
                });
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_follow, session)) _follow = null;
            }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task<FollowOutcome> ClassifyFollowEndAsync(FollowSession session,
        TargetLease resolved, int? exitCode, Exception? error, CancellationToken ct)
    {
        var diagnostics = session.Diagnostics.ToString().Trim();
        if (error is not null)
        {
            var check = await VerifyTargetAsync(resolved, ct).ConfigureAwait(false);
            if (IsInvalidTargetStatus(check.Status))
                return new FollowOutcome(LogConnectionState.TargetInvalid, "目标已失效：" + check.Message, check.Message, true);
            var message = $"跟踪失败：{error.Message}";
            return new FollowOutcome(LogConnectionState.Failed, message, message, false);
        }
        if (exitCode is null)
        {
            const string message = "跟踪异常结束：未收到日志进程退出码。";
            return new FollowOutcome(LogConnectionState.Failed, message, message, false);
        }
        var verify = await VerifyTargetAsync(resolved, ct).ConfigureAwait(false);
        if (IsInvalidTargetStatus(verify.Status))
            return new FollowOutcome(LogConnectionState.TargetInvalid, "目标已失效：" + verify.Message, verify.Message, true);
        if (exitCode != 0)
        {
            var reason = diagnostics.Length > 0 ? diagnostics : "无 stderr 诊断输出";
            var message = $"跟踪异常退出（退出码 {exitCode}）：{reason}";
            return new FollowOutcome(LogConnectionState.Failed, message, message, false);
        }
        var status = "跟踪已结束（退出码 0）";
        var empty = verify.IsRunning
            ? "日志流已正常结束（容器仍在运行）。"
            : "日志流已结束（容器已退出或停止）。";
        if (verify.Status is TargetCheckStatus.QueryFailed or TargetCheckStatus.ListUnusable)
            empty = $"日志流已正常结束，但无法核实容器当前状态：{verify.Message}";
        return new FollowOutcome(LogConnectionState.Completed, status, empty, false);
    }

    private async Task<TargetCheck> VerifyTargetAsync(TargetLease lease, CancellationToken ct)
    {
        var normalized = WslcCli.NormalizeContainerId(lease.Id);
        if (!ContainerIdMatcher.IsUsable(normalized) || normalized.Length > 64 ||
            string.IsNullOrWhiteSpace(lease.Name))
        {
            return new TargetCheck(TargetCheckStatus.InvalidId, null, false,
                "容器 ID 缺失、格式无效或名称不可用，无法安全读取日志；请刷新列表后重新选择。");
        }
        IReadOnlyList<ContainerInfo> list;
        try
        {
            list = await _client.ListContainersAsync(ct).ConfigureAwait(false)
                ?? Array.Empty<ContainerInfo>();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new TargetCheck(TargetCheckStatus.QueryFailed, null, false,
                $"无法验证容器身份（列表查询失败）：{ex.Message}");
        }
        ct.ThrowIfCancellationRequested();
        if (list.Any(c => !ContainerIdMatcher.IsUsable(c.Id) || c.Id.Length > 64))
        {
            return new TargetCheck(TargetCheckStatus.ListUnusable, null, false,
                "容器列表存在无法验证的 ID，已拒绝读取日志；请刷新列表后重试。");
        }
        var idMatches = list.Where(c => ContainerIdMatcher.Matches(normalized, c.Id)).Take(2).ToList();
        if (idMatches.Count == 0)
        {
            return new TargetCheck(TargetCheckStatus.Missing, null, false,
                "目标容器已不存在或已被替换（按可信 ID 未找到）；日志操作已停止，不会按名称重试。");
        }
        if (idMatches.Count > 1)
        {
            return new TargetCheck(TargetCheckStatus.Ambiguous, null, false,
                "多个容器匹配目标 ID，无法安全读取日志；已停止操作，请刷新列表。");
        }
        var match = idMatches[0];
        var sameName = list.Where(c =>
            string.Equals(c.Name, lease.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (sameName.Count != 1 || !ReferenceEquals(sameName[0], match))
        {
            return new TargetCheck(TargetCheckStatus.NameChanged, null, false,
                "目标容器的名称与捕获时不一致或存在同名歧义，已拒绝读取日志。");
        }
        var resolvedId = match.Id.Length >= normalized.Length
            ? WslcCli.NormalizeContainerId(match.Id)
            : normalized;
        return new TargetCheck(TargetCheckStatus.Valid,
            new TargetLease(match.Name ?? lease.Name, resolvedId, match.IsRunning), match.IsRunning, "");
    }

    private static bool IsInvalidTargetStatus(TargetCheckStatus status) =>
        status is TargetCheckStatus.InvalidId or TargetCheckStatus.Missing
            or TargetCheckStatus.Ambiguous or TargetCheckStatus.NameChanged;

    private void PostTargetCheckFailure(int gen, TargetCheck check, string? readFailure = null)
    {
        var invalid = IsInvalidTargetStatus(check.Status);
        var state = invalid ? LogConnectionState.TargetInvalid : LogConnectionState.VerificationFailed;
        var status = invalid ? "目标已失效：" + check.Message : "身份验证失败：" + check.Message;
        var message = readFailure is null
            ? check.Message
            : $"读取日志失败：{readFailure} {check.Message}";
        PostForGeneration(gen, () =>
        {
            _hasValidTarget = !invalid;
            if (invalid) _emptyMessage = message;
            SetStateCore(state, status, message);
            StatusRequested?.Invoke(this, message);
        });
    }

    // ---------------- buffer / UI presentation ----------------

    private void PostForGeneration(int gen, Action action)
    {
        _ui.Post(() =>
        {
            if (!IsCurrent(gen)) return;
            lock (_uiGate) { action(); }
        });
    }

    private bool IsCurrent(int gen)
    {
        lock (_gate) return !_disposed && gen == _generation;
    }

    private bool IsSessionCurrent(FollowSession session)
    {
        lock (_gate)
        {
            return !_disposed && session.Generation == _generation &&
                   ReferenceEquals(_follow, session) && !session.UserStopped;
        }
    }

    private Task? DetachFollowLocked(bool markUserStopped)
    {
        var old = _follow;
        _follow = null;
        if (old is null) return null;
        old.Discarded = true;
        if (markUserStopped) old.UserStopped = true;
        TryCancel(old.Cts);
        return old.Task;
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task WaitForCleanupAsync(params Task?[] tasks)
    {
        var pending = tasks.Where(t => t is not null).Cast<Task>().ToArray();
        if (pending.Length == 0) return;
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _blocked = true;
            AppLog.Warn("日志任务清理未确认完成，后续启动已禁用", ex);
        }
    }

    private Task TrackCleanupAsync(params Task?[] tasks)
    {
        var cleanup = WaitForCleanupAsync(tasks);
        lock (_gate)
        {
            var previous = _cleanupTask;
            _cleanupTask = CombineCleanupAsync(previous, cleanup);
        }
        return cleanup;
    }

    private static async Task CombineCleanupAsync(Task first, Task second)
    {
        try { await Task.WhenAll(first, second).ConfigureAwait(false); }
        catch { /* 单个清理任务已在 WaitForCleanupAsync 中记录并 fail-closed。 */ }
    }

    private void ResetNoTargetUiCore()
    {
        TargetName = "";
        TargetId = "";
        TargetDisplay = "未选择容器";
        TargetTooltip = "";
        _hasValidTarget = false;
    }

    private void ResetTargetUiCore(string name, string id, bool usable)
    {
        var normalized = WslcCli.NormalizeContainerId(id);
        var displayName = string.IsNullOrWhiteSpace(name) ? "（未命名容器）" : name;
        TargetName = name ?? "";
        TargetId = normalized;
        if (normalized.Length == 0)
        {
            TargetDisplay = $"{displayName} · ID 不可用";
            TargetTooltip = $"容器：{displayName}\nID：不可用";
        }
        else
        {
            var shortId = normalized.Length > 12 ? normalized[..12] + "…" : normalized;
            TargetDisplay = $"{displayName} · {shortId}";
            TargetTooltip = $"容器：{displayName}\nID：{normalized}";
        }
        _hasValidTarget = usable;
    }

    private void ResetBufferCore(bool clearSearch, string emptyMessage)
    {
        _buffer.Clear();
        VisibleLines.Clear();
        _preBufferDroppedLines = 0;
        _preBufferDroppedChars = 0;
        _queueDroppedLines = 0;
        _queueDroppedChars = 0;
        DiagnosticsText = "";
        HasDiagnostics = false;
        if (clearSearch)
        {
            _suppressSearchRebuild = true;
            SearchText = "";
            _suppressSearchRebuild = false;
            _filter = "";
        }
        _emptyMessage = emptyMessage;
        UpdateBufferPresentationCore();
    }

    private void ApplyHistoryResultCore(ContainerLogReadResult result, bool running, int tail)
    {
        _buffer.Clear();
        VisibleLines.Clear();
        _preBufferDroppedLines = result.DroppedLines;
        _preBufferDroppedChars = result.DroppedChars;
        _queueDroppedLines = 0;
        _queueDroppedChars = 0;
        _buffer.AddRange(result.Lines);
        _targetRunning = running;
        RebuildVisibleLinesCore();
        SetSessionDiagnosticsCore(result.Diagnostics);
        _emptyMessage = HistoryEmptyMessage(_buffer.Count, running, tail);
        UpdateBufferPresentationCore();
    }

    private static string HistoryEmptyMessage(int lineCount, bool running, int tail)
    {
        if (lineCount > 0) return "";
        return running
            ? $"没有日志输出（容器正在运行，最近 {tail} 行范围内暂无日志）。"
            : "没有可显示的日志（容器已退出或停止）。";
    }

    private void FlushSessionCore(FollowSession session)
    {
        if (!IsCurrent(session.Generation) || session.Discarded) return;
        lock (_uiGate)
        {
            var batch = session.Queue.Drain(ContainerLogLimits.FlushBatchLines,
                ContainerLogLimits.FlushBatchChars);
            _queueDroppedLines = session.Queue.DroppedLines;
            _queueDroppedChars = session.Queue.DroppedChars;
            if (batch.Count > 0)
            {
                _buffer.AddRange(batch, out var added, out var evicted);
                var evictedSet = new HashSet<LogLine>(evicted, ReferenceEqualityComparer.Instance);
                while (VisibleLines.Count > 0 && evictedSet.Contains(VisibleLines[0]))
                    VisibleLines.RemoveAt(0);
                foreach (var line in added)
                {
                    if (evictedSet.Contains(line)) continue;
                    if (MatchesFilter(line)) VisibleLines.Add(line);
                }
            }
            UpdateBufferPresentationCore();
            if (batch.Count > 0) RequestAutoScrollIfAllowedCore();
            if (session.Queue.Count > 0)
                _ui.RequestFlush(() => FlushSessionCore(session));
        }
    }

    private void DrainSessionAllCore(FollowSession session)
    {
        if (!IsCurrent(session.Generation) || session.Discarded) return;
        while (session.Queue.Count > 0) FlushSessionCore(session);
    }

    private void ApplySearch()
    {
        lock (_uiGate)
        {
            _filter = (SearchText ?? "").Trim();
            RebuildVisibleLinesCore();
            UpdateBufferPresentationCore();
        }
    }

    private void RebuildVisibleLinesCore()
    {
        VisibleLines.Clear();
        foreach (var line in _buffer.Snapshot())
            if (MatchesFilter(line)) VisibleLines.Add(line);
    }

    private bool MatchesFilter(LogLine line) =>
        _filter.Length == 0 || line.Text.Contains(_filter, StringComparison.OrdinalIgnoreCase);

    private void UpdateBufferPresentationCore()
    {
        SearchSummary = _filter.Length == 0
            ? $"当前缓冲区 {_buffer.Count} 行"
            : $"匹配 {VisibleLines.Count} / {_buffer.Count} 行（仅当前缓冲区）";
        var dropped = DroppedLineCount;
        var truncated = TruncatedLineCount;
        var parts = new List<string>();
        if (dropped > 0)
        {
            var text = $"因容量限制已丢弃 {dropped} 条较早日志（{_buffer.DroppedChars + _preBufferDroppedChars + _queueDroppedChars} 字符）；当前仅保留最近内容。";
            if (_queueDroppedLines > 0)
                text += $" 其中 {_queueDroppedLines} 条因 UI 更新队列已满被丢弃。";
            parts.Add(text);
        }
        if (truncated > 0)
            parts.Add($"有 {truncated} 行超过 {ContainerLogLimits.MaxLineChars} 字符，已截断单行内容。");
        CapacityNotice = string.Join("\n", parts);
        HasCapacityNotice = parts.Count > 0;
        RecomputeEmptyStateCore();
        UpdateScrollPauseCore();
        NotifyComputed();
    }

    private void RecomputeEmptyStateCore()
    {
        if (VisibleLines.Count > 0)
        {
            ShowEmptyState = false;
            EmptyStateText = "";
            return;
        }
        ShowEmptyState = true;
        EmptyStateText = _buffer.Count > 0 && _filter.Length > 0
            ? $"当前缓冲区没有匹配「{_filter}」的日志。搜索仅作用于已加载缓冲区。"
            : _emptyMessage;
    }

    private void SetSessionDiagnosticsCore(string diagnostics)
    {
        DiagnosticsText = diagnostics ?? "";
        HasDiagnostics = !string.IsNullOrWhiteSpace(DiagnosticsText);
    }

    private static void AppendSessionDiagnostics(FollowSession session, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var remaining = ContainerLogLimits.MaxDiagnosticsChars - session.Diagnostics.Length;
        if (remaining <= 0) return;
        var chunk = text.Length > remaining ? text[..remaining] : text;
        if (session.Diagnostics.Length > 0) session.Diagnostics.Append('\n');
        session.Diagnostics.Append(chunk);
    }

    private void SetStateCore(LogConnectionState state, string statusText, string? emptyMessage = null)
    {
        ConnectionState = state;
        ConnectionStatusText = statusText;
        if (emptyMessage is not null) _emptyMessage = emptyMessage;
        RecomputeEmptyStateCore();
        UpdateScrollPauseCore();
        NotifyComputed();
    }

    private void UpdateScrollPauseCore()
    {
        if (!IsScrollPaused)
        {
            ScrollPauseNotice = "";
            return;
        }
        var following = ConnectionState is LogConnectionState.Starting or LogConnectionState.Following;
        if (following)
        {
            ScrollPauseNotice = AutoScroll
                ? "已暂停自动滚动（正在阅读较早日志）：实时跟踪仍在读取并缓冲日志，容量上限仍可能丢弃旧内容。"
                : "自动滚动已关闭：实时跟踪仍在读取并缓冲日志，容量上限仍可能丢弃旧内容。";
        }
        else
        {
            ScrollPauseNotice = AutoScroll ? "已暂停自动滚动（正在阅读较早日志）。" : "自动滚动已关闭。";
        }
    }

    private void NotifyComputed()
    {
        OnPropertyChanged(nameof(HasTarget));
        OnPropertyChanged(nameof(CanStartFollow));
        OnPropertyChanged(nameof(CanStopFollow));
        OnPropertyChanged(nameof(CanLoadHistory));
        OnPropertyChanged(nameof(CanClearBuffer));
        OnPropertyChanged(nameof(CanClearSearch));
        OnPropertyChanged(nameof(StartButtonText));
        OnPropertyChanged(nameof(IsFollowActive));
        OnPropertyChanged(nameof(IsHistoryLoading));
        OnPropertyChanged(nameof(IsScrollPaused));
        OnPropertyChanged(nameof(BufferedLineCount));
        OnPropertyChanged(nameof(MatchedLineCount));
        OnPropertyChanged(nameof(DroppedLineCount));
        OnPropertyChanged(nameof(QueueDroppedLineCount));
        OnPropertyChanged(nameof(TruncatedLineCount));
    }

    private void RequestAutoScrollIfAllowedCore()
    {
        if (!AutoScroll || IsUserReadingOldLogs || VisibleLines.Count == 0) return;
        AutoScrollRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        FollowSession? session;
        Task? historyTask;
        Task cleanupTask;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            var historyCts = _historyCts;
            _historyCts = null;
            historyTask = _historyTask;
            _historyTask = null;
            TryCancel(historyCts);
            session = _follow;
            _follow = null;
            cleanupTask = _cleanupTask;
            if (session is not null)
            {
                session.UserStopped = true;
                session.Discarded = true;
                TryCancel(session.Cts);
            }
        }
        session?.Queue.Clear();
        var pending = new List<Task>();
        if (session?.Task is { } followTask) pending.Add(followTask);
        if (historyTask is not null) pending.Add(historyTask);
        pending.Add(cleanupTask);
        if (pending.Count > 0)
        {
            try
            {
                if (!Task.WhenAll(pending).Wait(TimeSpan.FromSeconds(5)))
                    AppLog.Warn("关闭时日志后台任务未在 5 秒内确认结束");
            }
            catch (Exception ex)
            {
                AppLog.Warn("关闭时日志后台任务异常", ex);
            }
        }
        _ui.Dispose();
    }
}
