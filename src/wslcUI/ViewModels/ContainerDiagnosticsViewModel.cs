using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using wslcUI.Models;
using wslcUI.Services;

namespace wslcUI.ViewModels;

/// <summary>诊断结果/失败事件：MainViewModel 用来同步共享 inspect 的 Mounts 关联。</summary>
public sealed class ContainerInspectAppliedEventArgs : EventArgs
{
    public required ContainerInfo Target { get; init; }
    public required string ContainerId { get; init; }
    public ContainerInspectSnapshot? Snapshot { get; init; }
    public bool IsManualRefresh { get; init; }
    public bool TargetInvalid { get; init; }
    public bool QueryFailed { get; init; }
}

/// <summary>
/// v1.9.0 容器诊断 ViewModel：与 UI 控件解耦，只暴露安全白名单字段的展示文本。
///
/// <para>
/// 一次 inspect 同时供 Mounts 与诊断使用（通过 <see cref="InspectApplied"/> 通知壳回填）。
/// 查询前后均通过 <c>ListContainersAsync</c> 按可信 ID 复验目标；A/B 切换、同名重建、
/// 删除、列表失败与 inspect 失败分别处理，不按名称回退。旧代次/取消结果全部丢弃。
/// </para>
/// </summary>
public partial class ContainerDiagnosticsViewModel : ObservableObject, IDisposable
{
    private sealed record TargetLease(string Name, string Id);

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

    private readonly IWslcClient _client;
    private readonly IContainerDiagnosticsClient? _diagnosticsClient;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private long _generation;
    private CancellationTokenSource? _cts;
    private Task? _operationTask;
    private TargetLease? _currentLease;
    private TargetLease? _verifiedLease;
    private ContainerInfo? _currentTarget;
    private bool _hasUsableLease;
    private bool _disposed;
    private bool _verifiedRunning;
    private string _lastObservedStatus = "";

    [ObservableProperty] public partial ContainerDiagnosticsState State { get; set; } = ContainerDiagnosticsState.Idle;
    [ObservableProperty] public partial ContainerDiagnosticsSnapshot? Snapshot { get; set; }
    [ObservableProperty] public partial string TargetName { get; set; } = "";
    [ObservableProperty] public partial string TargetId { get; set; } = "";
    [ObservableProperty] public partial string TargetDisplay { get; set; } = "未选择容器";
    [ObservableProperty] public partial string TargetTooltip { get; set; } = "";
    [ObservableProperty] public partial string StateTitle { get; set; } = "未加载";
    [ObservableProperty] public partial string StateMessage { get; set; } = "";
    [ObservableProperty] public partial string CollectedAtText { get; set; } = "尚未采集";
    [ObservableProperty] public partial bool HasCollectedAt { get; set; }
    [ObservableProperty] public partial string IdentityText { get; set; } = "—";
    [ObservableProperty] public partial string SummaryStatusText { get; set; } = "—";
    [ObservableProperty] public partial string ExitCodeText { get; set; } = "不可用";
    [ObservableProperty] public partial string StartedAtText { get; set; } = "不可用";
    [ObservableProperty] public partial string FinishedAtText { get; set; } = "不可用";
    [ObservableProperty] public partial string RestartCountText { get; set; } = "不可用";
    [ObservableProperty] public partial string HealthStatusText { get; set; } = "不可用";
    [ObservableProperty] public partial string HealthSummaryText { get; set; } = "";
    [ObservableProperty] public partial string ImageText { get; set; } = "不可用";
    [ObservableProperty] public partial string NetworksText { get; set; } = "不可用";
    [ObservableProperty] public partial string PortsText { get; set; } = "不可用";
    [ObservableProperty] public partial string MountsText { get; set; } = "不可用";
    [ObservableProperty] public partial string ResourceLimitsText { get; set; } = "不可用";
    [ObservableProperty] public partial string PartialNotice { get; set; } = "";
    [ObservableProperty] public partial bool HasPartialNotice { get; set; }
    [ObservableProperty] public partial string SuggestionsText { get; set; } = "";
    [ObservableProperty] public partial bool ShowSuggestions { get; set; }
    [ObservableProperty] public partial string ErrorDetailText { get; set; } = "";

    public string PrivacyNotice =>
        "仅展示白名单字段：环境变量、命令参数、标签与健康检查输出原文不展示、不写入日志；健康检查仅显示状态、退出码与时间等安全摘要。";

    public string UnverifiedNotice =>
        "诊断字段映射基于已有夹具与兼容性约定；除挂载外的新字段尚未在真实 wslc 上逐项验证，缺失或格式变化会显示不可用/部分可用。";

    public bool IsIdle => State == ContainerDiagnosticsState.Idle;
    public bool IsLoading => State == ContainerDiagnosticsState.Loading;
    public bool IsSuccess => State == ContainerDiagnosticsState.Success;
    public bool IsPartial => State == ContainerDiagnosticsState.Partial;
    public bool IsNotConfigured => State == ContainerDiagnosticsState.NotConfigured;
    public bool IsUnsupported => State == ContainerDiagnosticsState.Unsupported;
    public bool IsTargetInvalid => State == ContainerDiagnosticsState.TargetInvalid;
    public bool IsQueryFailed => State == ContainerDiagnosticsState.QueryFailed;
    public bool HasSnapshot => Snapshot is not null &&
        State is ContainerDiagnosticsState.Success or ContainerDiagnosticsState.Partial or ContainerDiagnosticsState.NotConfigured;
    public bool ShowStateOnly => State is ContainerDiagnosticsState.Loading
        or ContainerDiagnosticsState.Unsupported or ContainerDiagnosticsState.TargetInvalid
        or ContainerDiagnosticsState.QueryFailed or ContainerDiagnosticsState.Idle;
    public bool CanRefresh => _diagnosticsClient is not null && !_disposed && _hasUsableLease &&
        State is not (ContainerDiagnosticsState.TargetInvalid or ContainerDiagnosticsState.Unsupported);
    public bool HasRelatedTarget => !_disposed && _hasUsableLease && State != ContainerDiagnosticsState.TargetInvalid;

    public event EventHandler<ContainerInspectAppliedEventArgs>? InspectApplied;
    public event EventHandler<string>? StatusRequested;

    internal ContainerDiagnosticsViewModel(
        IWslcClient client, Func<DateTimeOffset>? clock = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _diagnosticsClient = client as IContainerDiagnosticsClient;
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    partial void OnStateChanged(ContainerDiagnosticsState value)
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(IsSuccess));
        OnPropertyChanged(nameof(IsPartial));
        OnPropertyChanged(nameof(IsNotConfigured));
        OnPropertyChanged(nameof(IsUnsupported));
        OnPropertyChanged(nameof(IsTargetInvalid));
        OnPropertyChanged(nameof(IsQueryFailed));
        OnPropertyChanged(nameof(HasSnapshot));
        OnPropertyChanged(nameof(ShowStateOnly));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(HasRelatedTarget));
        RefreshDiagnosticsCommand.NotifyCanExecuteChanged();
    }

    partial void OnSnapshotChanged(ContainerDiagnosticsSnapshot? value)
    {
        OnPropertyChanged(nameof(HasSnapshot));
    }

    /// <summary>选择容器/切换目标：立即捕获可信名称与 ID，取消旧请求并启动一次共享 inspect。</summary>
    public Task OpenTargetAsync(ContainerInfo target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_disposed) return Task.CompletedTask;

        var rawId = WslcCli.NormalizeContainerId(target.Id);
        var usable = ContainerIdMatcher.IsUsable(rawId) && rawId.Length <= 64 &&
                     !string.IsNullOrWhiteSpace(target.Name);
        var lease = new TargetLease(target.Name ?? "", rawId);
        long gen;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            gen = ++_generation;
            TryCancel(_cts);
            _cts?.Dispose();
            cts = new CancellationTokenSource();
            _cts = cts;
            _currentLease = usable ? lease : null;
            _verifiedLease = null;
            _currentTarget = usable ? target : null;
            _hasUsableLease = usable;
            _operationTask = null;
        }

        ResetTargetUiCore(lease.Name, rawId);
        ClearSnapshotCore();
        if (!usable)
        {
            ApplyTargetInvalidCore("容器 ID 缺失、格式无效或名称不可用，无法安全读取诊断；请刷新列表后重新选择。");
            _operationTask = Task.CompletedTask;
            InspectApplied?.Invoke(this, new ContainerInspectAppliedEventArgs
            {
                Target = target,
                ContainerId = rawId,
                Snapshot = null,
                TargetInvalid = true,
            });
            return _operationTask;
        }

        if (_diagnosticsClient is null)
        {
            ApplyUnsupportedCore();
            _operationTask = Task.CompletedTask;
            return _operationTask;
        }

        State = ContainerDiagnosticsState.Loading;
        StateTitle = ContainerDiagnosticsFormat.StateLabel(State);
        StateMessage = "正在读取容器诊断信息…";
        var task = RunLoadAsync(target, lease, gen, manualRefresh: false, cts.Token);
        lock (_gate) { _operationTask = task; }
        return task;
    }

    /// <summary>用户主动刷新诊断（同时更新共享的 Mounts 关联）。</summary>
    public Task RefreshAsync()
    {
        if (_disposed) return Task.CompletedTask;
        TargetLease? lease;
        ContainerInfo? target;
        long gen;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_disposed || _diagnosticsClient is null || !_hasUsableLease) return Task.CompletedTask;
            lease = _verifiedLease ?? _currentLease;
            target = _currentTarget;
            if (lease is null || target is null) return Task.CompletedTask;
            gen = ++_generation;
            TryCancel(_cts);
            _cts?.Dispose();
            cts = new CancellationTokenSource();
            _cts = cts;
        }
        ClearSnapshotCore();
        State = ContainerDiagnosticsState.Loading;
        StateTitle = ContainerDiagnosticsFormat.StateLabel(State);
        StateMessage = "正在刷新容器诊断信息…";
        RefreshDiagnosticsCommand.NotifyCanExecuteChanged();
        var task = RunLoadAsync(target, lease, gen, manualRefresh: true, cts.Token);
        lock (_gate) { _operationTask = task; }
        return task;
    }

    private async Task RunLoadAsync(
        ContainerInfo target, TargetLease lease, long generation, bool manualRefresh, CancellationToken ct)
    {
        var check = await VerifyTargetAsync(lease, ct).ConfigureAwait(true);
        if (!IsCurrent(generation) || ct.IsCancellationRequested) return;
        if (check.Status != TargetCheckStatus.Valid)
        {
            if (IsInvalidTargetStatus(check.Status))
            {
                ApplyTargetInvalidCore(check.Message);
                RaiseApplied(target, check.Resolved?.Id ?? lease.Id, null, manualRefresh, targetInvalid: true);
            }
            else
            {
                ApplyQueryFailedCore(check.Message);
                RaiseApplied(target, check.Resolved?.Id ?? lease.Id, null, manualRefresh, queryFailed: true);
            }
            return;
        }

        var resolved = check.Resolved!;
        lock (_gate) { _verifiedLease = resolved; _verifiedRunning = check.IsRunning; }
        UpdateTargetDisplay(resolved.Name, resolved.Id);

        ContainerInspectSnapshot? snapshot;
        try
        {
            snapshot = await _diagnosticsClient!.InspectContainerDetailsAsync(resolved.Id, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (NotSupportedException)
        {
            if (!IsCurrent(generation) || ct.IsCancellationRequested) return;
            ApplyUnsupportedCore();
            RefreshDiagnosticsCommand.NotifyCanExecuteChanged();
            return;
        }
        catch (Exception)
        {
            // 不把后端异常原文（可能包含 inspect 输出/stderr）写入 UI、状态或 AppLog。
            if (!IsCurrent(generation) || ct.IsCancellationRequested) return;
            ApplyQueryFailedCore("读取诊断信息失败，未显示旧数据；请稍后点击“刷新诊断”重试。");
            RaiseApplied(target, resolved.Id, null, manualRefresh, queryFailed: true);
            return;
        }

        if (!IsCurrent(generation) || ct.IsCancellationRequested) return;
        if (snapshot?.Diagnostics is null)
        {
            ApplyQueryFailedCore("后端未返回有效的诊断数据；未显示旧数据。");
            RaiseApplied(target, resolved.Id, null, manualRefresh, queryFailed: true);
            return;
        }

        var diag = snapshot.Diagnostics;
        if (!InspectIdentityMatches(diag, resolved))
        {
            ApplyTargetInvalidCore("inspect 返回的容器身份与目标不一致，已丢弃本次结果。");
            RaiseApplied(target, resolved.Id, null, manualRefresh, targetInvalid: true);
            return;
        }

        var after = await VerifyTargetAsync(resolved, ct).ConfigureAwait(true);
        if (!IsCurrent(generation) || ct.IsCancellationRequested) return;
        if (after.Status != TargetCheckStatus.Valid)
        {
            if (IsInvalidTargetStatus(after.Status))
            {
                ApplyTargetInvalidCore(after.Message);
                RaiseApplied(target, resolved.Id, null, manualRefresh, targetInvalid: true);
            }
            else
            {
                ApplyQueryFailedCore("诊断返回后无法复核目标身份，已丢弃本次结果；请稍后重试。");
                RaiseApplied(target, resolved.Id, null, manualRefresh, queryFailed: true);
            }
            return;
        }

        var finalLease = after.Resolved!;
        if (!InspectIdentityMatches(diag, finalLease))
        {
            ApplyTargetInvalidCore("inspect 返回的容器身份与复核后的目标不一致，已丢弃本次结果。");
            RaiseApplied(target, finalLease.Id, null, manualRefresh, targetInvalid: true);
            return;
        }

        lock (_gate)
        {
            _verifiedLease = finalLease;
            _verifiedRunning = after.IsRunning;
        }
        var adjusted = diag with { TargetId = finalLease.Id, TargetName = finalLease.Name };
        ApplySnapshotCore(target, finalLease, adjusted, after.IsRunning);
        RaiseApplied(target, finalLease.Id, snapshot, manualRefresh, targetInvalid: false, queryFailed: false);
        if (manualRefresh) StatusRequested?.Invoke(this, "容器诊断已刷新");
    }

    private void RaiseApplied(
        ContainerInfo target, string id, ContainerInspectSnapshot? snapshot,
        bool manual, bool targetInvalid = false, bool queryFailed = false)
    {
        InspectApplied?.Invoke(this, new ContainerInspectAppliedEventArgs
        {
            Target = target,
            ContainerId = id,
            Snapshot = snapshot,
            IsManualRefresh = manual,
            TargetInvalid = targetInvalid,
            QueryFailed = queryFailed,
        });
    }

    private async Task<TargetCheck> VerifyTargetAsync(TargetLease lease, CancellationToken ct)
    {
        var normalized = WslcCli.NormalizeContainerId(lease.Id);
        if (!ContainerIdMatcher.IsUsable(normalized) || normalized.Length > 64 ||
            string.IsNullOrWhiteSpace(lease.Name))
        {
            return new TargetCheck(TargetCheckStatus.InvalidId, null, false,
                "容器 ID 缺失、格式无效或名称不可用，无法安全读取诊断；请刷新列表后重新选择。");
        }

        IReadOnlyList<ContainerInfo> list;
        try
        {
            list = await _client.ListContainersAsync(ct).ConfigureAwait(true)
                ?? Array.Empty<ContainerInfo>();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return new TargetCheck(TargetCheckStatus.QueryFailed, null, false,
                "无法验证容器身份（列表查询失败）；查询失败不等于容器不存在，请稍后重试。");
        }
        ct.ThrowIfCancellationRequested();

        if (list.Any(c => !ContainerIdMatcher.IsUsable(c.Id) || c.Id.Length > 64))
        {
            return new TargetCheck(TargetCheckStatus.ListUnusable, null, false,
                "容器列表存在无法验证的 ID，已拒绝读取诊断；请刷新列表后重试。");
        }
        var idMatches = list.Where(c => ContainerIdMatcher.Matches(normalized, c.Id)).Take(2).ToList();
        if (idMatches.Count == 0)
        {
            return new TargetCheck(TargetCheckStatus.Missing, null, false,
                "目标容器已不存在或已被同名重建（按可信 ID 未找到）；不会按名称回退。");
        }
        if (idMatches.Count > 1)
        {
            return new TargetCheck(TargetCheckStatus.Ambiguous, null, false,
                "多个容器匹配目标 ID，无法安全读取诊断；请刷新列表后重试。");
        }
        var match = idMatches[0];
        var sameName = list.Where(c =>
            string.Equals(c.Name, lease.Name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (sameName.Count != 1 || !ReferenceEquals(sameName[0], match))
        {
            return new TargetCheck(TargetCheckStatus.NameChanged, null, false,
                "目标容器的名称与捕获时不一致或存在同名歧义，已拒绝读取诊断。");
        }
        var resolvedId = match.Id.Length >= normalized.Length
            ? WslcCli.NormalizeContainerId(match.Id)
            : normalized;
        return new TargetCheck(TargetCheckStatus.Valid,
            new TargetLease(match.Name ?? lease.Name, resolvedId), match.IsRunning, "");
    }

    private static bool IsInvalidTargetStatus(TargetCheckStatus status) =>
        status is TargetCheckStatus.InvalidId or TargetCheckStatus.Missing
            or TargetCheckStatus.Ambiguous or TargetCheckStatus.NameChanged;

    private static bool InspectIdentityMatches(ContainerDiagnosticsSnapshot diag, TargetLease lease)
    {
        if (!string.IsNullOrEmpty(diag.InspectId) &&
            !ContainerIdMatcher.Matches(diag.InspectId, lease.Id)) return false;
        if (!string.IsNullOrEmpty(diag.InspectName) &&
            !string.Equals(diag.InspectName, lease.Name, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private bool IsCurrent(long generation)
    {
        lock (_gate) return !_disposed && generation == _generation;
    }

    private void ResetTargetUiCore(string name, string id)
    {
        var displayName = string.IsNullOrWhiteSpace(name) ? "（未命名容器）" : name;
        TargetName = name;
        TargetId = id;
        UpdateTargetDisplay(name, id);
        _lastObservedStatus = "";
    }

    private void UpdateTargetDisplay(string name, string id)
    {
        var displayName = string.IsNullOrWhiteSpace(name) ? "（未命名容器）" : name;
        var normalized = WslcCli.NormalizeContainerId(id);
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
        IdentityText = normalized.Length == 0 ? displayName : $"{displayName}\n{normalized}";
    }

    private void ClearSnapshotCore()
    {
        Snapshot = null;
        CollectedAtText = "尚未采集";
        HasCollectedAt = false;
        SummaryStatusText = "—";
        ExitCodeText = "不可用";
        StartedAtText = "不可用";
        FinishedAtText = "不可用";
        RestartCountText = "不可用";
        HealthStatusText = "不可用";
        HealthSummaryText = "";
        ImageText = "不可用";
        NetworksText = "不可用";
        PortsText = "不可用";
        MountsText = "不可用";
        ResourceLimitsText = "不可用";
        PartialNotice = "";
        HasPartialNotice = false;
        SuggestionsText = "";
        ShowSuggestions = false;
        ErrorDetailText = "";
        OnPropertyChanged(nameof(HasSnapshot));
    }

    private void ApplyUnsupportedCore()
    {
        ClearSnapshotCore();
        State = ContainerDiagnosticsState.Unsupported;
        StateTitle = ContainerDiagnosticsFormat.StateLabel(State);
        StateMessage = "当前后端不支持容器诊断；仍可使用已有日志等功能。";
        RefreshDiagnosticsCommand.NotifyCanExecuteChanged();
    }

    private void ApplyTargetInvalidCore(string message)
    {
        lock (_gate)
        {
            _hasUsableLease = false;
            _verifiedLease = null;
            _currentLease = null;
            _currentTarget = null;
        }
        ClearSnapshotCore();
        State = ContainerDiagnosticsState.TargetInvalid;
        StateTitle = ContainerDiagnosticsFormat.StateLabel(State);
        StateMessage = message;
        ErrorDetailText = message;
        RefreshDiagnosticsCommand.NotifyCanExecuteChanged();
    }

    private void ApplyQueryFailedCore(string message)
    {
        ClearSnapshotCore();
        State = ContainerDiagnosticsState.QueryFailed;
        StateTitle = ContainerDiagnosticsFormat.StateLabel(State);
        StateMessage = message;
        ErrorDetailText = message;
        RefreshDiagnosticsCommand.NotifyCanExecuteChanged();
    }

    private void ApplySnapshotCore(
        ContainerInfo target, TargetLease lease, ContainerDiagnosticsSnapshot diag, bool verifiedRunning)
    {
        Snapshot = diag;
        _lastObservedStatus = target.Status ?? "";
        var state = diag.ParsedState;
        if (state == ContainerDiagnosticsState.Success && diag.HealthStatus == ContainerHealthStatus.NotConfigured)
            state = ContainerDiagnosticsState.NotConfigured;
        State = state;
        StateTitle = ContainerDiagnosticsFormat.StateLabel(state);
        StateMessage = state switch
        {
            ContainerDiagnosticsState.Success => "已读取并复核可信容器身份；以下为本次 inspect 的安全摘要。",
            ContainerDiagnosticsState.NotConfigured => "该容器未配置健康检查；其他可用字段如下。",
            ContainerDiagnosticsState.Partial => "部分诊断字段缺失或无效，仅展示可靠字段，未展示推测值。",
            _ => "已读取诊断摘要。",
        };
        CollectedAtText = _clock().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
        HasCollectedAt = true;

        var running = diag.IsRunning ?? verifiedRunning;
        SummaryStatusText = ContainerDiagnosticsFormat.StateStatusText(diag, verifiedRunning);
        ExitCodeText = FormatExitCode(diag, running);
        StartedAtText = FormatField(diag.StartedAtAvailability, diag.StartedAt);
        FinishedAtText = running == true && diag.FinishedAtAvailability == DiagnosticFieldAvailability.Unavailable
            ? "运行中（尚未结束）"
            : FormatField(diag.FinishedAtAvailability, diag.FinishedAt);
        RestartCountText = diag.RestartCountAvailability switch
        {
            DiagnosticFieldAvailability.Available => diag.RestartCount?.ToString(CultureInfo.InvariantCulture) ?? "不可用",
            DiagnosticFieldAvailability.Invalid => "数据无效",
            _ => "不可用",
        };
        HealthStatusText = ContainerDiagnosticsFormat.HealthLabel(diag.HealthStatus);
        HealthSummaryText = ContainerDiagnosticsFormat.HealthSummary(diag);
        ImageText = string.IsNullOrWhiteSpace(diag.Image) ? "不可用" : diag.Image!;
        NetworksText = BuildNetworksText(diag);
        PortsText = !diag.PortsAvailable
            ? "不可用"
            : diag.Ports.Count == 0 ? "无端口映射" : string.Join("\n", diag.Ports.Select(p => p.Display));
        MountsText = !diag.MountsAvailable
            ? "不可用"
            : diag.MountSummaries.Count == 0 ? "无挂载" : string.Join("\n", diag.MountSummaries);
        ResourceLimitsText = !diag.ResourceConfigAvailable
            ? "不可用"
            : ContainerDiagnosticsFormat.JoinOrFallback(diag.ResourceLimitLines, "未提供资源限制字段");

        PartialNotice = BuildPartialNotice(diag, state);
        HasPartialNotice = !string.IsNullOrWhiteSpace(PartialNotice);

        var abnormalExit = running == false &&
            diag.ExitCodeAvailability == DiagnosticFieldAvailability.Available &&
            diag.ExitCode is { } code && code != 0;
        var unhealthy = diag.HealthStatus == ContainerHealthStatus.Unhealthy;
        if (abnormalExit || unhealthy)
        {
            var parts = new List<string>();
            if (abnormalExit)
                parts.Add("容器以非零退出码结束，这只说明退出状态，不代表已确认根因；建议查看日志并核对挂载、端口与资源限制配置。");
            if (unhealthy)
                parts.Add("健康检查未通过只说明最近一次检查失败，不代表已确认根因；建议查看日志与健康检查配置，并核对挂载、端口和资源限制。");
            SuggestionsText = string.Join("\n", parts);
            ShowSuggestions = true;
        }
        else
        {
            SuggestionsText = "";
            ShowSuggestions = false;
        }
        ErrorDetailText = "";
        RefreshDiagnosticsCommand.NotifyCanExecuteChanged();
    }

    private static string FormatExitCode(ContainerDiagnosticsSnapshot diag, bool? running)
    {
        if (running == true) return "运行中（尚未退出）";
        return diag.ExitCodeAvailability switch
        {
            DiagnosticFieldAvailability.Available => diag.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "不可用",
            DiagnosticFieldAvailability.Invalid => "数据无效",
            _ => "不可用",
        };
    }

    private static string FormatField(DiagnosticFieldAvailability availability, DateTimeOffset? value) =>
        availability switch
        {
            DiagnosticFieldAvailability.Available => ContainerDiagnosticsFormat.FormatTimestamp(value),
            DiagnosticFieldAvailability.Invalid => "数据无效",
            _ => "不可用",
        };

    private static string BuildNetworksText(ContainerDiagnosticsSnapshot diag)
    {
        if (!diag.NetworksAvailable) return "不可用";
        var lines = diag.Networks.Select(n => n.Display).ToList();
        if (!string.IsNullOrWhiteSpace(diag.NetworkMode)) lines.Add($"网络模式：{diag.NetworkMode}");
        return lines.Count == 0 ? "未列出网络" : string.Join("\n", lines);
    }

    private static string BuildPartialNotice(ContainerDiagnosticsSnapshot diag, ContainerDiagnosticsState state)
    {
        var parts = new List<string>();
        if (diag.MissingFields.Count > 0)
            parts.Add("不可用字段：" + string.Join("、", diag.MissingFields.Select(FriendlyFieldName)));
        if (diag.InvalidFields.Count > 0)
            parts.Add("无效字段：" + string.Join("、", diag.InvalidFields.Select(FriendlyFieldName)));
        parts.AddRange(diag.Notes.Where(n => !string.IsNullOrWhiteSpace(n)));
        if (state == ContainerDiagnosticsState.NotConfigured)
            parts.Add("未配置健康检查；其余字段可正常查看。");
        return string.Join("\n", parts);
    }

    private static string FriendlyFieldName(string field) => field switch
    {
        "State" => "运行状态",
        "ExitCode" => "退出码",
        "StartedAt" => "开始时间",
        "FinishedAt" => "结束时间",
        "RestartCount" => "重启次数",
        "Health" => "健康检查",
        "Config" => "容器配置",
        "Image" => "镜像",
        "Networks" => "网络",
        "Ports" => "端口",
        "Mounts" => "挂载",
        "HostConfig" => "资源限制",
        "HostConfig.Memory" => "内存限制",
        "HostConfig.NanoCpus" => "CPU 限制",
        "HostConfig.ShmSize" => "共享内存",
        "HostConfig.PidsLimit" => "PID 上限",
        "HostConfig.RestartPolicy" => "重启策略",
        "State.Running" => "运行标志",
        "State.Status" => "运行状态原文",
        "State.Health.Status" => "健康检查状态",
        "State.Health.Log" => "健康检查记录",
        "State.Health.Log.ExitCode" => "健康检查退出码",
        "Config.Healthcheck" => "健康检查配置",
        "Config.Healthcheck.Test" => "健康检查命令配置",
        "Config.Image" => "镜像",
        "NetworkSettings" => "网络配置",
        "NetworkSettings.Networks" => "网络列表",
        "NetworkSettings.Ports" => "端口映射",
        _ => field,
    };

    /// <summary>主列表刷新后调用：状态变化时自动刷新一次当前诊断；身份失效则清空旧值。</summary>
    public void OnContainerListUpdated(ContainerInfo? selected)
    {
        if (_disposed) return;
        if (selected is null)
        {
            TargetLease? old;
            lock (_gate) old = _currentLease;
            if (old is not null) MarkTargetRemoved();
            return;
        }
        TargetLease? current;
        lock (_gate) current = _currentLease;
        if (current is null) return;
        if (!ContainerIdMatcher.Matches(current.Id, selected.Id) ||
            !string.Equals(current.Name, selected.Name, StringComparison.OrdinalIgnoreCase))
        {
            MarkTargetRemoved();
            return;
        }
        if (State is ContainerDiagnosticsState.Loading or ContainerDiagnosticsState.TargetInvalid
            or ContainerDiagnosticsState.Unsupported) return;
        if (!string.Equals(_lastObservedStatus, selected.Status ?? "", StringComparison.Ordinal))
        {
            _lastObservedStatus = selected.Status ?? "";
            _ = RefreshAsync();
        }
    }

    public void MarkTargetRemoved()
    {
        if (_disposed) return;
        lock (_gate)
        {
            _generation++;
            TryCancel(_cts);
            _cts?.Dispose();
            _cts = null;
            _currentLease = null;
            _verifiedLease = null;
            _currentTarget = null;
            _hasUsableLease = false;
        }
        ApplyTargetInvalidCore("目标容器已删除或被同名替换；诊断已停止，旧值已清除。");
    }

    public void ClearTarget()
    {
        lock (_gate)
        {
            _generation++;
            TryCancel(_cts);
            _cts?.Dispose();
            _cts = null;
            _currentLease = null;
            _verifiedLease = null;
            _currentTarget = null;
            _hasUsableLease = false;
            _operationTask = null;
        }
        TargetName = "";
        TargetId = "";
        TargetDisplay = "未选择容器";
        TargetTooltip = "";
        IdentityText = "—";
        ClearSnapshotCore();
        State = ContainerDiagnosticsState.Idle;
        StateTitle = ContainerDiagnosticsFormat.StateLabel(State);
        StateMessage = "";
        RefreshDiagnosticsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshDiagnostics() => RefreshAsync();

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>测试接缝：等待当前诊断请求（含取消后的旧任务）结束。</summary>
    internal Task WaitForIdleAsync()
    {
        lock (_gate) return _operationTask ?? Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            TryCancel(_cts);
            _cts?.Dispose();
            _cts = null;
            _hasUsableLease = false;
        }
        RefreshDiagnosticsCommand.NotifyCanExecuteChanged();
    }
}
