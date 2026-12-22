using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using wslcUI.Models;
using wslcUI.Services;

namespace wslcUI.ViewModels;

/// <summary>
/// 网络页的页面级 ViewModel：列表 / 搜索 / 排序 / 创建 / 删除。
///
/// <para>
/// <see cref="FilteredListViewModel{T}"/> 的第一个派生类 —— 过滤、排序、
/// 选中项按业务键重指都在基类里，这里只回答「数据源、怎么匹配、按什么排、业务键是什么」。
/// </para>
/// </summary>
public sealed partial class NetworksViewModel : FilteredListViewModel<NetworkInfo>
{
    private readonly IWslcClient _client;
    private readonly IResourceAccess _res;
    private readonly IDialogService? _dialogs;

    /// <summary>忙碌状态变化（联动外壳进度条与其它命令）。</summary>
    public event EventHandler<bool>? BusyChanged;

    /// <summary>请求写状态栏文本。</summary>
    public event EventHandler<string>? StatusRequested;

    /// <summary>请求收起提示条（操作成功）。</summary>
    public event EventHandler? Succeeded;

    /// <summary>请求按统一规则报错。</summary>
    public event EventHandler<Exception>? ErrorRaised;

    /// <summary>请求弹提示条（Warning / Informational，非错误）。</summary>
    public event EventHandler<(string Message, Microsoft.UI.Xaml.Controls.InfoBarSeverity Severity)>? NotifyRequested;

    [ObservableProperty] public partial string NewNetworkName { get; set; } = "";

    /// <summary>
    /// 新网络标签输入（每行 KEY=VALUE，可留空）。经 <see cref="LabelParser"/> 校验后
    /// 以重复 <c>-l</c> 传给 wslc（能力吸收自 wslstack 的卷/网络 labels）。
    /// </summary>
    [ObservableProperty] public partial string NewNetworkLabels { get; set; } = "";

    [ObservableProperty] public partial bool CanAct { get; set; }
    [ObservableProperty] public partial bool CanCreate { get; set; }
    // The generated partial property's backing field cannot be repaired if a
    // PropertyChanging observer throws before assignment during cleanup.
    private bool _isWorking;
    public bool IsWorking
    {
        get => _isWorking;
        set
        {
            if (_isWorking == value) return;
            OnPropertyChanging();
            _isWorking = value;
            RecomputeCanStates();
            OnPropertyChanged();
        }
    }

    private bool _globalBusy;
    // 命令入口的同步门闩，先于任何可重入的属性/事件通知设置。
    private bool _operationInProgress;

    public NetworksViewModel(IResourceAccess res, IWslcClient client, IDialogService? dialogs)
    {
        _res = res;
        _client = client;
        _dialogs = dialogs;
    }

    // ---- 基类要的四个答案 ----

    protected override IEnumerable<NetworkInfo> Source => _res.Networks;

    protected override bool IsMatch(NetworkInfo item, string query) =>
        item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Driver.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Scope.Contains(query, StringComparison.OrdinalIgnoreCase);

    protected override string SortKeyOf(NetworkInfo item, string column) => column switch
    {
        "Driver" => item.Driver,
        "Scope" => item.Scope,
        _ => item.Name,
    };

    protected override string BusinessKeyOf(NetworkInfo item) => item.Name;

    // ---- 可用状态 ----

    protected override void OnSelectionChanged(NetworkInfo? value) => RecomputeCanStates();

    partial void OnNewNetworkNameChanged(string value) => RecomputeCanStates();

    private void RecomputeCanStates()
    {
        CanAct = SelectedItem is not null && !_globalBusy && !IsWorking;
        CanCreate = !_globalBusy && !IsWorking && !string.IsNullOrWhiteSpace(NewNetworkName);
    }

    /// <summary>由壳同步全局忙碌（主刷新 / 其它页长操作期间不允许并发增删）。</summary>
    public void SetGlobalBusy(bool busy)
    {
        _globalBusy = busy;
        RecomputeCanStates();
    }

    // ---- 命令 ----

    private void EndOperation(System.Runtime.ExceptionServices.ExceptionDispatchInfo? pending)
    {
        var failures = new OperationPageFailures(pending);
        failures.Try(() => IsWorking = false);
        var forced = _isWorking;
        _isWorking = false;
        if (forced) failures.Try(() => OnPropertyChanged(nameof(IsWorking)));
        failures.Try(() => BusyEventNotifier.Publish(this, BusyChanged, false));
        failures.Try(() => CanAct = SelectedItem is not null && !_globalBusy && !IsWorking);
        failures.Try(() => CanCreate = !_globalBusy && !IsWorking && !string.IsNullOrWhiteSpace(NewNetworkName));
        _operationInProgress = false;
        failures.ThrowIfAny();
    }

    private async Task<Exception?> RefreshAfterMutationAsync()
    {
        try { await _res.RefreshNetworksAsync(); Refresh(); return null; }
        catch (Exception ex) { return ex; }
    }

    private async Task CompleteMutationAsync(string completedAction, string successStatus, Action update)
    {
        Exception? updateError = null;
        try { update(); }
        catch (Exception ex) { updateError = ex; }

        // UI observers must not be able to suppress a successful mutation's refresh.
        var refreshError = await RefreshAfterMutationAsync();
        var reports = new OperationPageFailures(null);
        if (updateError is not null)
            reports.Try(() => ErrorRaised?.Invoke(this, new InvalidOperationException($"{completedAction}，但后续处理失败。", updateError)));
        if (refreshError is not null)
        {
            reports.Try(() => ErrorRaised?.Invoke(this, new InvalidOperationException($"{completedAction}，但刷新网络列表失败，请手动刷新。", refreshError)));
            reports.Try(() => StatusRequested?.Invoke(this, $"{completedAction}，刷新失败"));
        }
        else if (updateError is null)
        {
            reports.Try(() => StatusRequested?.Invoke(this, successStatus));
            reports.Try(() => Succeeded?.Invoke(this, EventArgs.Empty));
        }
        reports.ThrowIfAny();
    }

    private async Task ReportOperationFailureAsync(Exception operationError, bool mutationStarted)
    {
        // A backend failure can be ambiguous or partial; do not leave the snapshot stale.
        var refreshError = mutationStarted ? await RefreshAfterMutationAsync() : null;
        var reports = new OperationPageFailures(null);
        reports.Try(() => ErrorRaised?.Invoke(this, operationError));
        if (refreshError is not null)
            reports.Try(() => ErrorRaised?.Invoke(this, new InvalidOperationException("网络变更可能部分完成，但刷新网络列表失败，请手动刷新。", refreshError)));
        reports.ThrowIfAny();
    }

    [RelayCommand]
    private async Task CreateNetworkAsync()
    {
        if (_globalBusy || _res.IsBusy || IsWorking || _operationInProgress) return;

        var inputName = NewNetworkName;
        var inputLabels = NewNetworkLabels;
        var name = (inputName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        // 标签在发起命令前整体校验：格式错误直接给提示条，不发半残的命令。
        var (labels, labelError) = LabelParser.Parse(inputLabels);
        if (labelError is not null)
        {
            NotifyRequested?.Invoke(this, (labelError, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
            return;
        }

        _operationInProgress = true;
        var completed = false;
        var mutationStarted = false;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? pending = null;
        try
        {
            // 主壳同步回灌全局忙碌；await 续体保留调用方的 UI 同步上下文。
            BusyChanged?.Invoke(this, true);
            IsWorking = true;
            StatusRequested?.Invoke(this, $"创建网络 {name} …");
            using var cts = new CancellationTokenSource();
            mutationStarted = true;
            await _client.CreateNetworkAsync(name, labels, cts.Token);
            completed = true;
            // 用户可能在等待期间已经输入了下一条，不能覆盖新输入。
            await CompleteMutationAsync($"网络 {name} 已创建",
                labels.Count > 0 ? $"网络 {name} 已创建（{labels.Count} 个标签）" : $"网络 {name} 已创建", () =>
            {
                if (NewNetworkName == inputName) NewNetworkName = "";
                if (NewNetworkLabels == inputLabels) NewNetworkLabels = "";
            });
        }
        catch (Exception ex)
        {
            if (completed) { pending = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); throw; }
            try { await ReportOperationFailureAsync(ex, mutationStarted); }
            catch (Exception reportError) { pending = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(reportError); throw; }
        }
        finally
        {
            EndOperation(pending);
        }
    }

    [RelayCommand]
    private async Task RemoveNetworkAsync()
    {
        if (_globalBusy || _res.IsBusy || IsWorking || _operationInProgress) return;
        var target = SelectedItem;
        if (target is null || string.IsNullOrWhiteSpace(target.Name)) return;
        var name = target.Name;

        _operationInProgress = true;
        var completed = false;
        var mutationStarted = false;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? pending = null;
        try
        {
            // 必须在弹确认框之前占用全局忙碌，防止其它命令在确认期间改引擎。
            BusyChanged?.Invoke(this, true);
            IsWorking = true;
            if (_dialogs is not null &&
                !await _dialogs.ConfirmAsync("删除网络", $"确定删除网络「{name}」吗？此操作不可撤销。"))
                return;

            StatusRequested?.Invoke(this, $"删除网络 {name} …");
            // 名称是 CLI 唯一的可用键；若选中项或快照已换，要求用户重新确认。
            // 状态通知可能同步重入，因此放在通知之后、发起删除之前校验。
            if (!IsWorking || !ReferenceEquals(SelectedItem, target) || target.Name != name ||
                !_res.Networks.Any(item => ReferenceEquals(item, target)))
            {
                StatusRequested?.Invoke(this, "网络删除已取消：目标已变化");
                NotifyRequested?.Invoke(this, ("网络选择或列表已变化，请重新选择并确认。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
                return;
            }

            using var cts = new CancellationTokenSource();
            mutationStarted = true;
            await _client.RemoveNetworkAsync(name, cts.Token);
            completed = true;
            await CompleteMutationAsync($"网络 {name} 已删除", $"网络 {name} 已删除", () =>
            {
                if (ReferenceEquals(SelectedItem, target)) SelectedItem = null;
            });
        }
        catch (Exception ex)
        {
            if (completed) { pending = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); throw; }
            try { await ReportOperationFailureAsync(ex, mutationStarted); }
            catch (Exception reportError) { pending = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(reportError); throw; }
        }
        finally
        {
            EndOperation(pending);
        }
    }
}

// Run independent cleanup/reporting actions without hiding the first failure.
internal sealed class OperationPageFailures
{
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _first;

    internal OperationPageFailures(System.Runtime.ExceptionServices.ExceptionDispatchInfo? first) => _first = first;

    internal void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) { _first ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
    }

    internal void ThrowIfAny() => _first?.Throw();
}
