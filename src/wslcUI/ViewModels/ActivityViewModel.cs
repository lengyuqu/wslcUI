using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using wslcUI.Models;
using wslcUI.Services;

namespace wslcUI.ViewModels;

/// <summary>
/// 活动页（<c>wslc events</c> 实时流）的页面级 ViewModel。
///
/// <para>
/// 第一个从 <see cref="MainViewModel"/> 拆出来的子 VM —— 它只依赖
/// <see cref="EventStreamService"/> 与一个 UI 调度队列，状态自洽，
/// 不需要知道容器 / 镜像 / 卷的任何事。
/// </para>
///
/// <para>
/// ⚠️ 事件流是**永不结束**的长驻进程（实测：带 --since 也不自行退出，
/// 退出码 124 = 被 timeout 杀），所以：① 绝不 ReadToEndAsync；
/// ② 离开本页必须 <see cref="Stop"/>，否则会留下一个常驻 wslc 进程。
/// 详见 <see cref="EventStreamService"/> 类注释。
/// </para>
///
/// <para>
/// 与 <see cref="MainViewModel"/> 的耦合只剩「弹提示」「写状态栏」「报错」三件事，
/// 全部走事件上抛，由外壳决定怎么呈现 —— 子 VM 不碰 InfoBar 的具体状态。
/// </para>
/// </summary>
public sealed partial class ActivityViewModel : ObservableObject
{
    /// <summary>请求弹 InfoBar（消息 + 严重度）。</summary>
    public event EventHandler<(string Message, InfoBarSeverity Severity)>? NotifyRequested;

    /// <summary>请求写状态栏文本。</summary>
    public event EventHandler<string>? StatusRequested;

    /// <summary>请求按统一规则报错（异常格式化到 InfoBar）。</summary>
    public event EventHandler<Exception>? ErrorRaised;

    /// <summary>
    /// 引擎事件的「脉冲」：只要 wslc 推送了任何一条事件就触发一次（与过滤 /
    /// 暂停状态无关）。外壳据此做**去抖自动刷新** —— 容器启停、镜像增删不用等
    /// 用户手动点「刷新」就能反映到列表里（经验来自 wslstack 的 events→forceLists）。
    /// 回调可能来自后台线程，订阅方自行负责 marshal。
    /// </summary>
    public event EventHandler? EngineEventSeen;

    /// <summary>全部事件的主列表（环形上限内，最新在前）。过滤只影响 <see cref="VisibleEvents"/>。</summary>
    [ObservableProperty] public partial ObservableCollection<ContainerEvent> Events { get; set; } = new();

    /// <summary>过滤后的可见列表（ListView 绑定目标）。过滤词为空时与 <see cref="Events"/> 内容一致。</summary>
    public ObservableCollection<ContainerEvent> VisibleEvents { get; } = new();

    /// <summary>事件过滤词：命中 Summary / 类别动作 / 名称 / ID / 镜像 / 明细任一即显示。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivitySummary))]
    [NotifyPropertyChangedFor(nameof(HasVisibleEvents))]
    [NotifyPropertyChangedFor(nameof(IsFilterEmptyState))]
    public partial string FilterText { get; set; } = "";

    /// <summary>
    /// 暂停**显示**（不暂停流）：暂停期间到达的事件直接丢弃（环形缓冲也不再增长），
    /// 恢复后从新事件继续。与「停止监听」的区别是 wslc 子进程保持存活、不重复付
    /// 启动成本 —— 语义对齐 wslstack 事件面板的暂停/继续。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivitySummary))]
    public partial bool IsPaused { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivitySummary))]
    [NotifyPropertyChangedFor(nameof(EventStreamButtonText))]
    public partial bool IsEventStreamRunning { get; set; }

    [ObservableProperty] public partial bool HasEvents { get; set; }

    /// <summary>可见列表是否为空（空态 / 过滤空态的判定用）。</summary>
    public bool HasVisibleEvents => VisibleEvents.Count > 0;

    /// <summary>主列表有事件但过滤后一条不剩 → 显示「没有匹配」而不是「还没有事件」。</summary>
    public bool IsFilterEmptyState => HasEvents && !HasVisibleEvents;

    /// <summary>事件总数（受环形上限约束，故为「最近 N 条」）。</summary>
    public string EventCountText => Events.Count.ToString(CultureInfo.InvariantCulture);

    /// <summary>工具条上的状态摘要；过滤生效时附匹配数，暂停时如实标注。</summary>
    public string ActivitySummary
    {
        get
        {
            var state = IsEventStreamRunning
                ? (IsPaused ? "已暂停（事件流继续）" : "监听中")
                : (Events.Count > 0 ? "已停止" : "未开始监听");
            var text = Events.Count > 0 ? $"{state} · 共 {Events.Count} 条" : state;
            if (!string.IsNullOrWhiteSpace(FilterText) && Events.Count > 0)
                text += $" · 匹配 {VisibleEvents.Count} 条";
            return text;
        }
    }

    /// <summary>开始/停止按钮的文案（随运行状态切换）。</summary>
    public string EventStreamButtonText => IsEventStreamRunning ? "停止监听" : "开始监听";

    // 事件列表的环形上限：长驻监听下无界增长会吃爆内存。
    private const int MaxEvents = 500;

    private readonly EventStreamService _eventStream = new();

    /// <summary>
    /// UI 线程的调度队列，在 <see cref="Start"/> 时捕获。
    /// 事件回调来自 wslc 子进程的读取线程，那里 <c>GetForCurrentThread()</c> 返回
    /// null —— 必须提前存住 UI 队列才能把事件 marshal 回去。
    /// </summary>
    private Microsoft.UI.Dispatching.DispatcherQueue? _uiQueue;

    /// <summary>开始/停止事件流。进活动页自动开始，离开自动停止。</summary>
    [RelayCommand]
    private void ToggleEventStream()
    {
        if (_eventStream.IsRunning) Stop();
        else Start();
    }

    /// <summary>启动事件流（幂等）。由外壳在进入活动页时调用。</summary>
    public void Start(string? since = null)
    {
        if (_eventStream.IsRunning) return;

        // 事件回调在后台线程，必须先抓住 UI 队列（见 _uiQueue 注释）。
        _uiQueue ??= Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (_uiQueue is null)
        {
            NotifyRequested?.Invoke(this,
                ("当前环境没有 UI 调度队列，无法监听事件。", InfoBarSeverity.Warning));
            return;
        }

        // 先解绑再绑定：意外退出路径（OnExited）只把 IsEventStreamRunning 置 false、
        // 并不解绑，这里若直接 += 就给同一个事件挂了第二个处理器 ——
        // 活动流每行重复出现，而且每重启一次再多泄漏一个订阅。
        _eventStream.EventReceived -= OnEventReceived;
        _eventStream.ErrorReceived -= OnStreamError;
        _eventStream.Exited -= OnExited;
        _eventStream.EventReceived += OnEventReceived;
        _eventStream.ErrorReceived += OnStreamError;
        _eventStream.Exited += OnExited;
        try
        {
            _eventStream.Start(since);
            // 以子进程的真实状态为准：Start 可能因已取消的令牌提前返回。
            IsEventStreamRunning = _eventStream.IsRunning;
            if (!IsEventStreamRunning) return;
            StatusRequested?.Invoke(this, "正在监听容器事件…");
        }
        catch (Exception ex)
        {
            Stop();
            ErrorRaised?.Invoke(this, ex);
        }
    }

    /// <summary>停止事件流并解绑（幂等，重复调用安全）。</summary>
    public void Stop()
    {
        _eventStream.EventReceived -= OnEventReceived;
        _eventStream.ErrorReceived -= OnStreamError;
        _eventStream.Exited -= OnExited;
        _eventStream.Stop();
        IsEventStreamRunning = false;
        OnPropertyChanged(nameof(ActivitySummary));
    }

    /// <summary>
    /// 事件回调来自后台线程（wslc 进程的 stdout 读取线程），
    /// 必须切回 UI 线程才能动 ObservableCollection。
    /// </summary>
    private void OnEventReceived(object? sender, ContainerEvent e)
    {
        // 脉冲先于一切状态检查发出：暂停 / 过滤都不应掩盖「引擎发生了事」这一事实，
        // 外壳的自动刷新依赖它。
        EngineEventSeen?.Invoke(this, EventArgs.Empty);

        var q = _uiQueue;
        if (q is null) return;
        if (q.HasThreadAccess) AppendEvent(e);
        else q.TryEnqueue(() => AppendEvent(e));
    }

    private void AppendEvent(ContainerEvent e)
    {
        if (IsPaused) return; // 暂停显示：直接丢弃，环形缓冲也不增长

        // 最新的排在最上面，与「刚发生的事最该被看到」一致。
        Events.Insert(0, e);
        while (Events.Count > MaxEvents) Events.RemoveAt(Events.Count - 1);
        HasEvents = Events.Count > 0;
        if (MatchesFilter(e))
        {
            VisibleEvents.Insert(0, e);
            while (VisibleEvents.Count > MaxEvents) VisibleEvents.RemoveAt(VisibleEvents.Count - 1);
        }
        OnPropertyChanged(nameof(EventCountText));
        OnPropertyChanged(nameof(ActivitySummary));
        OnPropertyChanged(nameof(HasVisibleEvents));
        OnPropertyChanged(nameof(IsFilterEmptyState));
    }

    /// <summary>事件是否命中过滤词（空词全过）。对 Summary / 类别动作 / 名称 / ID / 镜像 / 明细做大小写无关包含匹配。</summary>
    private bool MatchesFilter(ContainerEvent e)
    {
        var q = (FilterText ?? "").Trim();
        if (q.Length == 0) return true;
        return e.Summary.Contains(q, StringComparison.OrdinalIgnoreCase)
               || e.CategoryAction.Contains(q, StringComparison.OrdinalIgnoreCase)
               || e.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
               || e.ObjectId.Contains(q, StringComparison.OrdinalIgnoreCase)
               || e.Image.Contains(q, StringComparison.OrdinalIgnoreCase)
               || e.Details.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    partial void OnFilterTextChanged(string value) => RebuildVisibleEvents();

    /// <summary>按当前过滤词整体重建可见列表（过滤词变化 / 清空后调用）。</summary>
    private void RebuildVisibleEvents()
    {
        VisibleEvents.Clear();
        foreach (var e in Events)
        {
            if (MatchesFilter(e)) VisibleEvents.Add(e);
            while (VisibleEvents.Count > MaxEvents) VisibleEvents.RemoveAt(VisibleEvents.Count - 1);
        }
        OnPropertyChanged(nameof(HasVisibleEvents));
        OnPropertyChanged(nameof(IsFilterEmptyState));
        OnPropertyChanged(nameof(ActivitySummary));
    }

    private void OnStreamError(object? sender, string message)
    {
        var q = _uiQueue;
        if (q is null) return;
        void Show() => NotifyRequested?.Invoke(this,
            ($"事件流出错：{message}", InfoBarSeverity.Warning));
        if (q.HasThreadAccess) Show(); else q.TryEnqueue(Show);
    }

    private void OnExited(object? sender, int exitCode)
    {
        var q = _uiQueue;
        if (q is null) return;
        void Show()
        {
            IsEventStreamRunning = false;
            NotifyRequested?.Invoke(this,
                ($"事件流已退出（exit {exitCode}）。可点「开始监听」重新开始。",
                 InfoBarSeverity.Informational));
        }
        if (q.HasThreadAccess) Show(); else q.TryEnqueue(Show);
    }

    [RelayCommand]
    private void ClearEvents()
    {
        Events.Clear();
        VisibleEvents.Clear();
        HasEvents = false;
        OnPropertyChanged(nameof(EventCountText));
        OnPropertyChanged(nameof(ActivitySummary));
        OnPropertyChanged(nameof(HasVisibleEvents));
        OnPropertyChanged(nameof(IsFilterEmptyState));
    }
}
