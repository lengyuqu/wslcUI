using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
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
/// ② 窗口关闭时必须 <see cref="Stop"/>，否则会留下一个常驻 wslc 进程。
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
    public event EventHandler<ContainerEvent>? EngineEventSeen;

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
            var state = IsEventStreamRunning && IsPaused ? "已暂停（事件流继续）" : _streamStateText;
            var text = Events.Count > 0 ? $"{state} · 共 {Events.Count} 条" : state;
            if (!string.IsNullOrWhiteSpace(FilterText) && Events.Count > 0)
                text += $" · 匹配 {VisibleEvents.Count} 条";
            return text;
        }
    }

    /// <summary>开始/停止按钮的文案（随运行状态切换）。</summary>
    public string EventStreamButtonText => _retry?.IsRequested == true ? "停止监听" : "开始监听";

    // 事件列表的环形上限：长驻监听下无界增长会吃爆内存。
    private const int MaxEvents = 500;

    private readonly EventStreamService _eventStream = new();

    /// <summary>
    /// UI 线程的调度队列，在 <see cref="Start"/> 时捕获。
    /// 事件回调来自 wslc 子进程的读取线程，那里 <c>GetForCurrentThread()</c> 返回
    /// null —— 必须提前存住 UI 队列才能把事件 marshal 回去。
    /// </summary>
    private Microsoft.UI.Dispatching.DispatcherQueue? _uiQueue;
    private int _generation;
    private EventStreamRetryCoordinator? _retry;
    private CancellationTokenSource? _attemptCancellation;
    private string? _since;
    private Exception? _lastStartError;
    private string _streamStateText = "未开始监听";
    private EventHandler<ContainerEvent>? _onEvent;
    private EventHandler<string>? _onError;
    private EventHandler<int>? _onExit;

    /// <summary>用户可显式开始/停止全局事件流；切换页面不改变此选择。</summary>
    [RelayCommand]
    private void ToggleEventStream()
    {
        if (_retry?.IsRequested == true) Stop();
        else Start();
    }

    /// <summary>启动事件流（幂等）。由外壳在窗口首次激活时调用。</summary>
    public void Start(string? since = null)
    {
        if (_retry?.IsRequested == true) return;

        // 事件回调在后台线程，必须先抓住 UI 队列（见 _uiQueue 注释）。
        _uiQueue ??= Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (_uiQueue is null)
        {
            NotifyRequested?.Invoke(this,
                ("当前环境没有 UI 调度队列，无法监听事件。", InfoBarSeverity.Warning));
            return;
        }

        _since = since;
        _lastStartError = null;
        _retry ??= new EventStreamRetryCoordinator(StartAttempt, StopAttempt,
            (delay, callback) => new RetryTimer(_uiQueue!, delay, callback), OnRetryStatus);
        _retry.Start();
    }

    /// <summary>停止事件流并解绑（幂等，重复调用安全）。</summary>
    public void Stop()
    {
        if (_retry is not null) _retry.Stop();
        else StopAttempt();
    }

    private async void StartAttempt(long attempt)
    {
        Unsubscribe();
        _attemptCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _attemptCancellation = cancellation;
        var generation = Interlocked.Increment(ref _generation);
        // 每轮捕获自己的代号：旧进程排进 UI 队列的回调不能污染新一轮。
        _onEvent = (_, ev) => OnEventReceived(generation, ev);
        _onError = (_, message) => OnStreamError(generation, message);
        _onExit = (_, code) => OnExited(generation, attempt, code);
        _eventStream.EventReceived += _onEvent;
        _eventStream.ErrorReceived += _onError;
        _eventStream.Exited += _onExit;
        try
        {
            await _eventStream.StartAsync(_since, cancellation.Token);
            if (!cancellation.IsCancellationRequested) _retry?.Started(attempt);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (generation != Volatile.Read(ref _generation)) return;
            _lastStartError = ex;
            _retry?.Failed(attempt, $"启动失败：{ex.Message}");
        }
    }

    private void StopAttempt()
    {
        Interlocked.Increment(ref _generation);
        Unsubscribe();
        var cancellation = _attemptCancellation;
        _attemptCancellation = null;
        cancellation?.Cancel();
        cancellation?.Dispose();
        _eventStream.Stop();
    }

    private void OnRetryStatus(EventStreamRetryStatus status)
    {
        _streamStateText = status.State switch
        {
            EventStreamRetryState.Starting => status.Retry == 0 ? "正在启动监听" : $"正在重试监听（{status.Retry}/{status.MaxRetries}）",
            EventStreamRetryState.Listening => "监听中",
            EventStreamRetryState.Waiting => $"监听中断，等待重试（{status.Retry}/{status.MaxRetries}）",
            EventStreamRetryState.Exhausted => "监听中断，自动重试已结束",
            _ => "已停止",
        };
        IsEventStreamRunning = status.State == EventStreamRetryState.Listening;
        if (_retry?.IsCurrentStatus(status) != true) return;
        OnPropertyChanged(nameof(ActivitySummary));
        if (_retry?.IsCurrentStatus(status) != true) return;
        OnPropertyChanged(nameof(EventStreamButtonText));
        if (_retry?.IsCurrentStatus(status) != true) return;

        if (status.State == EventStreamRetryState.Waiting)
            NotifyRequested?.Invoke(this, ($"事件流{status.Reason}；即将第 {status.Retry}/{status.MaxRetries} 次重试。中断期间数据可能滞后。", InfoBarSeverity.Warning));
        else if (status.State == EventStreamRetryState.Exhausted)
        {
            if (_lastStartError is { } ex) ErrorRaised?.Invoke(this, ex);
            if (_retry?.IsCurrentStatus(status) == true)
                NotifyRequested?.Invoke(this, ($"事件流{status.Reason}；自动重试已结束（上限 {status.MaxRetries} 次），可手动开始监听。请刷新列表。", InfoBarSeverity.Warning));
        }
        else if (status.State == EventStreamRetryState.Listening)
            StatusRequested?.Invoke(this, status.Retry > 0 ? "事件监听已恢复；中断期间可能漏事件，建议刷新列表。" : "正在监听容器事件…");
    }

    private sealed class RetryTimer : IDisposable
    {
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
        private Action? _callback;

        public RetryTimer(Microsoft.UI.Dispatching.DispatcherQueue queue, TimeSpan delay, Action callback)
        {
            _callback = callback;
            _timer = queue.CreateTimer();
            _timer.Interval = delay;
            _timer.IsRepeating = false;
            _timer.Tick += Tick;
            try { _timer.Start(); }
            catch
            {
                _timer.Tick -= Tick;
                _callback = null;
                throw;
            }
        }

        private void Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            var callback = _callback;
            Dispose();
            callback?.Invoke();
        }

        public void Dispose()
        {
            _callback = null;
            _timer.Stop();
            _timer.Tick -= Tick;
        }
    }

    private void Unsubscribe()
    {
        if (_onEvent is not null) _eventStream.EventReceived -= _onEvent;
        if (_onError is not null) _eventStream.ErrorReceived -= _onError;
        if (_onExit is not null) _eventStream.Exited -= _onExit;
        _onEvent = null;
        _onError = null;
        _onExit = null;
    }

    /// <summary>
    /// 事件回调来自后台线程（wslc 进程的 stdout 读取线程），
    /// 必须切回 UI 线程才能动 ObservableCollection。
    /// </summary>
    private void OnEventReceived(int generation, ContainerEvent e)
    {
        if (generation != Volatile.Read(ref _generation)) return;
        // 脉冲先于一切状态检查发出：暂停 / 过滤都不应掩盖「引擎发生了事」这一事实，
        // 外壳的自动刷新依赖它。
        EngineEventSeen?.Invoke(this, e);

        var q = _uiQueue;
        if (q is null) return;
        void Append() { if (generation == Volatile.Read(ref _generation)) AppendEvent(e); }
        if (q.HasThreadAccess) Append(); else q.TryEnqueue(Append);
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

    private void OnStreamError(int generation, string message)
    {
        var q = _uiQueue;
        if (q is null) return;
        void Show()
        {
            if (generation != Volatile.Read(ref _generation)) return;
            NotifyRequested?.Invoke(this, ($"事件流出错：{message}", InfoBarSeverity.Warning));
        }
        if (q.HasThreadAccess) Show(); else q.TryEnqueue(Show);
    }

    private void OnExited(int generation, long attempt, int exitCode)
    {
        var q = _uiQueue;
        if (q is null) return;
        void Show()
        {
            if (generation != Volatile.Read(ref _generation)) return;
            _lastStartError = null;
            _retry?.Failed(attempt, $"已退出（exit {exitCode}）");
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
