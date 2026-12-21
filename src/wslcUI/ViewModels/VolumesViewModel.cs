using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using wslcUI.Models;
using wslcUI.Services;

namespace wslcUI.ViewModels;

/// <summary>
/// 卷页的页面级 ViewModel：列表 / 搜索 / 排序 / 增删 + **反向挂载映射**。
///
/// <para>
/// 比网络页多的只有反向映射：选中卷时扫描已 inspect 过的容器，算出「哪些容器
/// 用了这个卷」。核心算法在 <see cref="VolumeReverseMapping.Match"/>（纯函数、可单测），
/// 这里只负责在正确的时点调用它并缓存「还有多少容器没查过」的计数。
/// </para>
/// </summary>
public sealed partial class VolumesViewModel : FilteredListViewModel<VolumeInfo>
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

    [ObservableProperty] public partial string NewVolumeName { get; set; } = "";

    /// <summary>
    /// 新卷标签输入（每行 KEY=VALUE，可留空）。经 <see cref="LabelParser"/> 校验后
    /// 以重复 <c>-l</c> 传给 wslc（能力吸收自 wslstack 的卷/网络 labels）。
    /// </summary>
    [ObservableProperty] public partial string NewVolumeLabels { get; set; } = "";

    [ObservableProperty] public partial bool CanAct { get; set; }
    [ObservableProperty] public partial bool CanCreate { get; set; }
    // Explicit field lets cleanup repair state even if PropertyChanging throws.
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

    /// <summary>
    /// 当前选中卷对应的「还有多少容器未成功 inspect」提示。
    /// 未查过或查看失败的容器 Mounts 未知，直接当「无引用」会误导用户删掉在用的卷 ——
    /// 所以宁可留一行坦白文案。
    /// </summary>
    [ObservableProperty] public partial string UninspectedForVolumeHint { get; set; } = "";

    private int _uninspectedCount;
    private bool _globalBusy;
    // 与公开的 IsWorking 分开：通知回调可同步重入，也不能靠外部可写属性作为唯一守卫。
    private bool _operationInProgress;

    public VolumesViewModel(IResourceAccess res, IWslcClient client, IDialogService? dialogs)
    {
        _res = res;
        _client = client;
        _dialogs = dialogs;
    }

    // ---- 基类要的四个答案 ----

    protected override IEnumerable<VolumeInfo> Source => _res.Volumes;

    protected override bool IsMatch(VolumeInfo item, string query) =>
        item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Driver.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Mountpoint.Contains(query, StringComparison.OrdinalIgnoreCase);

    protected override string SortKeyOf(VolumeInfo item, string column) => column switch
    {
        "Driver" => item.Driver,
        "Mountpoint" => item.Mountpoint,
        _ => item.Name,
    };

    protected override string BusinessKeyOf(VolumeInfo item) => item.Name;

    // ---- 选中 → 反向映射 + 按钮可用性 ----

    protected override void OnSelectionChanged(VolumeInfo? value)
    {
        RecomputeCanStates();
        RecomputeUsedBy(value);
    }

    partial void OnNewVolumeNameChanged(string value) => RecomputeCanStates();

    private void RecomputeCanStates()
    {
        CanAct = SelectedItem is not null && !_globalBusy && !IsWorking;
        CanCreate = !_globalBusy && !IsWorking && !string.IsNullOrWhiteSpace(NewVolumeName);
    }

    /// <summary>由壳同步全局忙碌（主刷新 / 其它页长操作期间不允许并发增删）。</summary>
    public void SetGlobalBusy(bool busy)
    {
        _globalBusy = busy;
        RecomputeCanStates();
    }

    /// <summary>
    /// 重算反向映射。触发时点：选中卷变化、容器 Mounts 写入后、主刷新后、切到卷页时。
    /// 仅覆盖**已 MountsLoaded** 的容器 —— 未查看或查看失败的容器挂载仍未知，
    /// 误判为零等于把「未查」当成「无引用」。
    /// </summary>
    public void RecomputeUsedBy(VolumeInfo? volume)
    {
        if (volume is null) return;

        var (usedBy, notInspected) = VolumeReverseMapping.Match(_res.Containers, volume.Name);
        volume.UsedBy = usedBy;

        // 仅在计数变化时通知，避免反复切卷导致 XAML 重复拉 binding。
        if (_uninspectedCount == notInspected) return;
        _uninspectedCount = notInspected;
        UninspectedForVolumeHint = notInspected == 0
            ? ""
            : $"还有 {notInspected} 个容器未查看或查看失败，映射不完整（可在容器详情中查看或重试）。";
    }

    /// <summary>进入卷页：按当前选中项重扫一次（容器可能在别的页被就地合并过）。</summary>
    public void OnPageEntered()
    {
        if (SelectedItem is not null) RecomputeUsedBy(SelectedItem);
    }

    /// <summary>离开卷页：清零未查计数（旧值属于上一轮扫描，留着会显示陈旧数字）。</summary>
    public void OnPageLeft()
    {
        if (_uninspectedCount == 0) return;
        _uninspectedCount = 0;
        UninspectedForVolumeHint = "";
    }

    // ---- 命令 ----

    // VM 命令在 UI 线程上执行：先同步占用本页，再发事件让壳占用全局状态，
    // 任一 await（包括确认对话框）之前都不留可重入窗口。
    // 壳的实时状态还需直接读取：其它页面发布忙碌时，回灌本页前可能同步重入。
    private bool IsOperationBlocked => _globalBusy || IsWorking || _operationInProgress || _res.IsBusy;

    private bool TryBeginOperation()
    {
        if (IsOperationBlocked) return false;
        _operationInProgress = true;
        return true;
    }

    private void EndOperation(bool busyPublished, System.Runtime.ExceptionServices.ExceptionDispatchInfo? pending)
    {
        var failures = new OperationPageFailures(pending);
        failures.Try(() => IsWorking = false);
        var forced = _isWorking;
        _isWorking = false;
        if (forced) failures.Try(() => OnPropertyChanged(nameof(IsWorking)));
        if (busyPublished) failures.Try(() => BusyEventNotifier.Publish(this, BusyChanged, false));
        failures.Try(() => CanAct = SelectedItem is not null && !_globalBusy && !IsWorking);
        failures.Try(() => CanCreate = !_globalBusy && !IsWorking && !string.IsNullOrWhiteSpace(NewVolumeName));
        _operationInProgress = false;
        failures.ThrowIfAny();
    }

    private async Task<Exception?> RefreshAfterMutationAsync()
    {
        try { await _res.RefreshVolumesAsync(); Refresh(); return null; }
        catch (Exception ex) { return ex; }
    }

    private async Task CompleteMutationAsync(string completedAction, Action updateAndNotify)
    {
        Exception? updateError = null;
        try { updateAndNotify(); }
        catch (Exception ex) { updateError = ex; }

        // Keep the existing success-before-refresh ordering, but always attempt refresh.
        var refreshError = await RefreshAfterMutationAsync();
        var reports = new OperationPageFailures(null);
        if (updateError is not null)
            reports.Try(() => NotifyRequested?.Invoke(this, ($"{completedAction}，但后续处理失败：{updateError.Message}。请手动刷新。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning)));
        if (refreshError is not null)
            reports.Try(() => NotifyRequested?.Invoke(this, ($"{completedAction}，但刷新卷列表失败：{refreshError.Message}。请手动刷新。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning)));
        reports.ThrowIfAny();
    }

    private async Task ReportOperationFailureAsync(Exception operationError, bool mutationStarted)
    {
        var refreshError = mutationStarted ? await RefreshAfterMutationAsync() : null;
        var reports = new OperationPageFailures(null);
        reports.Try(() => ErrorRaised?.Invoke(this, operationError));
        if (refreshError is not null)
            reports.Try(() => NotifyRequested?.Invoke(this, ($"卷变更可能部分完成，但刷新卷列表失败：{refreshError.Message}。请手动刷新。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning)));
        reports.ThrowIfAny();
    }

    [RelayCommand]
    private async Task CreateVolumeAsync()
    {
        if (IsOperationBlocked) return;
        var nameInput = NewVolumeName;
        var labelsInput = NewVolumeLabels;
        var name = nameInput.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        // 标签在发起命令前整体校验：格式错误直接给提示条，不发半残的命令。
        var (labels, labelError) = LabelParser.Parse(labelsInput);
        if (labelError is not null)
        {
            NotifyRequested?.Invoke(this, (labelError, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
            return;
        }

        if (!TryBeginOperation()) return;
        var completed = false;
        var mutationStarted = false;
        var busyPublished = false;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? pending = null;
        try
        {
            // 回调可能在部分订阅者已收到 true 后抛出，先标记再派发以保证配对。
            busyPublished = true;
            BusyChanged?.Invoke(this, true);
            // 先占壳再通知页面属性；属性通知可能同步重入其它页面。
            IsWorking = true;
            StatusRequested?.Invoke(this, $"创建卷 {name} …");
            using var cts = new CancellationTokenSource();
            mutationStarted = true;
            await _client.CreateVolumeAsync(name, labels, cts.Token);
            completed = true;
            // 输入框可在执行期间编辑；只清除仍属于本次请求的值。
            await CompleteMutationAsync($"卷 {name} 已创建", () =>
            {
                if (NewVolumeName == nameInput) NewVolumeName = "";
                if (NewVolumeLabels == labelsInput) NewVolumeLabels = "";
                StatusRequested?.Invoke(this, labels.Count > 0 ? $"卷 {name} 已创建（{labels.Count} 个标签）" : $"卷 {name} 已创建");
                Succeeded?.Invoke(this, EventArgs.Empty);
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
            EndOperation(busyPublished, pending);
        }
    }

    [RelayCommand]
    private async Task RemoveVolumeAsync()
    {
        if (IsOperationBlocked) return;
        var target = SelectedItem;
        if (target is null) return;
        var name = target.Name;
        if (!TryBeginOperation()) return;
        var completed = false;
        var mutationStarted = false;
        var busyPublished = false;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? pending = null;
        try
        {
            busyPublished = true;
            BusyChanged?.Invoke(this, true);
            IsWorking = true;
            if (_dialogs is not null &&
                !await _dialogs.ConfirmAsync("删除卷", $"确定删除卷「{name}」吗？此操作不可撤销。"))
                return;

            StatusRequested?.Invoke(this, $"删除卷 {name} …");
            // 模态对话框期间选中项或源集合可能变化；实例和业务键均须仍有效。
            // 放在状态回调之后、后端调用之前，避免回调同步改变选中项后误删。
            if (!ReferenceEquals(SelectedItem, target) || target.Name != name ||
                !_res.Volumes.Any(volume => ReferenceEquals(volume, target)))
            {
                StatusRequested?.Invoke(this, $"未删除卷 {name}");
                NotifyRequested?.Invoke(this, ("选择的卷已变化，请重新确认。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
                return;
            }

            using var cts = new CancellationTokenSource();
            mutationStarted = true;
            await _client.RemoveVolumeAsync(name, cts.Token);
            completed = true;
            // 用户在后端操作期间可能已选中其他卷，不得清掉新的选择。
            await CompleteMutationAsync($"卷 {name} 已删除", () =>
            {
                if (ReferenceEquals(SelectedItem, target)) SelectedItem = null;
                StatusRequested?.Invoke(this, $"卷 {name} 已删除");
                Succeeded?.Invoke(this, EventArgs.Empty);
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
            EndOperation(busyPublished, pending);
        }
    }
}
