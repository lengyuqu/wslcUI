using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using wslcUI.Models;
using wslcUI.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace wslcUI.ViewModels;

/// <summary>左侧导航的九个页面。替换原先平铺的 Pivot。</summary>
public enum ResourcePage
{
    /// <summary>概览页：汇总卡 + 引擎健康 + 运行中容器性能表。启动默认落在这里。</summary>
    Dashboard,
    Containers,
    Images,
    Networks,
    Volumes,
    Stats,
    Build,
    Maintenance,
    Endpoints,
    Events,
}

public partial class MainViewModel : ObservableObject, IDisposable, IResourceAccess
{
    private readonly IWslcClient _client;
    private readonly IDialogService? _dialogs;
    private CancellationTokenSource? _opCts;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private long _dashboardGeneration;
    // inspect 链：独立取消源，避免选中快速切换时上一次 inspect 覆盖新选中的 mounts。
    private CancellationTokenSource? _inspectCts;
    private long _inspectGeneration;
    private CancellationTokenSource? _logsCts;
    private long _logsGeneration;
    private bool _selectedContainerRemoved;
    private long _containerGeneration;
    private long _statsRequestGeneration;
    private int _unverifiedStatsCount;
    private enum ForegroundOwner { None, Operation, EventRefresh }
    private ForegroundOwner _foregroundOwner;
    private object? _pageOwner;
    private bool _busyTransition;
    // Projection repair must see an idle resource gate, but may itself raise
    // synchronous notifications. Deny new claims until those setters finish.
    private bool _repairingIdleProjections;
    private bool _suppressBusyNotifications;
    private bool _disposed;
    bool IResourceAccess.IsBusy => IsBusy || _foregroundOwner != ForegroundOwner.None ||
        _pageOwner is not null || _busyTransition || _disposed;

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "就绪";

    // 5 个集合的 setter 同时通知 5 个 summary 字符串属性重算（get-only）。
    // 用 [NotifyPropertyChangedFor] 而不是字段缓存，避免 XAML 多次 OneWay
    // 通知被 dispatcher 合并/丢弃导致 status bar 与 metric card 不一致。
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBarSummary))]
    [NotifyPropertyChangedFor(nameof(RunningCountText))]
    [NotifyPropertyChangedFor(nameof(StoppedCountText))]
    [NotifyPropertyChangedFor(nameof(ResourceSummaryText))]
    public partial ObservableCollection<ContainerInfo> Containers { get; set; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBarSummary))]
    [NotifyPropertyChangedFor(nameof(ResourceSummaryText))]
    public partial ObservableCollection<ImageInfo> Images { get; set; } = new();

    /// <summary>镜像来源查询警告（单来源失败时显示，不把失败当作资源不存在）。</summary>
    [ObservableProperty] public partial string ImagesSourceWarning { get; set; } = "";
    [ObservableProperty] public partial bool HasImagesSourceWarning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBarSummary))]
    [NotifyPropertyChangedFor(nameof(ResourceSummaryText))]
    public partial ObservableCollection<NetworkInfo> Networks { get; set; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBarSummary))]
    [NotifyPropertyChangedFor(nameof(ResourceSummaryText))]
    public partial ObservableCollection<VolumeInfo> Volumes { get; set; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBarSummary))]
    [NotifyPropertyChangedFor(nameof(StatsCountText))]
    public partial ObservableCollection<StatInfo> Stats { get; set; } = new();

    [ObservableProperty] public partial ContainerInfo? SelectedContainer { get; set; }

    [ObservableProperty] public partial string Logs { get; set; } = "";

    // ---------------- 维护页（磁盘占用 + 一键清理）----------------
    // ---------------- 维护页（已拆为独立 VM）----------------
    /// <summary>
    /// 维护页的页面级 ViewModel：磁盘占用汇总 + 五条 prune。
    /// 它通过 <see cref="IResourceAccess"/> 只读访问资源，prune 后让壳去刷新 ——
    /// 集合所有权始终在壳手里，避免两个 VM 各自持有一份集合。
    /// </summary>
    public MaintenanceViewModel Maintenance { get; }

    /// <summary>
    /// 统计页的实时采样与 sparkline 绘制（历史桶 + 计时器 + 曲线点集）。
    /// 壳只在选中项变化时调 <c>Sampling.SetTarget(name)</c> 指目标。
    /// </summary>
    public StatsSamplingViewModel Sampling { get; }

    /// <summary>
    /// 网络页的页面级 ViewModel：列表 / 搜索 / 排序 / 增删。
    /// 过滤与排序机制在 <see cref="FilteredListViewModel{T}"/> 基类里。
    /// 原名 <c>Networks</c> 冲突（原始集合已占），故带 Page 后缀以示「这是页面」。
    /// </summary>
    public NetworksViewModel NetworkPage { get; }

    /// <summary>
    /// 卷页的页面级 ViewModel：列表 / 搜索 / 排序 / 增删 + 反向挂载映射。
    /// </summary>
    public VolumesViewModel VolumePage { get; }

    /// <summary>
    /// 镜像页的页面级 ViewModel：列表 / 拉取 / 删除 + 出向闭环（登录、打标签、推送）。
    /// </summary>
    public ImagesViewModel ImagesPage { get; }

    /// <summary>
    /// 统计页的列表部分（资源快照表格）。采样与曲线在 <see cref="Sampling"/>。
    /// </summary>
    public StatsViewModel StatsPage { get; }

    /// <summary>
    /// 密码输入回调（PasswordBox 无法双向绑定，只能由 UI 层弹 ContentDialog 取值）。
    /// 转发给镜像页 —— 登录仓库是唯一用到它的地方。
    /// </summary>
    public Func<Task<string?>>? PromptPassword
    {
        get => ImagesPage.PromptPassword;
        set => ImagesPage.PromptPassword = value;
    }

    // ---------------- 端点页（已拆为独立 VM）----------------
    /// <summary>
    /// 端点页的页面级 ViewModel：把所有运行中容器已发布的端口聚成一张表。
    /// 它只吃一个容器只读快照（<c>() =&gt; Containers</c>），不需要知道容器可变状态。
    /// </summary>
    public EndpointsViewModel Ports { get; }
    // ---------------- 批量操作（Select 模式）----------------
    // 竞品（WSL Container Desktop）的 Select 模式：列表进入多选后批量启停/删除。
    // 选中集合用 HashSet<string>（存**名称**而非对象引用）：列表刷新会就地
    // 合并容器实例（见 UpdateContainersInPlace），存引用会因实例替换而失效。

    [ObservableProperty] public partial bool IsSelectMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCountText))]
    [NotifyPropertyChangedFor(nameof(HasSelectionForBulk))]
    [NotifyPropertyChangedFor(nameof(CanBulkStart))]
    [NotifyPropertyChangedFor(nameof(CanBulkStop))]
    [NotifyPropertyChangedFor(nameof(CanBulkDelete))]
    public partial HashSet<string> SelectedNames { get; set; } = new();

    /// <summary>已选数量文本（Select 模式工具条用）。</summary>
    public string SelectedCountText => SelectedNames.Count.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCountText))]
    [NotifyPropertyChangedFor(nameof(HasSelectionForBulk))]
    [NotifyPropertyChangedFor(nameof(CanBulkStart))]
    [NotifyPropertyChangedFor(nameof(CanBulkStop))]
    [NotifyPropertyChangedFor(nameof(CanBulkDelete))]
    public partial bool HasSelectionForBulk { get; set; }

    [ObservableProperty] public partial bool CanBulkStart { get; set; }
    [ObservableProperty] public partial bool CanBulkStop { get; set; }
    [ObservableProperty] public partial bool CanBulkDelete { get; set; }

    // ---------------- 活动页（已拆为独立 VM）----------------
    /// <summary>
    /// 活动页面的页面级 ViewModel（<c>wslc events</c> 实时流）。
    ///
    /// <para>
    /// 第一个从本类拆出去的子 VM：它只依赖 <c>EventStreamService</c> 与一个 UI
    /// 调度队列，状态自洽；与本类的耦合只剩「弹提示 / 写状态栏 / 报错」三件事，
    /// 全部走事件上抛，由本类决定怎么呈现。
    /// </para>
    /// </summary>
    public ActivityViewModel Activity { get; }

    /// <summary>
    /// 构建页的页面级 ViewModel（<c>wslc build -t</c>）。
    /// 构建与容器 / 镜像状态无关，只把忙碌联动、状态栏、错误、成功四件事上抛。
    /// </summary>
    public BuildViewModel Build { get; }

    [ObservableProperty] public partial string ContainerExportPath { get; set; } = "";

    [RelayCommand]
    private async Task KillContainerAsync()
    {
        var target = SelectedContainer;
        if (target is null || !target.IsRunning || !TryBeginOp(out var ct)) return;
        var name = target.Name;
        var id = target.Id;
        try
        {
            if (_dialogs is not null && !await _dialogs.ConfirmAsync(
                    "强制终止容器", $"SIGKILL 不会给 {name} 里的进程清理机会，未落盘的数据会丢失。确定继续？")) return;
            if (!IsActionTargetValid(target, id) || !target.IsRunning) { Status = "目标已变化，操作未执行"; return; }
            await _client.KillContainerAsync(id, null, ct);
            try { await RefreshAfterContainerChangeAsync(ct); }
            catch (Exception ex) { ShowRefreshFailure(name, ex); return; }
            Status = $"已强制终止 {name}";
            IsInfoBarOpen = false;
        }
        catch (System.Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            EndOp();
        }
    }

    [RelayCommand]
    private async Task ExportContainerAsync()
    {
        var target = SelectedContainer;
        if (target is null || !TryBeginOp(out var ct)) return;
        var name = target.Name;
        var id = target.Id;
        try
        {
            var path = await PickSavePathAsync($"wslcui-{name}.tar");
            if (string.IsNullOrEmpty(path)) return;
            if (!IsActionTargetValid(target, id)) { Status = "目标已变化，操作未执行"; return; }
            Status = $"正在导出 {name}…";
            await _client.ExportContainerAsync(id, path, ct);
            ContainerExportPath = path;
            Status = $"已导出到 {path}";
            IsInfoBarOpen = false;
        }
        catch (System.Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            EndOp();
        }
    }

    /// <summary>
    /// 弹出保存对话框并返回用户选中的路径；取消返回 null。
    /// 与 <c>PickContextDirectory</c> 同一套 OwnerHandle 父窗口处理。
    /// </summary>
    /// <remarks>
    /// 必须 async：Picker 的完成要 UI 线程 pumping，
    /// <c>GetAwaiter().GetResult()</c> 在这里会死锁。
    /// </remarks>
    private async Task<string?> PickSavePathAsync(string suggestedName)
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker
        {
            SuggestedFileName = suggestedName,
        };
        picker.FileTypeChoices.Add("Tar 归档", new List<string> { ".tar" });
        // OwnerHandle 是 Intptr（值类型），恒非 null；为 0 表示还没被 MainWindow 注入，
        // 此时跳过 Initialize，picker 会以默认（无父窗口）方式弹出。
        if (OwnerHandle != IntPtr.Zero)
            InitializeWithWindow.Initialize(picker, OwnerHandle);
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    // --- 错误 / 提示上屏（InfoBar）---
    [ObservableProperty] public partial bool IsInfoBarOpen { get; set; }
    [ObservableProperty] public partial string InfoMessage { get; set; } = "";
    [ObservableProperty] public partial InfoBarSeverity InfoSeverity { get; set; } = InfoBarSeverity.Informational;

    // --- 派生状态：列表是否有数据（空状态用）。基于过滤后的集合。---
    [ObservableProperty] public partial bool HasContainers { get; set; }

    // --- 派生状态：是否有选中项（按钮启用用）---
    [ObservableProperty] public partial bool HasSelectedContainer { get; set; }

    // --- 派生状态：按钮是否可点（选中 / 输入 / 空闲 的组合）---
    [ObservableProperty] public partial bool CanActOnContainer { get; set; }
    [ObservableProperty] public partial bool CanStartContainer { get; set; }
    [ObservableProperty] public partial bool CanStopContainer { get; set; }
    // attach 仅对运行中容器有意义：未运行时容器内无前台进程可附加。
    [ObservableProperty] public partial bool CanAttachContainer { get; set; }

    // ---------------- 概览页（Dashboard）----------------
    // 首屏汇总：4 张计数卡 + 引擎健康卡 + 运行中容器性能表。
    // 计数一律走显式 [ObservableProperty] 字符串，而不是 get-only 派生属性 ——
    // 容器列表是**就地合并**（UpdateContainersInPlace 复用实例、不替换集合），
    // 集合级 [NotifyPropertyChangedFor] 不会触发，派生属性会一直显示陈旧数字。
    [ObservableProperty] public partial string DashboardRunningText { get; set; } = "0";
    [ObservableProperty] public partial string DashboardContainerTotalText { get; set; } = "0";
    [ObservableProperty] public partial string DashboardImageCountText { get; set; } = "0";
    [ObservableProperty] public partial string DashboardNetworkCountText { get; set; } = "0";
    [ObservableProperty] public partial string DashboardVolumeCountText { get; set; } = "0";
    [ObservableProperty] public partial string DashboardCpuTotalText { get; set; } = "—";
    [ObservableProperty] public partial bool HasDashboardStats { get; set; }

    // 引擎健康（数据来自 `wslc system info`）。Healthy 只在成功拿到版本号时为 true，
    // 拿不到就报「引擎不可用」而不是假装正常——概览页的首要职责是让故障可见。
    [ObservableProperty] public partial bool EngineHealthy { get; set; }
    [ObservableProperty] public partial string EngineStatusText { get; set; } = "检测中…";
    [ObservableProperty] public partial string EngineWslVersion { get; set; } = "—";
    [ObservableProperty] public partial string EngineKernelVersion { get; set; } = "—";
    [ObservableProperty] public partial string EngineSessionText { get; set; } = "—";

    // ---------------- 导航 / 搜索 / 排序 / 面板 ----------------

    [ObservableProperty] public partial ResourcePage CurrentPage { get; set; } = ResourcePage.Dashboard;
    [ObservableProperty] public partial bool IsDashboardPage { get; set; } = true;
    [ObservableProperty] public partial bool IsContainersPage { get; set; }
    [ObservableProperty] public partial bool IsImagesPage { get; set; }
    [ObservableProperty] public partial bool IsNetworksPage { get; set; }
    [ObservableProperty] public partial bool IsVolumesPage { get; set; }
    [ObservableProperty] public partial bool IsStatsPage { get; set; }
    [ObservableProperty] public partial bool IsBuildPage { get; set; }
    [ObservableProperty] public partial bool IsMaintenancePage { get; set; }
    [ObservableProperty] public partial bool IsEndpointsPage { get; set; }
    [ObservableProperty] public partial bool IsEventsPage { get; set; }
    [ObservableProperty] public partial bool CanCreateContainer { get; set; } = true;

    /// <summary>请求容器列表滚动到某个容器（创建成功后按可信 ID 定位）。</summary>
    public event EventHandler<ContainerInfo>? ContainerRevealRequested;

    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial string SortedColumn { get; set; } = "";
    [ObservableProperty] public partial bool SortDescending { get; set; }
    [ObservableProperty] public partial string SortSummary { get; set; } = "默认";

    [ObservableProperty] public partial ObservableCollection<ContainerInfo> FilteredContainers { get; set; } = new();

    /// <summary>指标卡与状态栏用的计数文本。用 string 而非 int，避免 x:Bind 的类型转换坑。</summary>
    // 5 个 summary 字符串：get-only，每次拉 binding 时按 5 个集合实时计算。
    // 上面的 [NotifyPropertyChangedFor] 装饰保证 5 个集合任一变化都会触发
    // 这 5 个字符串的 PropertyChanged，XAML OneWay 拉到最新值。
    public string RunningCountText => Containers.Count(c => c.IsRunning).ToString(CultureInfo.InvariantCulture);
    public string StoppedCountText => Containers.Count(c => !c.IsRunning).ToString(CultureInfo.InvariantCulture);
    public string StatsCountText => Stats.Count.ToString(CultureInfo.InvariantCulture);
    public string ResourceSummaryText => $"{Images.Count} / {Networks.Count} / {Volumes.Count}";
    public string StatusBarSummary => $"{Containers.Count} 容器 · {Images.Count} 镜像 · {Networks.Count} 网络 · {Volumes.Count} 卷";

    [ObservableProperty] public partial bool IsLogPaneOpen { get; set; }
    [ObservableProperty] public partial bool IsDetailOpen { get; set; } = true;

    /// <summary>
    /// 详情面板的实际可见性 = 用户开关 && 当前页有详情可看。
    /// 概览页没有「选中项」这个前提，340px 的固定面板只会白占宽度，
    /// 所以进概览页时强制收起；离开时按用户原开关恢复。
    /// </summary>
    [ObservableProperty] public partial bool IsDetailPaneVisible { get; set; } = true;

    /// <summary>
    /// 详情面板宽度。原先是硬编码 340 —— 键值行稍微长一点就换行，
    /// inspect 原文更是挤成一团。默认放宽到 380，「宽度」按钮循环 380 / 520 / 整页。
    /// </summary>
    [ObservableProperty] public partial double DetailPaneWidth { get; set; } = 380;

    // ---------------- 容器详情分区（SelectorBar Tab）----------------
    // 详情面板原先是一长串滚动（运行信息 + 资源 + 挂载 + 操作按钮），
    // 侧栏 380px 里要滚两屏才看得到操作按钮。分成四个 Tab 后每屏一件事。
    // 用四个独立 bool 而不是一个枚举索引：x:Bind 不能直接比较枚举值，
    // 加转换器反而绕；四个 bool 每个都能直接 ToVisibility。
    [ObservableProperty] public partial bool IsDetailOverviewTab { get; set; } = true;
    [ObservableProperty] public partial bool IsDetailDiagnosticsTab { get; set; }
    [ObservableProperty] public partial bool IsDetailStatsTab { get; set; }
    [ObservableProperty] public partial bool IsDetailMountsTab { get; set; }
    [ObservableProperty] public partial bool IsDetailActionsTab { get; set; }

    /// <summary>
    /// 切换容器详情的分区。<paramref name="tag"/> 来自
    /// <c>SelectorBarItem.Tag</c>；未知值（含 null）回落到「概览」。
    /// </summary>
    public void SelectContainerDetailTab(string? tag)
    {
        IsDetailOverviewTab = tag is null or "Overview";
        IsDetailDiagnosticsTab = tag == "Diagnostics";
        IsDetailStatsTab = tag == "Stats";
        IsDetailMountsTab = tag == "Mounts";
        IsDetailActionsTab = tag == "Actions";
    }

    /// <summary>
    /// 详情面板是否占满主内容区（列表列收成 0）。
    ///
    /// <para>
    /// 侧栏再宽也追不上「整页 + 分区」的信息密度 —— 这是对标竞品的过渡方案：
    /// 先让详情能整页读，页内 SelectorBar 分区留到下一轮。
    /// </para>
    /// </summary>
    [ObservableProperty] public partial bool IsDetailFullPage { get; set; }

    /// <summary>主内容列宽：整页详情时收成 0，把整个宽度让给详情。</summary>
    public GridLength MainColumnWidth => IsDetailFullPage
        ? new GridLength(0)
        : new GridLength(1, GridUnitType.Star);

    /// <summary>详情列宽：侧栏模式用 Auto（由面板自身宽度决定），整页模式吃满剩余空间。</summary>
    public GridLength DetailColumnWidth => IsDetailFullPage
        ? new GridLength(1, GridUnitType.Star)
        : GridLength.Auto;

    /// <summary>
    /// 详情面板的实际宽度。<see cref="double.NaN"/> 在 XAML 里表示 Auto ——
    /// 整页模式下必须交给父容器算，否则会被固定的 380 顶住。
    /// </summary>
    public double DetailPaneEffectiveWidth => IsDetailFullPage ? double.NaN : DetailPaneWidth;

    /// <summary>
    /// 面板左边框：侧栏档需要一条竖线把它和列表分开，整页档占满时那条线就成了
    /// 无意义的装饰（右边缘还有一条贴着窗口）。
    /// </summary>
    public Thickness DetailPaneBorderThickness => IsDetailFullPage
        ? new Thickness(0)
        : new Thickness(1, 0, 0, 0);
    [ObservableProperty] public partial string LogTarget { get; set; } = "";
    [ObservableProperty] public partial ElementTheme Theme { get; set; } = ElementTheme.Default;

    /// <summary>v1.8.0 日志抽屉的完整状态机（历史/跟踪/搜索/缓冲/容量提示）。</summary>
    public LogsViewModel LogsPanel { get; }

    /// <summary>v1.9.0 容器详情诊断摘要（共享一次 inspect，独立于 UI 控件）。</summary>
    public ContainerDiagnosticsViewModel DiagnosticsPanel { get; }

    // ---------------- IResourceAccess 实现（供页面级子 VM 使用）----------------
    // 显式实现而不是直接把属性类型改宽：接口实现要求返回类型**精确匹配**，
    // 而 ObservableCollection<T> 虽然实现了 IReadOnlyList<T>，属性声明类型仍不同。
    // 显式实现的好处是只读视图只在通过接口访问时生效，壳内部依旧用可变集合。
    IReadOnlyList<ContainerInfo> IResourceAccess.Containers => Containers;
    IReadOnlyList<ImageInfo> IResourceAccess.Images => Images;
    IReadOnlyList<NetworkInfo> IResourceAccess.Networks => Networks;
    IReadOnlyList<VolumeInfo> IResourceAccess.Volumes => Volumes;
    IReadOnlyList<StatInfo> IResourceAccess.Stats => Stats;

    private IntPtr _ownerHandle;

    /// <summary>
    /// Owner window handle, set by MainWindow so the FolderPicker can parent.
    /// 转发给需要弹选择器的子 VM（构建页的目录选择）—— 它们各自持有窗口句柄
    /// 副本，免得每次挑选目录都回头找壳要。
    /// </summary>
    public IntPtr OwnerHandle
    {
        get => _ownerHandle;
        set
        {
            _ownerHandle = value;
            Build.OwnerHandle = value;
        }
    }

    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchText);
    public bool HasSelection => CurrentPage switch
    {
        ResourcePage.Containers => HasSelectedContainer,
        ResourcePage.Images => ImagesPage.SelectedItem is not null,
        ResourcePage.Networks => NetworkPage.SelectedItem is not null,
        ResourcePage.Volumes => VolumePage.SelectedItem is not null,
        ResourcePage.Stats => StatsPage.SelectedItem is not null,
        _ => false,
    };

    public MainViewModel(IWslcClient client, IDialogService? dialogs = null)
        : this(client, dialogs, null)
    {
    }

    internal MainViewModel(IWslcClient client, IDialogService? dialogs, ILogUiScheduler? logUiScheduler)
    {
        _client = client;
        _dialogs = dialogs;
        LogsPanel = new LogsViewModel(client, logUiScheduler);
        LogsPanel.StatusRequested += (_, text) => Status = text;
        DiagnosticsPanel = new ContainerDiagnosticsViewModel(client);
        DiagnosticsPanel.StatusRequested += (_, text) => Status = text;
        DiagnosticsPanel.InspectApplied += OnDiagnosticsInspectApplied;

        // 活动页子 VM：只把它需要的三件事接回来，其余自理。
        Activity = new ActivityViewModel();
        Activity.NotifyRequested += (_, e) =>
        {
            InfoMessage = e.Message;
            InfoSeverity = e.Severity;
            IsInfoBarOpen = true;
        };
        Activity.StatusRequested += (_, text) => Status = text;
        Activity.ErrorRaised += (_, ex) => ShowError(ex);

        // 构建页子 VM：忙碌联动全局进度条，其余三件事按壳的统一规则呈现。
        Build = new BuildViewModel(client, this);
        Build.BusyChanged += (sender, busy) => SetPageBusy(sender!, busy);
        Build.StatusRequested += (_, text) => Status = text;
        Build.Succeeded += (_, _) => IsInfoBarOpen = false;
        Build.ErrorRaised += (_, ex) => ShowError(ex);

        // 端点页子 VM：只吃容器只读快照，两个回调由 MainWindow 后续注入（转发）。
        Ports = new EndpointsViewModel(() => Containers);
        Ports.StatusRequested += (_, text) => Status = text;
        Ports.NotifyRequested += (_, e) =>
        {
            InfoMessage = e.Message;
            InfoSeverity = e.Severity;
            IsInfoBarOpen = true;
        };

        // 维护页子 VM：靠 IResourceAccess 只读拿集合，prune 后让壳刷新 ——
        // 集合所有权仍在本类，不存在两份集合打架的可能。
        Maintenance = new MaintenanceViewModel(this, client, dialogs);
        Maintenance.BusyChanged += (sender, busy) => SetPageBusy(sender!, busy);
        Maintenance.StatusRequested += (_, text) => Status = text;
        Maintenance.Succeeded += (_, _) => IsInfoBarOpen = false;
        Maintenance.ErrorRaised += (_, ex) => ShowError(ex);

        // 采样子 VM：定时器与历史桶都在它内部；壳只负责把状态栏/提示/错误接回来。
        Sampling = new StatsSamplingViewModel(client, () => Containers);
        Sampling.StatusRequested += (_, text) => Status = text;
        Sampling.NotifyRequested += (_, e) =>
        {
            InfoMessage = e.Message;
            InfoSeverity = e.Severity;
            IsInfoBarOpen = true;
        };
        Sampling.ErrorRaised += (_, ex) => ShowError(ex);

        // 网络页子 VM：过滤/排序/选中保持都在基类，这里只接四个上抛通道。
        NetworkPage = new NetworksViewModel(this, client, dialogs);
        NetworkPage.BusyChanged += (sender, busy) => SetPageBusy(sender!, busy);
        NetworkPage.StatusRequested += (_, text) => Status = text;
        NetworkPage.Succeeded += (_, _) => IsInfoBarOpen = false;
        NetworkPage.ErrorRaised += (_, ex) => ShowError(ex);
        NetworkPage.NotifyRequested += (_, e) =>
        {
            InfoMessage = e.Message;
            InfoSeverity = e.Severity;
            IsInfoBarOpen = true;
        };

        // 卷页子 VM：比网络页多一条反向挂载映射（UsedBy），算法在纯函数里。
        VolumePage = new VolumesViewModel(this, client, dialogs);
        VolumePage.BusyChanged += (sender, busy) => SetPageBusy(sender!, busy);
        VolumePage.StatusRequested += (_, text) => Status = text;
        VolumePage.Succeeded += (_, _) => IsInfoBarOpen = false;
        VolumePage.ErrorRaised += (_, ex) => ShowError(ex);
        VolumePage.NotifyRequested += (_, e) =>
        {
            InfoMessage = e.Message;
            InfoSeverity = e.Severity;
            IsInfoBarOpen = true;
        };

        // 镜像页子 VM：六条命令横跨「进」（pull）与「出」（tag / push / login / logout）。
        ImagesPage = new ImagesViewModel(this, client, dialogs);
        ImagesPage.BusyChanged += (sender, busy) => SetPageBusy(sender!, busy);
        ImagesPage.StatusRequested += (_, text) => Status = text;
        ImagesPage.Succeeded += (_, _) => IsInfoBarOpen = false;
        ImagesPage.ErrorRaised += (_, ex) => ShowError(ex);
        ImagesPage.NotifyRequested += (_, e) =>
        {
            InfoMessage = e.Message;
            InfoSeverity = e.Severity;
            IsInfoBarOpen = true;
        };

        // 统计页列表子 VM：只吃 IResourceAccess，刷新入口由壳实现（快照后要回填容器）。
        StatsPage = new StatsViewModel(this);
        // 统计页选中行也要驱动右侧曲线目标（拆分 SelectedStat 时漏掉的钩子）。
        StatsPage.SelectionChanged += (_, _) => RebuildSparklineTarget();
        StatsPage.ErrorRaised += (_, ex) => ShowError(ex);

        RecomputeCanStates();
        // 首屏是概览页，而 OnCurrentPageChanged 只在页面**变化**时触发，
        // 默认值不会走到它 —— 这里补一次，否则 340px 详情面板会以「可见」
        // 初始值白占宽度，概览页右侧留出一大片空白。
        RecomputeDetailPaneVisible();
    }

    // ---------------- 属性变更钩子 ----------------

    protected override void OnPropertyChanging(PropertyChangingEventArgs e)
    {
        if (!_suppressBusyNotifications || e.PropertyName != nameof(IsBusy)) base.OnPropertyChanging(e);
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (!_suppressBusyNotifications || e.PropertyName != nameof(IsBusy)) base.OnPropertyChanged(e);
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (_suppressBusyNotifications) return;
        RecomputeCanStates();
        UpdateBulkStates();
        RefreshCommand.NotifyCanExecuteChanged();
        // 维护页的 prune 按钮原先由 CanPrune = !IsBusy 守门。拆成子 VM 后它只看
        // 自己的 IsPruning，会把「主刷新正在进行」漏掉 —— 这里把全局忙碌同步过去，
        // 保住「任何长操作期间都不该并发 prune」这条原有约束。
        Maintenance.SetGlobalBusy(value);
        NetworkPage.SetGlobalBusy(value);
        VolumePage.SetGlobalBusy(value);
        ImagesPage.SetGlobalBusy(value);
        Build.SetGlobalBusy(value);
    }

    partial void OnIsDetailOpenChanged(bool value) => RecomputeDetailPaneVisible();

    partial void OnDetailPaneWidthChanged(double value) =>
        OnPropertyChanged(nameof(DetailPaneEffectiveWidth));

    partial void OnIsDetailFullPageChanged(bool value)
    {
        OnPropertyChanged(nameof(MainColumnWidth));
        OnPropertyChanged(nameof(DetailColumnWidth));
        OnPropertyChanged(nameof(DetailPaneEffectiveWidth));
        OnPropertyChanged(nameof(DetailPaneBorderThickness));
    }

    partial void OnSelectedContainerChanged(ContainerInfo? value)
    {
        var removed = _selectedContainerRemoved;
        _selectedContainerRemoved = false;
        HasSelectedContainer = value is not null;
        LogTarget = value?.Name ?? "";
        if (_client is IContainerLogsClient)
        {
            // 新日志能力：完整状态机在 LogsPanel；旧 Logs 字段仅保留给兼容测试/旧后端。
            Logs = "";
            CancelLogs();
            if (removed) _ = LogsPanel.MarkTargetRemovedAsync();
            else if (IsLogPaneOpen && value is not null) _ = LogsPanel.OpenTargetAsync(value);
            else _ = LogsPanel.CloseAsync();
        }
        else
        {
            Logs = "";
            CancelLogs();
            if (IsLogPaneOpen && value is not null)
            {
                RequestLogs(value);
                LogsPanel.SetUnsupportedTarget(value);
            }
            else LogsPanel.SetUnsupportedTarget(null);
        }
        RecomputeCanStates();
        // 曲线目标在没选中 stats 行时回退到容器列表的选中项，所以这里也要跟一次。
        RebuildSparklineTarget();

        // 切换选中即取消上一次的 inspect 拉取，避免延迟返回把上一选中
        // 的 Mounts 覆盖到新选中的实例。
        _inspectGeneration++;
        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        _inspectCts = null;

        if (removed)
        {
            DiagnosticsPanel.MarkTargetRemoved();
        }
        else if (value is null)
        {
            DiagnosticsPanel.ClearTarget();
        }
        else
        {
            _ = DiagnosticsPanel.OpenTargetAsync(value);
        }

        if (_client is not IContainerDiagnosticsClient &&
            value is not null && !value.MountsLoaded)
            RequestInspect(value);
    }

    private bool IsLiveSelected(ContainerInfo target) =>
        ReferenceEquals(SelectedContainer, target) && Containers.Any(c => ReferenceEquals(c, target));

    private void RequestInspect(ContainerInfo target)
    {
        if (!IsLiveSelected(target)) return;
        _inspectGeneration++;
        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        _inspectCts = new CancellationTokenSource();
        var id = target.Id;
        if (!IsActionTargetValid(target, id))
        {
            target.MountsFailed = true;
            Status = "容器 ID 缺失或不唯一，无法安全读取挂载";
            VolumePage.RecomputeUsedBy(VolumePage.SelectedItem);
            return;
        }
        target.MountsFailed = false;
        _ = LoadContainerMountsAsync(target, id, _inspectGeneration, _inspectCts.Token);
    }

    [RelayCommand]
    private void RetryContainerMounts()
    {
        if (SelectedContainer is not { } target) return;
        if (_client is IContainerDiagnosticsClient)
        {
            if (DiagnosticsPanel.CanRefresh)
            {
                target.MountsFailed = false;
                _ = DiagnosticsPanel.RefreshAsync();
            }
            return;
        }
        if (!target.MountsLoaded) RequestInspect(target);
    }

    private void OnDiagnosticsInspectApplied(object? sender, ContainerInspectAppliedEventArgs e)
    {
        if (_disposed || !ReferenceEquals(e.Target, SelectedContainer)) return;
        if (e.Snapshot is { MountsAvailable: true } snapshot)
        {
            e.Target.Mounts = snapshot.Mounts;
            e.Target.MountsFailed = false;
            e.Target.MountsLoaded = true;
        }
        else
        {
            // 部分字段/挂载解析失败或查询失败时保留旧 Mounts 列表，但显式标为失败/未复核，
            // 不让旧值继续作为当前有效挂载参与卷关联。
            e.Target.MountsLoaded = false;
            e.Target.MountsFailed = true;
        }
        VolumePage.RecomputeUsedBy(VolumePage.SelectedItem);
    }

    /// <summary>
    /// 拉取选中容器的 Mounts 并回填。失败时静默（inspect 是辅助数据，
    /// 不能因它阻塞 UI 主流程），仅 Debug.WriteLine 留痕。
    /// </summary>
    private async Task LoadContainerMountsAsync(ContainerInfo target, string id, long generation, CancellationToken ct)
    {
        try
        {
            var mounts = await _client.InspectContainerAsync(id, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested || generation != _inspectGeneration || !IsActionTargetValid(target, id)) return;
            target.Mounts = mounts;
            target.MountsFailed = false;
            target.MountsLoaded = true;
            VolumePage.RecomputeUsedBy(VolumePage.SelectedItem);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[wslcUI] inspect {target.Name} 失败: {ex.Message}");
            if (!ct.IsCancellationRequested && generation == _inspectGeneration && IsActionTargetValid(target, id))
            {
                target.MountsFailed = true;
                Status = $"inspect {target.Name} 失败";
                VolumePage.RecomputeUsedBy(VolumePage.SelectedItem);
            }
        }
    }



    partial void OnContainersChanged(ObservableCollection<ContainerInfo> value) => ApplyFilter();
    partial void OnImagesChanged(ObservableCollection<ImageInfo> value) => ImagesPage.Refresh();
    partial void OnNetworksChanged(ObservableCollection<NetworkInfo> value) => NetworkPage.Refresh();
    partial void OnVolumesChanged(ObservableCollection<VolumeInfo> value) => VolumePage.Refresh();
    partial void OnStatsChanged(ObservableCollection<StatInfo> value) => StatsPage.Refresh();


    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(IsSearching));
        ApplyFilter();
    }

    partial void OnCurrentPageChanged(ResourcePage value)
    {
        // 离开卷页时清零「未查容器」提示计数：旧值属于上一卷的扫描，留着会显示陈旧数字。
        if (_lastPage == ResourcePage.Volumes && value != ResourcePage.Volumes)
            VolumePage.OnPageLeft();
        _lastPage = value;

        IsDashboardPage = value == ResourcePage.Dashboard;
        IsContainersPage = value == ResourcePage.Containers;
        IsImagesPage = value == ResourcePage.Images;
        IsNetworksPage = value == ResourcePage.Networks;
        IsVolumesPage = value == ResourcePage.Volumes;
        IsStatsPage = value == ResourcePage.Stats;
        IsBuildPage = value == ResourcePage.Build;
        IsMaintenancePage = value == ResourcePage.Maintenance;
        IsEndpointsPage = value == ResourcePage.Endpoints;
        IsEventsPage = value == ResourcePage.Events;
        // 进概览页刷新仪表盘：计数来自已加载集合（同步重算即可），
        // 引擎版本与资源快照要起子进程，走 fire-and-forget 不阻塞切页。
        if (value == ResourcePage.Dashboard)
        {
            UpdateDashboardSummary();
            _ = RefreshDashboardAsync();
        }
        // 进维护页时重算占用/可回收计数（数字来自 Images/Containers 的当前内容，
        // 而这两个集合可能在别的页面被就地合并过，光靠属性通知不可靠）。
        if (value == ResourcePage.Maintenance) Maintenance.Recompute();
        // 端点面板同样依赖容器的 Ports 列：容器在别的页面被就地合并过时
        // 面板不会自动跟着重算，进页时按当前集合重算一次。
        if (value == ResourcePage.Endpoints) Ports.Rebuild();
        // 进活动页开流、离开立刻关流：事件流是**永不退出**的长驻 wslc 进程，
        // 不关就会一直占着一个子进程 + 管道，与统计页的采样同理。
        // 离开统计页停采样：后台每 3 秒起一个 wslc 进程，不在该页时纯属浪费。
        if (value != ResourcePage.Stats && Sampling.IsSampling) Sampling.Stop();
        // 切页即清空搜索，避免"上页的过滤条件残留到本页"这种隐形状态。
        SearchText = "";
        // 网络页的搜索已下沉到子 VM，切页也要清，否则残留上一轮的过滤条件。
        NetworkPage.SearchText = "";
        VolumePage.SearchText = "";
        ImagesPage.SearchText = "";
        StatsPage.SearchText = "";
        OnPropertyChanged(nameof(HasSelection));

        // 切到卷页时重算反向表（用户可能新点过容器）。
        if (value == ResourcePage.Volumes) VolumePage.OnPageEntered();

        // 详情面板跟着页面走：概览页没有选中项，面板收起。
        RecomputeDetailPaneVisible();
    }

    /// <summary>详情面板可见性 = 用户开关 && 当前页不是概览页。</summary>
    private void RecomputeDetailPaneVisible()
    {
        IsDetailPaneVisible = IsDetailOpen && CurrentPage != ResourcePage.Dashboard;
        // 面板不可见时必须退出整页模式：否则主内容列仍是 0 宽，
        // 列表和详情同时消失，窗口看起来像坏了。
        if (!IsDetailPaneVisible) IsDetailFullPage = false;
    }

    /// <summary>
    /// 上一次的 CurrentPage。仅用于在 OnCurrentPageChanged 中检测"离开卷页"
    /// 以清零提示计数（partial void 参数 value 是新页，没法直接看旧页）。
    /// </summary>
    private ResourcePage _lastPage = ResourcePage.Containers;

    private void RecomputeCanStates()
    {
        CanCreateContainer = !IsBusy;
        CanActOnContainer = !IsBusy && SelectedContainer is { } target && IsActionTargetValid(target, target.Id);
        CanStartContainer = CanActOnContainer && SelectedContainer is { IsStopped: true };
        CanStopContainer = CanActOnContainer && SelectedContainer is { IsRunning: true };
        CanAttachContainer = CanActOnContainer && SelectedContainer is { IsRunning: true };

        OnPropertyChanged(nameof(HasSelection));
    }

    // ---------------- 过滤 + 排序 ----------------

    /// <summary>
    /// 重建可见集合。列表绑定 Filtered*，原始集合只作数据源。
    /// 五个视图集合都走 <see cref="SyncInView{T}"/> 做差量、不换实例（原因见该方法注释）。
    /// </summary>
    private void ApplyFilter()
    {
        var q = (SearchText ?? "").Trim();
        var desc = SortDescending;

        // 同步前记下选中项的业务键。镜像/网络/卷/stats 每轮刷新都是**新模型实例**，
        // 同步后旧实例必然已不在视图里，选中状态需要靠这个键重新指回新实例；
        // 指不到才清空（该行真消失了）。不依赖"ListView 在 Remove 时会不会把 TwoWay
        // 的 SelectedX 回写成 null"这种版本相关行为 —— 回不回来都由这里兜住。

        var visibleContainers = Containers
            .Where(c => Matches(q, c.Name, c.Image, c.StatusLabel, c.Ports, c.MountListCell))
            .ToList();
        SyncInView(FilteredContainers, SortedColumn == "MountListCell"
            ? OrderByInt(visibleContainers, c => c.MountCount, desc)
            : OrderBy(visibleContainers, SortedColumn switch
            {
                "Image" => c => c.Image,
                "Status" => c => c.StatusLabel,
                "Ports" => c => c.Ports,
                "Cpu" => c => c.Cpu,
                "CreatedAt" => c => c.CreatedAt,
                _ => c => c.Name,
            }, numeric: SortedColumn is "Cpu" or "CreatedAt", desc));
        // 容器这一页**不按业务键恢复**：实例由 UpdateContainersInPlace 按名复用，
        // 正常刷新时选中项一直在视图里，不需要动。反过来，选中项被移出视图
        // （容器被外部删掉 / 被搜索条件排除）就必须显式清空 —— 留着它，停止/删除/
        // 终端会继续打到不存在的容器上，比丢选中严重得多；而"ListView 在 Remove 时
        // 必然把 TwoWay 的 SelectedItem 回写成 null"是不能依赖的版本相关行为。
        if (SelectedContainer is not null && !FilteredContainers.Contains(SelectedContainer))
            SelectedContainer = null;

        HasContainers = FilteredContainers.Count > 0;

        // 5 个 summary 字符串已改为 get-only，XAML 拉 binding 时按 5 个集合实时算。
        // 显式 PropertyChanged 通知（防 XAML 把集合 setter 通知合并掉），
        // 让 status bar / metric card 在本帧内拉新值。
        OnPropertyChanged(nameof(RunningCountText));
        OnPropertyChanged(nameof(StoppedCountText));
        OnPropertyChanged(nameof(StatsCountText));
        OnPropertyChanged(nameof(ResourceSummaryText));
        OnPropertyChanged(nameof(StatusBarSummary));
    }

    /// <summary>
    /// 把视图集合的内容差量同步成 <paramref name="desired"/>，<b>保持集合实例不变</b>。
    ///
    /// <para>
    /// 不能直接给 <c>Filtered*</c> 赋一个新 <see cref="ObservableCollection{T}"/>：
    /// ListView 的 ItemsSource 一换实例就清空选中，而 <c>SelectedItem</c> 是 TwoWay 绑定，
    /// null 会回写进 ViewModel —— 详情面板空白、<c>LogTarget</c> 被清、inspect 的 CTS 取消，
    /// 用户每次刷新都得重新点一遍行。容器页尤其致命：<c>UpdateContainersInPlace</c>
    /// 专门按名复用实例来保住选中，换 ItemsSource 会把这套设计整个抵消掉。
    /// </para>
    ///
    /// <para>
    /// 这里只做差量：先倒序移除已消失项，再按目标顺序插入 / Move 到位。
    /// 留下的行既不会被重建也不会被取消选中，滚动位置同样不动。
    /// 按<b>引用</b>比较（这些模型都没重写 <c>Equals</c>）—— 模型实例换代时，
    /// 调用方需自己按业务键恢复选中，见 <see cref="ApplyFilter"/>。
    /// </para>
    /// </summary>
    internal static void SyncInView<T>(ObservableCollection<T> view, IReadOnlyList<T> desired)
        where T : class
    {
        var wanted = new HashSet<T>(desired, ReferenceEqualityComparer.Instance);
        for (var i = view.Count - 1; i >= 0; i--)
            if (!wanted.Contains(view[i])) view.RemoveAt(i);

        for (var i = 0; i < desired.Count; i++)
        {
            // 前 i 项已就位，只需从 i 往后找同一实例。
            var at = -1;
            for (var j = i; j < view.Count; j++)
                if (ReferenceEquals(view[j], desired[i])) { at = j; break; }

            if (at < 0) view.Insert(i, desired[i]);
            else if (at != i) view.Move(at, i);
        }
    }

    private static bool Matches(string query, params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        return fields.Any(f => f is not null && f.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private static List<T> OrderBy<T>(IEnumerable<T> source, Func<T, string> selector,
                                      bool numeric, bool descending)
    {
        var list = source.ToList();
        var factor = descending ? -1 : 1;
        list.Sort((a, b) =>
        {
            var x = selector(a) ?? "";
            var y = selector(b) ?? "";
            var cmp = numeric
                // 单位感知折算："451MB" 与 "1.5GB"、"2 周前" 与 "3 个月前" 都必须按真实
                // 量级比，只取前导数字会把两者都排反（见 NaturalSortKey 的类注释）。
                ? NaturalSortKey.Rank(x).CompareTo(NaturalSortKey.Rank(y))
                : string.Compare(x, y, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase);
            // List.Sort 不稳定：数值相等（例如两行的创建时间都解析不了、都落在
            // Unrankable）时必须再按原文比一次，否则同值行的次序每刷一次换一个样。
            if (cmp == 0 && numeric)
                cmp = string.Compare(x, y, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase);
            return cmp * factor;
        });
        return list;
    }

    /// <summary>按 int 键排序——用于「卷」列按挂载数排，避免走字符串前缀数字解析失真（`pgdata +1` 拼字符串会被错配）。</summary>
    private static List<T> OrderByInt<T>(IEnumerable<T> source, Func<T, int> selector, bool descending)
    {
        var list = source.ToList();
        var factor = descending ? -1 : 1;
        list.Sort((a, b) => selector(a).CompareTo(selector(b)) * factor);
        return list;
    }

    // ---------------- 导航 / 排序 / 面板命令 ----------------

    [RelayCommand]
    private void Navigate(string page)
    {
        if (!Enum.TryParse<ResourcePage>(page, ignoreCase: true, out var target)) return;
        CurrentPage = target;
    }

    [RelayCommand]
    private void SortBy(string column)
    {
        if (string.Equals(SortedColumn, column, StringComparison.OrdinalIgnoreCase))
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortedColumn = column;
            SortDescending = false;
        }
        SortSummary = $"{LabelOf(column)} {(SortDescending ? "↓" : "↑")}";
        ApplyFilter();
    }

    [RelayCommand]
    private void ClearSort()
    {
        SortedColumn = "";
        SortDescending = false;
        SortSummary = "默认";
        ApplyFilter();
    }

    [RelayCommand]
    private void ToggleLogPane() => IsLogPaneOpen = !IsLogPaneOpen;

    [RelayCommand]
    private void ToggleDetail() => IsDetailOpen = !IsDetailOpen;

    /// <summary>
    /// 详情面板宽度循环：380 → 520 → 整页 → 380。
    /// 整页档把列表列收成 0，让详情占满主内容区（对标竞品的整页详情）。
    /// </summary>
    [RelayCommand]
    private void CycleDetailWidth()
    {
        if (IsDetailFullPage)
        {
            IsDetailFullPage = false;
            DetailPaneWidth = 380;
            return;
        }

        if (DetailPaneWidth < 500)
        {
            DetailPaneWidth = 520;
            return;
        }

        IsDetailFullPage = true;
    }
    [RelayCommand]
    private void ToggleTheme() =>
        Theme = Theme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    // ---------------- 操作基础设施 ----------------

    private void SetPageBusy(object owner, bool busy)
    {
        if (_disposed) return;
        if (_busyTransition || _repairingIdleProjections)
        {
            if (busy) throw new InvalidOperationException("已有操作正在进行。");
            return;
        }
        if (busy)
        {
            if (((IResourceAccess)this).IsBusy)
                throw new InvalidOperationException("已有操作正在进行。");
            _pageOwner = owner;
            EnterBusy(() => _pageOwner = null);
        }
        else if (ReferenceEquals(_pageOwner, owner))
        {
            ExitBusy(() => _pageOwner = null);
        }
    }

    // Property notifications are synchronous and may both throw and reenter. Keep
    // the real access gate closed until the claim and observable value agree.
    private void EnterBusy(Action releaseClaim)
    {
        _busyTransition = true;
        try
        {
            IsBusy = true;
        }
        catch
        {
            releaseClaim();
            ResetBusyValue();
            _busyTransition = false;
            RepairIdleProjections(full: true);
            throw;
        }
        finally
        {
            _busyTransition = false;
        }
    }

    private void ExitBusy(Action releaseClaim)
    {
        ExceptionDispatchInfo? failure = null;
        _busyTransition = true;
        try
        {
            releaseClaim();
            if (!_disposed)
            {
                try { IsBusy = false; }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                    ResetBusyValue();
                }
            }
        }
        finally
        {
            _busyTransition = false;
        }
        var repairFailure = RepairIdleProjections(full: failure is not null);
        (failure ?? repairFailure)?.Throw();
    }

    private void ResetBusyValue()
    {
        try { IsBusy = false; }
        catch
        {
            // PropertyChanging can abort the generated setter before the backing
            // field is written. Force just this value down without callbacks.
            _suppressBusyNotifications = true;
            try { IsBusy = false; }
            finally { _suppressBusyNotifications = false; }
        }
    }

    private ExceptionDispatchInfo? RepairIdleProjections(bool full)
    {
        ExceptionDispatchInfo? failure = null;
        void TryRepair(Action action)
        {
            // Disposal may occur synchronously during an earlier notification.
            if (((IResourceAccess)this).IsBusy) return;
            try { action(); }
            catch (Exception ex) { failure ??= ExceptionDispatchInfo.Capture(ex); }
        }

        _repairingIdleProjections = true;
        try
        {
            if (full)
            {
                TryRepair(RecomputeCanStates);
                TryRepair(UpdateBulkStates);
                TryRepair(() => RefreshCommand.NotifyCanExecuteChanged());
                TryRepair(() => Maintenance.SetGlobalBusy(false));
                TryRepair(() => NetworkPage.SetGlobalBusy(false));
                TryRepair(() => VolumePage.SetGlobalBusy(false));
            }
            // These also consult IResourceAccess.IsBusy and therefore must be
            // recomputed after the transition gate itself has been released.
            TryRepair(() => ImagesPage.SetGlobalBusy(false));
            TryRepair(() => Build.SetGlobalBusy(false));
        }
        finally
        {
            _repairingIdleProjections = false;
        }
        return failure;
    }

    private bool TryBeginOp(out CancellationToken ct)
    {
        ct = default;
        if (_repairingIdleProjections || ((IResourceAccess)this).IsBusy) return false;
        _opCts = new CancellationTokenSource();
        ct = _opCts.Token;
        _foregroundOwner = ForegroundOwner.Operation;
        EnterBusy(ReleaseOperation);
        return true;
    }

    private void ReleaseOperation()
    {
        _opCts?.Dispose();
        _opCts = null;
        _foregroundOwner = ForegroundOwner.None;
    }

    private void EndOp()
    {
        if (_busyTransition || _foregroundOwner != ForegroundOwner.Operation) return;
        ExitBusy(ReleaseOperation);
    }

    public bool TryBeginEventRefresh()
    {
        if (_repairingIdleProjections || ((IResourceAccess)this).IsBusy) return false;
        _foregroundOwner = ForegroundOwner.EventRefresh;
        EnterBusy(() => _foregroundOwner = ForegroundOwner.None);
        return true;
    }

    public void EndEventRefresh()
    {
        if (_busyTransition || _foregroundOwner != ForegroundOwner.EventRefresh) return;
        ExitBusy(() => _foregroundOwner = ForegroundOwner.None);
    }

    private void ShowError(System.Exception ex)
    {
        if (_disposed) return;
        string msg;
        InfoBarSeverity severity;
        if (ex is OperationCanceledException)
        {
            msg = "操作已取消。";
            severity = InfoBarSeverity.Informational;
            Status = "已取消";
        }
        else
        {
            // 展开 AggregateException，拿到最有信息量的内层消息。
            var inner = ex is System.AggregateException ae && ae.InnerException is not null
                ? ae.InnerException
                : ex;
            // wslc 报错带「错误代码: XXX」机器码，先翻译成中文建议；
            // 未命中映射（TranslateCliError 返回 null）保留原文兜底。
            msg = WslcCli.TranslateCliError(inner.Message) ?? inner.Message;
            severity = InfoBarSeverity.Error;
            Status = "错误";
            // InfoBar 会被用户随手关掉，文件里留一份原始错误便于事后排查。
            AppLog.Warn($"操作失败：{msg}", ex);
        }

        InfoMessage = msg;
        InfoSeverity = severity;
        IsInfoBarOpen = true;
    }

    [RelayCommand]
    private void DismissInfo() => IsInfoBarOpen = false;

    /// <summary>
    /// 把 `wslc stats` 快照按容器名回填到 Containers，让列表与详情面板能看到
    /// CPU / 内存。stats 是一次性快照，未刷新时这些字段保持「—」；
    /// 上次有快照、这次没有的容器（已停止/已删除于 stats 视图）会被重置回「—」。
    /// </summary>
    private void MergeStatsIntoContainers()
    {
        var map = new Dictionary<ContainerInfo, StatInfo>();
        foreach (var s in Stats)
        {
            var container = ResolveStatsContainer(s);
            if (container is not null) map.TryAdd(container, s);
        }
        foreach (var c in Containers)
        {
            if (map.TryGetValue(c, out var s))
            {
                c.Cpu = s.Cpu;
                c.Mem = s.Mem;
                c.MemPercent = s.MemPercent;
                c.NetIo = s.NetIo;
                c.Pids = s.Pids;
                c.HasStats = true;
            }
            else if (c.HasStats)
            {
                // 该容器已不在 stats 快照里 → 清掉旧数据，避免显示过期数值。
                c.Cpu = "—";
                c.Mem = "—";
                c.MemPercent = "—";
                c.NetIo = "—";
                c.Pids = "—";
                c.HasStats = false;
            }
        }
    }

    private ContainerInfo? ResolveStatsContainer(StatInfo stat)
    {
        if (string.IsNullOrWhiteSpace(stat.Container) || string.IsNullOrWhiteSpace(stat.ContainerId)) return null;
        var names = Containers.Where(c => string.Equals(c.Name, stat.Container, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        var ids = Containers.Where(c => ContainerIdsMatch(c.Id, stat.ContainerId)).Take(2).ToArray();
        return names.Length == 1 && ids.Length == 1 && ReferenceEquals(names[0], ids[0]) ? names[0] : null;
    }

    /// <summary>
    /// 两次列表的名称和可信 ID 一致，且无同快照 ID 歧义时才复用对象。
    /// ID 为空、过短或冲突均当作身份变化，绝不继承旧对象的挂载及采样。
    /// </summary>
    internal void UpdateContainersInPlace(IReadOnlyList<ContainerInfo> fresh)
    {
        var oldIds = Containers.Select(c => (Item: c, Id: c.Id)).ToArray();
        var existing = Containers.GroupBy(c => c.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var incoming = fresh.Where(c => !string.IsNullOrEmpty(c.Name))
            .GroupBy(c => c.Name, StringComparer.Ordinal).ToList();
        var retained = new HashSet<ContainerInfo>();
        var additions = new List<ContainerInfo>();

        foreach (var group in incoming)
        {
            var f = group.First();
            var oldGroup = existing.GetValueOrDefault(f.Name);
            var cur = oldGroup?.Count == 1 ? oldGroup[0] : null;
            var trusted = group.Count() == 1 && cur is not null && ContainerIdsMatch(cur.Id, f.Id)
                && !fresh.Any(other => !ReferenceEquals(other, f) &&
                    string.Equals(other.Name, f.Name, StringComparison.OrdinalIgnoreCase))
                && !oldIds.Any(other => !ReferenceEquals(other.Item, cur) &&
                    (ContainerIdsMatch(other.Id, cur.Id) || ContainerIdsMatch(other.Id, f.Id)))
                && !fresh.Any(other => !ReferenceEquals(other, f) &&
                    (ContainerIdsMatch(other.Id, cur.Id) || ContainerIdsMatch(other.Id, f.Id)));

            if (trusted)
            {
                retained.Add(cur!);
                // 较短的后续快照不能抹掉已验证的更长身份见证，否则
                // full-A → short → full-B 会把不同容器误认为同一个。
                if (f.Id.Length > cur!.Id.Length) cur.Id = f.Id;
                cur.Image = f.Image;
                cur.Status = f.Status;
                cur.Ports = f.Ports;
                cur.CreatedAt = f.CreatedAt;
            }
            else
            {
                // list 只负责元数据，不信任其对象上可能残留的按需 inspect/stats。
                // 完全同名重复行仅显示一个无身份的占位行，不能任选首个 ID 操作或
                // 关联统计；不同大小写的同名行保留，并由身份守卫共同判为歧义。
                additions.Add(new ContainerInfo
                {
                    // 折叠同名行前，先对原始快照中的所有 ID 判重；否则
                    // [web:A, web:B, db:A] 会让 db 的重复 ID 被占位行掩盖。
                    Name = f.Name, Id = group.Count() == 1 && fresh.Count(other => ContainerIdsMatch(other.Id, f.Id)) == 1 ? f.Id : "", Image = f.Image, Status = f.Status,
                    Ports = f.Ports, CreatedAt = f.CreatedAt,
                });
            }
        }

        var removed = Containers.Where(c => !retained.Contains(c)).ToList();
        var invalidNames = removed.Select(c => c.Name).Concat(additions.Select(c => c.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (invalidNames.Count > 0)
        {
            _containerGeneration++;
            if (SelectedContainer is not null && removed.Contains(SelectedContainer))
            {
                _selectedContainerRemoved = true;
                SelectedContainer = null;
            }

            // 先从视图移除旧引用，让 ListView 同步清理 SelectedItems；不能只清名称集合。
            foreach (var old in removed) FilteredContainers.Remove(old);
            SetBulkSelection(SelectedNames.Where(name => !invalidNames.Contains(name)).ToArray());
            foreach (var name in invalidNames) Sampling.ForgetContainer(name);
            Stats = new ObservableCollection<StatInfo>(Stats.Where(s => !invalidNames.Contains(s.Container) &&
                !oldIds.Any(old => removed.Contains(old.Item) &&
                    (ContainerIdsMatch(old.Id, s.Container) || ContainerIdsMatch(old.Id, s.ContainerId)))));
        }

        foreach (var old in removed) Containers.Remove(old);
        foreach (var added in additions) Containers.Add(added);

        // 主刷新后面还有多个 await；身份与反查必须在列表合并的同一同步阶段失效。
        if (invalidNames.Count > 0)
        {
            // A newly added name can make an otherwise retained row ambiguous
            // (e.g. web and WEB). Revalidate against the complete new list.
            var verified = Stats.Where(s => ResolveStatsContainer(s) is not null).ToArray();
            if (verified.Length != Stats.Count)
                Stats = new ObservableCollection<StatInfo>(verified);
            RebuildContainerView();
            VolumePage.RecomputeUsedBy(VolumePage.SelectedItem);
            UpdateDashboardSummary();
            RecomputeCanStates();
            UpdateBulkStates();
        }
    }

    internal static bool ContainerIdsMatch(string? left, string? right) => ContainerIdMatcher.Matches(left, right);

    /// <summary>
    /// 把「当前该画哪个容器」告诉采样子 VM：优先统计页选中的行，回退到容器列表
    /// 的选中项，并在每次同步时复验目标身份。
    /// </summary>
    private void RebuildSparklineTarget()
    {
        if (StatsPage.SelectedItem is { Container.Length: > 0 } stat)
            Sampling.SetTarget(stat.Container, stat.ContainerId);
        else
            Sampling.SetTarget(SelectedContainer?.Name, SelectedContainer?.Id);
    }

    private void RebuildContainerView()
    {
        MergeStatsIntoContainers();
        ApplyFilter();
        // 容器状态是就地合并的（实例不变），OnSelectedContainerChanged 不会触发；
        // 不补这一下，刷新后「附加 / 浏览文件」会停留在旧状态。
        RecomputeCanStates();
        // 当前选中容器的运行状态变化时刷新诊断；身份失效则清空旧值。
        DiagnosticsPanel.OnContainerListUpdated(SelectedContainer);

        // 卷页在当前可见时，新一次 Refresh 容器列表可能改写 Mounts；
        // 重新扫一次确保反向映射不陈旧。
        if (CurrentPage == ResourcePage.Volumes)
            VolumePage.RecomputeUsedBy(VolumePage.SelectedItem);
    }

    private static string LabelOf(string column) => column switch
    {
        "Name" => "名称",
        "Image" => "镜像",
        "Status" => "状态",
        "Ports" => "端口",
        "Cpu" => "CPU",
        "CreatedAt" => "创建",
        "MountListCell" => "卷",
        "Repository" => "仓库",
        "Tag" => "标签",
        "Size" => "大小",
        "Driver" => "驱动",
        "Scope" => "作用域",
        "Mountpoint" => "挂载点",
        "Container" => "容器",
        "Mem" => "内存",
        "MemPercent" => "内存%",
        "NetIo" => "网络 I/O",
        "BlockIo" => "块 I/O",
        "Pids" => "PID",
        _ => column,
    };

    // ---------------- 命令 ----------------

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        await RefreshAllAsync();
    }

    private bool CanRefresh() => !IsBusy;

    /// <summary>
    /// 全量刷新本体。与 <see cref="RefreshAsync"/> 分开是因为「启动 / 停止 / 删除」
    /// 成功后要在自己已经持锁（IsBusy=true）的状态下内部刷新；若走命令入口会被
    /// CanExecute / IsBusy 守卫挡掉。
    /// </summary>
    private async Task RefreshAllAsync()
    {
        if (!TryBeginOp(out var ct)) return;
        try
        {
            Status = "刷新中…";
            await RefreshAllCoreAsync(ct);
            Status = $"已加载 {Containers.Count} 容器 / {Images.Count} 镜像 / {Networks.Count} 网络 / {Volumes.Count} 卷";
            IsInfoBarOpen = false;
        }
        catch (System.Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            EndOp();
        }
    }

    private async Task RefreshAllCoreAsync(CancellationToken ct)
    {
        await RefreshContainersAsync(ct);
        await RefreshImagesAsync(ct);
        await RefreshNetworksAsync(ct);
        await RefreshVolumesAsync(ct);
        Maintenance.Recompute();
        Ports.Rebuild();
        UpdateDashboardSummary();
    }

    private bool HasSafeContainerIdentity(ContainerInfo target, string id) =>
        !_disposed && !string.IsNullOrWhiteSpace(target.Name) &&
        Containers.Any(c => ReferenceEquals(c, target)) && ContainerIdsMatch(target.Id, id) &&
        !Containers.Any(c => !ReferenceEquals(c, target) &&
            (string.Equals(c.Name, target.Name, StringComparison.OrdinalIgnoreCase) || ContainerIdsMatch(c.Id, id)));

    private bool IsActionTargetValid(ContainerInfo target, string id) =>
        IsLiveSelected(target) && HasSafeContainerIdentity(target, id);

    private void ShowRefreshFailure(string target, Exception ex)
    {
        Status = $"{target} 操作已成功，但刷新失败";
        InfoMessage = $"操作已成功，但刷新失败：{ex.Message}。请手动刷新。";
        InfoSeverity = InfoBarSeverity.Warning;
        IsInfoBarOpen = true;
    }

    private async Task RefreshAfterContainerChangeAsync(CancellationToken ct)
    {
        await RefreshContainersAsync(ct);
        await RefreshVolumesAsync(ct);
        await RefreshStatsCoreAsync(ct);
        Maintenance.Recompute();
        Ports.Rebuild();
        UpdateDashboardSummary();
    }

    private async Task RunContainerOperationAsync(string label, Func<ContainerInfo, bool> applicable,
        Func<string, CancellationToken, Task> operation, bool confirm = false)
    {
        var target = SelectedContainer;
        if (target is null || !applicable(target) || !IsActionTargetValid(target, target.Id) || !TryBeginOp(out var ct)) return;
        var name = target.Name;
        var id = target.Id;
        try
        {
            if (confirm && _dialogs is not null && !await _dialogs.ConfirmAsync("删除容器",
                $"确定删除容器「{name}」吗？此操作不可撤销，相关数据将一并移除。")) return;
            if (!IsActionTargetValid(target, id) || !applicable(target))
            { Status = "容器身份或状态已变化，操作未执行"; return; }
            Status = $"{label} {name} …";
            Exception? operationError = null;
            try { await operation(id, ct); }
            catch (Exception ex) { operationError = ex; }
            // CLI 报错或取消不能证明变更未发生。即使本次令牌已取消，也要用
            // 独立令牌尝试重新读取，避免残留旧容器及危险按钮。
            Exception? refreshError = null;
            if (!_disposed)
            {
                try { await RefreshAfterContainerChangeAsync(CancellationToken.None); }
                catch (Exception ex) { refreshError = ex; }
            }
            if (_disposed) return;
            if (operationError is not null)
            {
                ShowError(operationError);
                if (refreshError is not null)
                {
                    Status += "，刷新失败";
                    InfoMessage += $"\n刷新失败：{refreshError.Message}。请手动刷新。";
                    if (operationError is OperationCanceledException) InfoSeverity = InfoBarSeverity.Warning;
                }
                return;
            }
            if (refreshError is not null) { ShowRefreshFailure(name, refreshError); return; }
            Status = $"已{label} {name}";
            IsInfoBarOpen = false;
        }
        catch (Exception ex) { ShowError(ex); }
        finally { EndOp(); }
    }

    [RelayCommand]
    private Task StartAsync() => RunContainerOperationAsync("启动", c => c.IsStopped, _client.StartAsync);

    [RelayCommand]
    private Task StopAsync() => RunContainerOperationAsync("停止", c => c.IsRunning, _client.StopAsync);

    [RelayCommand]
    private Task RestartAsync() => RunContainerOperationAsync("重启", c => c.IsRunning || c.IsStopped, _client.RestartAsync);

    [RelayCommand]
    private Task DeleteContainerAsync() => RunContainerOperationAsync("删除", _ => true, _client.DeleteContainerAsync, true);
    partial void OnIsLogPaneOpenChanged(bool value)
    {
        if (!value)
        {
            CancelLogs();
            if (_client is IContainerLogsClient) _ = LogsPanel.CloseAsync();
            else LogsPanel.SetUnsupportedTarget(null);
        }
        else if (SelectedContainer is { } target)
        {
            if (_client is IContainerLogsClient) _ = LogsPanel.OpenTargetAsync(target);
            else
            {
                RequestLogs(target);
                LogsPanel.SetUnsupportedTarget(target);
            }
        }
    }

    [RelayCommand]
    private void ShowLogs()
    {
        if (SelectedContainer is null) return;
        if (!IsLogPaneOpen)
        {
            IsLogPaneOpen = true;
            return;
        }
        if (_client is IContainerLogsClient) _ = LogsPanel.LoadHistoryCommand.ExecuteAsync(null);
        else RequestLogs(SelectedContainer);
    }

    private void CancelLogs()
    {
        _logsGeneration++;
        _logsCts?.Cancel();
        _logsCts?.Dispose();
        _logsCts = null;
    }

    private void RequestLogs(ContainerInfo target)
    {
        if (!IsLogPaneOpen || !IsLiveSelected(target)) return;
        CancelLogs();
        Logs = "";
        var id = target.Id;
        if (!IsActionTargetValid(target, id))
        {
            Logs = "容器 ID 缺失或不唯一，无法安全读取日志。请刷新后重试。";
            Status = "无法安全读取容器日志";
            return;
        }
        _logsCts = new CancellationTokenSource();
        _ = LoadLogsAsync(target, id, _logsGeneration, _logsCts.Token);
    }

    private async Task LoadLogsAsync(ContainerInfo target, string id, long generation, CancellationToken ct)
    {
        try
        {
            var logs = await _client.GetLogsAsync(id, ct);
            if (ct.IsCancellationRequested || generation != _logsGeneration || !IsLogPaneOpen || !IsActionTargetValid(target, id)) return;
            Logs = logs;
            Status = $"{target.Name} 日志已加载";
            IsInfoBarOpen = false;
        }
        catch (System.Exception ex)
        {
            if (!ct.IsCancellationRequested && generation == _logsGeneration && IsLogPaneOpen && IsActionTargetValid(target, id))
                ShowError(ex);
        }
    }

    /// <summary>
    /// 重新拉一次资源快照（<c>wslc stats</c>）。<see cref="IResourceAccess"/> 的实现：
    /// 快照换掉后这里还要回填容器数值、重算概览页 CPU 合计，
    /// 所以刷新入口留在壳、由统计页子 VM 调用。
    /// </summary>
    public async Task RefreshStatsAsync()
    {
        if (!TryBeginOp(out var ct)) return;
        try
        {
            Status = "读取资源统计…";
            if (await RefreshStatsCoreAsync(ct))
            {
                Status = $"已加载 {Stats.Count} 个容器的资源统计";
                if (_unverifiedStatsCount > 0)
                {
                    InfoMessage = $"另有 {_unverifiedStatsCount} 行统计无法与当前容器身份核对，已忽略；请刷新容器列表后重试。";
                    InfoSeverity = InfoBarSeverity.Warning;
                    IsInfoBarOpen = true;
                }
                else IsInfoBarOpen = false;
            }
        }
        catch (System.Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            EndOp();
        }
    }

    private async Task<bool> RefreshStatsCoreAsync(CancellationToken ct)
    {
        var generation = _containerGeneration;
        var request = ++_statsRequestGeneration;
        try
        {
            var stats = await _client.GetStatsAsync(ct);
            if (_disposed || ct.IsCancellationRequested || generation != _containerGeneration || request != _statsRequestGeneration) return false;
            // 重复名称或 ID 的统计行全部拒绝，而不是选第一条或重复累计。
            // 同名但 ID 缺失/不匹配的行也意味着来源快照有歧义。
            var verified = stats.Where(stat => ResolveStatsContainer(stat) is not null &&
                stats.Count(other => string.Equals(other.Container, stat.Container, StringComparison.OrdinalIgnoreCase) ||
                    ContainerIdsMatch(other.ContainerId, stat.ContainerId)) == 1).ToArray();
            _unverifiedStatsCount = stats.Count - verified.Length;
            Stats = new ObservableCollection<StatInfo>(verified);
            RebuildContainerView();
            UpdateDashboardSummary();
            return true;
        }
        catch when (_disposed || ct.IsCancellationRequested || generation != _containerGeneration || request != _statsRequestGeneration)
        {
            // 忽略已经失效的旧请求及其错误。
            return false;
        }
    }

    // ---------------- 概览页数据 ----------------

    /// <summary>
    /// 重算概览页计数卡与 CPU 汇总。纯内存计算、不起子进程，
    /// 所以主刷新、stats 快照、进页时都可以随时调。
    /// </summary>
    /// <summary>
    /// 概览页计数卡重算。公开给外壳的事件驱动自动刷新用：列表在后台被事件刷新后，
    /// 概览卡也要跟上，而不必重新起一个 <c>wslc system info</c> 子进程。
    /// </summary>
    public void UpdateDashboardSummary()
    {
        DashboardRunningText = Containers.Count(c => c.IsRunning).ToString(CultureInfo.InvariantCulture);
        DashboardContainerTotalText = Containers.Count.ToString(CultureInfo.InvariantCulture);
        DashboardImageCountText = Images.Count.ToString(CultureInfo.InvariantCulture);
        DashboardNetworkCountText = Networks.Count.ToString(CultureInfo.InvariantCulture);
        DashboardVolumeCountText = Volumes.Count.ToString(CultureInfo.InvariantCulture);

        var cpuTotal = 0d;
        var cpuKnown = false;
        foreach (var s in Stats)
        {
            if (!TryParsePercent(s.Cpu, out var pct)) continue;
            cpuTotal += pct;
            cpuKnown = true;
        }
        // 全都解析不出来时显示破折号而不是 0% —— 0% 会被读成「确实没跑东西」。
        DashboardCpuTotalText = cpuKnown ? $"{cpuTotal:0.0}%" : "—";
        HasDashboardStats = Stats.Count > 0;
    }

    /// <summary>
    /// 解析 <c>12.30%</c> 这类展示字符串。空串、<c>N/A</c>、<c>--</c> 一律返回 false，
    /// 让调用方跳过而不是按 0 计入总和。
    /// </summary>
    private static bool TryParsePercent(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.EndsWith('%')) s = s[..^1];
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// 概览页刷新：引擎信息与资源快照是两条独立子进程调用，各自 try 包住 ——
    /// 引擎没起来时资源快照仍能部分成功，反之亦然。
    /// </summary>
    [RelayCommand]
    private async Task RefreshDashboardAsync()
    {
        if (_disposed) return;
        var generation = ++_dashboardGeneration;
        var ct = _lifetimeCts.Token;
        UpdateDashboardSummary();

        // ---- 引擎健康（wslc system info）----
        try
        {
            var info = await _client.GetSystemInfoAsync(ct);
            if (_disposed || ct.IsCancellationRequested || generation != _dashboardGeneration) return;
            EngineWslVersion = string.IsNullOrWhiteSpace(info.WslVersion) ? "—" : info.WslVersion;
            EngineKernelVersion = string.IsNullOrWhiteSpace(info.KernelVersion) ? "—" : info.KernelVersion;
            EngineSessionText = info.SessionCount is > 0
                ? $"{info.SessionCount} 个活动会话"
                : "无活动会话";
            // 版本号是引擎活着的唯一可靠证据：HasAnyInfo 为假说明 system info 什么都没解析到。
            EngineHealthy = info.HasAnyInfo;
            EngineStatusText = EngineHealthy ? "引擎运行中" : "引擎无响应";
        }
        catch (System.Exception ex)
        {
            if (_disposed || ct.IsCancellationRequested || generation != _dashboardGeneration) return;
            EngineHealthy = false;
            EngineStatusText = "引擎不可用";
            EngineWslVersion = "—";
            EngineKernelVersion = "—";
            EngineSessionText = "—";
            // 概览页只把原因写进状态栏，不弹 InfoBar —— 进页就弹错误条过于打扰。
            Status = $"读取引擎信息失败：{ex.Message}";
        }

        // ---- 资源快照（wslc stats -a）----
        try
        {
            await RefreshStatsCoreAsync(ct);
        }
        catch (System.Exception)
        {
            // 没有运行中容器时 stats 可能报错，这属于正常空态，静默处理。
            if (!_disposed && !ct.IsCancellationRequested && generation == _dashboardGeneration)
                UpdateDashboardSummary();
        }
    }

    public Task RefreshNetworksAsync() => RefreshNetworksAsync(CancellationToken.None);
    public async Task RefreshNetworksAsync(CancellationToken ct)
    {
        var n = await _client.ListNetworksAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (_disposed) throw new OperationCanceledException();
        Networks = new ObservableCollection<NetworkInfo>(n);
        UpdateDashboardSummary();
    }

    public Task RefreshImagesAsync() => RefreshImagesAsync(CancellationToken.None);
    public async Task RefreshImagesAsync(CancellationToken ct)
    {
        ImageListResult result;
        if (_client is IImageSourceAwareClient aware)
            result = await aware.ListImagesDetailedAsync(ct);
        else
            result = new ImageListResult { Images = await _client.ListImagesAsync(ct) };
        ct.ThrowIfCancellationRequested();
        if (_disposed) throw new OperationCanceledException();
        Images = new ObservableCollection<ImageInfo>(result.Images);
        ImagesSourceWarning = string.Join("\n", result.Warnings.Select(w => w.Message));
        HasImagesSourceWarning = result.Warnings.Count > 0;
        Maintenance.Recompute();
        UpdateDashboardSummary();
    }

    // ---------------- 创建容器窗口的全局互斥/完成定位 ----------------

    /// <summary>创建窗口提交前占用与主刷新/其它页相同的全局操作锁。</summary>
    public bool TryBeginCreateOperation(out CancellationToken ct) => TryBeginOp(out ct);

    /// <summary>请求取消创建进程；是否已创建仍需窗口等待后端复验结果。</summary>
    public void CancelCreateOperation() => _opCts?.Cancel();

    /// <summary>释放创建窗口持有的全局操作锁。</summary>
    public void EndCreateOperation() => EndOp();

    /// <summary>
    /// 创建/运行返回后刷新受影响资源并按可信 ID 定位新容器。刷新失败只写入
    /// Warnings，不会把已创建的结果改判为失败；不会重新提交创建请求。
    /// </summary>
    public async Task<ContainerCreationRefreshReport> RefreshAfterContainerCreationAsync(
        string? containerId, bool expectContainer = true, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var id = WslcCli.NormalizeContainerId(containerId);
        if (!string.IsNullOrWhiteSpace(id))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    await RefreshContainersAsync(ct);
                    if (WslcCli.FindTrustedContainer(Containers, id) is not null) break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (attempt == 2) warnings.Add($"容器列表刷新失败：{ex.Message}");
                }
                if (attempt < 2)
                    await Task.Delay(150 * (attempt + 1), ct);
            }
        }
        else
        {
            try { await RefreshContainersAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { warnings.Add($"容器列表刷新失败：{ex.Message}"); }
        }

        try { await RefreshImagesAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { warnings.Add($"镜像列表刷新失败：{ex.Message}"); }
        try { await RefreshNetworksAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { warnings.Add($"网络列表刷新失败：{ex.Message}"); }
        try { await RefreshVolumesAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { warnings.Add($"卷列表刷新失败：{ex.Message}"); }
        try { await RefreshStatsCoreAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { warnings.Add($"统计快照刷新失败：{ex.Message}"); }
        Maintenance.Recompute();
        Ports.Rebuild();
        UpdateDashboardSummary();

        if (string.IsNullOrWhiteSpace(id))
        {
            if (expectContainer && !warnings.Any(w => w.StartsWith("容器列表刷新失败", StringComparison.Ordinal)))
                warnings.Add("创建结果未提供可信容器 ID，未自动定位；请手动刷新列表核实。");
            return new ContainerCreationRefreshReport(false, null, warnings);
        }
        var target = WslcCli.FindTrustedContainer(Containers, id);
        if (target is null)
        {
            if (!warnings.Any(w => w.StartsWith("容器列表刷新失败", StringComparison.Ordinal)))
                warnings.Add("容器列表中暂未找到新容器，请手动刷新核实（不要重复提交创建）。");
            return new ContainerCreationRefreshReport(false, null, warnings);
        }
        var located = LocateContainer(target);
        if (!located)
            warnings.Add("已刷新资源，但自动定位容器失败；请在容器页手动选择。");
        return new ContainerCreationRefreshReport(located, target.Name, warnings);
    }

    private bool LocateContainer(ContainerInfo target)
    {
        if (!Containers.Any(c => ReferenceEquals(c, target))) return false;
        if (IsSelectMode)
        {
            IsSelectMode = false;
            SetBulkSelection(Array.Empty<string>());
        }
        SearchText = "";
        Navigate("Containers");
        IsDetailFullPage = false;
        IsDetailOpen = true;
        ApplyFilter();
        if (!FilteredContainers.Any(c => ReferenceEquals(c, target))) return false;
        SelectedContainer = target;
        if (!ReferenceEquals(SelectedContainer, target) ||
            !Containers.Any(c => ReferenceEquals(c, target))) return false;
        ContainerRevealRequested?.Invoke(this, target);
        return true;
    }

    public Task RefreshVolumesAsync() => RefreshVolumesAsync(CancellationToken.None);
    public async Task RefreshVolumesAsync(CancellationToken ct)
    {
        var v = await _client.ListVolumesAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (_disposed) throw new OperationCanceledException();
        Volumes = new ObservableCollection<VolumeInfo>(v);
        Maintenance.Recompute();
        UpdateDashboardSummary();
    }

    // ---------------- 批量操作（Select 模式）----------------

    /// <summary>进入/退出 Select 模式。退出时清空选择，避免下次进入残留上次的勾选。</summary>
    [RelayCommand]
    private void ToggleSelectMode()
    {
        IsSelectMode = !IsSelectMode;
        if (!IsSelectMode) SetBulkSelection(Array.Empty<string>());
    }

    /// <summary>
    /// 把外部（ListView 多选）给定的选中名同步成批量操作的选中集合。
    /// 唯一入口 —— 勾选框、全选、批量动作后的重算都走这里，
    /// 避免 SelectedNames 与 UI 选中状态各持一份、互相打脸。
    /// </summary>
    public void SetBulkSelection(IEnumerable<string> names)
    {
        SelectedNames = new HashSet<string>(names, StringComparer.Ordinal);
        UpdateBulkStates();
    }

    [RelayCommand]
    private void SelectAllVisible()
    {
        SetBulkSelection(FilteredContainers.Select(c => c.Name));
    }

    [RelayCommand]
    private void ClearSelection()
    {
        SetBulkSelection(Array.Empty<string>());
    }

    /// <summary>
    /// 批量动作的公共骨架：逐个跑单容器动作，**单个失败不中断其余**，
    /// 最后汇总成功/失败计数。全部失败时才弹错误条（部分成功也给，
    /// 但文案区分，避免用户以为全成了）。
    /// </summary>
    private async Task RunBulkAsync(
        string label,
        string confirmTitle,
        Func<ContainerInfo, bool> applicable,
        Func<string, CancellationToken, Task> op)
    {
        var picked = Containers.Where(c => SelectedNames.Contains(c.Name)).ToList();
        var targets = picked.Where(c => applicable(c) && HasSafeContainerIdentity(c, c.Id))
            .Select(c => (Item: c, Name: c.Name, Id: c.Id)).ToList();
        var skipped = picked.Count - targets.Count;
        if (targets.Count == 0 || !TryBeginOp(out var ct)) return;
        var ok = 0;
        var failed = new List<string>();
        var cancelled = false;
        var processed = 0;
        var mutationStarted = false;
        Exception? refreshError = null;
        try
        {
            if (_dialogs is not null && !await _dialogs.ConfirmAsync(confirmTitle,
                $"将{label} {targets.Count} 个容器，跳过 {skipped} 个不适用项。" +
                (label == "删除" ? "此操作不可撤销。" : "") + "确定继续？")) return;
            foreach (var target in targets)
            {
                if (ct.IsCancellationRequested) { cancelled = true; break; }
                if (target.Item.Name != target.Name || !applicable(target.Item) ||
                    !HasSafeContainerIdentity(target.Item, target.Id))
                { skipped++; processed++; continue; }
                try
                {
                    mutationStarted = true;
                    await op(target.Id, ct);
                    ok++;
                    processed++;
                }
                catch (System.OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (System.Exception ex)
                {
                    // 逐项容错：一个容器失败（如已被删）不该让整批停下来。
                    failed.Add($"{target.Name}：{ex.Message}");
                    processed++;
                }
            }

            if (mutationStarted && !_disposed)
            {
                try { await RefreshAfterContainerChangeAsync(CancellationToken.None); }
                catch (Exception ex) { refreshError = ex; }
            }
            if (_disposed) return;
            Status = $"{label}：成功 {ok}，失败 {failed.Count}，跳过 {skipped}" +
                (cancelled ? $"，取消或未处理 {targets.Count - processed}" : "") +
                (refreshError is not null ? "，刷新失败" : "");
            IsInfoBarOpen = false;
            if (failed.Count > 0 || refreshError is not null)
            {
                InfoMessage = Status;
                if (failed.Count > 0) InfoMessage += $"\n{label}失败：\n" + string.Join("\n", failed.Take(5));
                if (failed.Count > 5) InfoMessage += $"\n…另有 {failed.Count - 5} 个";
                if (refreshError is not null) InfoMessage += $"\n刷新失败：{refreshError.Message}。请手动刷新。";
                InfoSeverity = InfoBarSeverity.Warning;
                IsInfoBarOpen = true;
            }
        }
        catch (System.Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            EndOp();
        }
    }

    [RelayCommand]
    private Task BulkStartAsync() => RunBulkAsync(
        "启动",
        "批量启动",
        c => c.IsStopped,
        (name, ct) => _client.StartAsync(name, ct));

    [RelayCommand]
    private Task BulkStopAsync() => RunBulkAsync(
        "停止",
        "批量停止",
        c => c.IsRunning,
        (name, ct) => _client.StopAsync(name, ct));

    [RelayCommand]
    private Task BulkDeleteAsync() => RunBulkAsync(
        "删除",
        "批量删除",
        _ => true,
        (name, ct) => _client.DeleteContainerAsync(name, ct));

    /// <summary>
    /// 勾选变化后重算按钮可用性。启动要求「选中里至少有一个已停止的」，
    /// 停止要求「至少有一个运行中」—— 没符合条件的项就禁用，避免点了必然报错。
    /// </summary>
    private void UpdateBulkStates()
    {
        var picked = Containers.Where(c => SelectedNames.Contains(c.Name)).ToList();
        HasSelectionForBulk = picked.Count > 0;
        CanBulkStart = !IsBusy && picked.Any(c => c.IsStopped && HasSafeContainerIdentity(c, c.Id));
        CanBulkStop = !IsBusy && picked.Any(c => c.IsRunning && HasSafeContainerIdentity(c, c.Id));
        CanBulkDelete = !IsBusy && picked.Any(c => HasSafeContainerIdentity(c, c.Id));
    }

    /// <summary>
    /// 端点动作的外部回调。转发给 <see cref="Ports"/> —— 子 VM 不直接引用 WinRT 的
    /// Clipboard / Launcher，那会让它无法单测，也把平台依赖拉进纯逻辑层。
    /// 由 MainWindow 注入（保持原有的注入点不变）。
    /// </summary>
    public Action<string>? CopyText
    {
        get => Ports.CopyText;
        set => Ports.CopyText = value;
    }

    public Action<string>? OpenUrl
    {
        get => Ports.OpenUrl;
        set => Ports.OpenUrl = value;
    }

    /// <summary>容器单表刷新（prune 后用，不必拉全套）。</summary>
    public Task RefreshContainersAsync() => RefreshContainersAsync(CancellationToken.None);
    public async Task RefreshContainersAsync(CancellationToken ct)
    {
        var c = await _client.ListContainersAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (_disposed) throw new OperationCanceledException();
        UpdateContainersInPlace(c);
        RebuildContainerView();
        Ports.Rebuild();
        UpdateBulkStates();
        Maintenance.Recompute();
        UpdateDashboardSummary();
    }


    /// <summary>
    /// 关掉两条后台资源。<b>由 DI 容器调用</b>：MainWindow.Closed → App.Services.Dispose()
    /// → 容器释放它创建的 MainViewModel 单例（这就是它实现 IDisposable 的全部理由）。
    ///
    /// <para>
    /// 不能省：事件流是**永不自行退出**的长驻 <c>wslc events</c> 子进程，主窗口关了它
    /// 还活着并占着管道；采样计时器每 3 秒起一个 <c>wslc stats</c>。二者都不该活过窗口。
    /// </para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _statsRequestGeneration++;
        _dashboardGeneration++;
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        // 采样计时器与历史桶都在采样子 VM 里，Stop 即停表（计时器不实现 IDisposable，
        // 随所属 DispatcherQueue 一起回收）。
        Sampling.Stop();
        // 无条件调用：意外退出路径只把 IsEventStreamRunning 置 false、并未解绑，
        // 这里要连订阅一起收掉（Stop 本身幂等）。
        Activity.Stop();

        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = null;
        _inspectGeneration++;
        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        _inspectCts = null;
        CancelLogs();
        _selectedContainerRemoved = false;
        LogsPanel.Dispose();
        DiagnosticsPanel.Dispose();
    }
}
