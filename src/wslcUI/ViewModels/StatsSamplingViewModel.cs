using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using wslcUI.Models;
using wslcUI.Services;

namespace wslcUI.ViewModels;

/// <summary>
/// 统计页的实时采样与 sparkline 绘制。
///
/// <para>
/// <c>wslc stats</c> 是**一次性快照、不流式**，所以「实时曲线」只能定时轮询自己攒历史。
/// 历史按容器名分桶并记录身份，每桶最多 <see cref="MaxSamples"/> 个点（环形丢弃最旧的）。
/// </para>
///
/// <para>
/// 从 <see cref="MainViewModel"/> 拆出来的第五个子 VM：依赖
/// <c>GetStatsSnapshotAsync</c>、UI 调度队列及当前未过滤容器列表回调。
/// 历史桶、计时器和曲线点集自我闭环；壳通过事件接收状态和错误，
/// 并通过 <c>SetTarget</c> 指定当前详情的名称和身份。
/// </para>
/// </summary>
public sealed partial class StatsSamplingViewModel : ObservableObject
{
    private readonly IWslcClient _client;
    private readonly Func<IReadOnlyCollection<ContainerInfo>>? _currentContainers;

    /// <summary>请求写状态栏文本。</summary>
    public event EventHandler<string>? StatusRequested;

    /// <summary>请求弹提示条（如「没有 UI 调度队列」这种环境限制，属提示而非报错）。</summary>
    public event EventHandler<(string Message, Microsoft.UI.Xaml.Controls.InfoBarSeverity Severity)>? NotifyRequested;

    /// <summary>请求按统一规则报错。</summary>
    public event EventHandler<Exception>? ErrorRaised;

    [ObservableProperty] public partial bool IsSampling { get; set; }
    [ObservableProperty] public partial string SparkTargetName { get; set; } = "";
    [ObservableProperty] public partial string SparkSummary { get; set; } = "";
    // VM 仅发布纯坐标；视图的 x:Bind 将其转换为 PointCollection。
    // 附着视图时，调用方须在 UI 线程更新属性：x:Bind 不负责跨线程派发。
    [ObservableProperty] public partial SparklineData CpuSparkPoints { get; set; } = SparklineData.Empty();
    [ObservableProperty] public partial SparklineData MemSparkPoints { get; set; } = SparklineData.Empty();

    private const int MaxSamples = 60;

    /// <summary>
    /// 曲线绘制区尺寸。必须与 XAML 里 <c>Polyline</c> 所在 Border 的内宽一致
    /// （详情面板 340 − StackPanel Padding 16×2 − Border 描边 ≈ 308，留 12px 余量）。
    /// Border 高 44、曲线画 36 留上下各 4 的内边距。
    /// </summary>
    private const double SparkWidth = 296;
    private const double SparkHeight = 36;

    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(3);

    private readonly Dictionary<string, List<double>> _cpuHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<double>> _memHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _historyIds = new(StringComparer.Ordinal);
    private DispatcherQueueTimer? _sampler;
    private bool _samplingStarted; // 首帧立即出点，不留 3 秒空白
    private bool _sampleInFlight;  // 采样慢于 3 秒时不叠起第二个 wslc 进程
    private CancellationTokenSource? _samplingCts;
    private CancellationTokenSource? _inFlightCts;
    private TaskCompletionSource<bool>? _inFlightFinished;
    private long _identityGeneration;

    /// <summary>当前要画的容器名（由壳在选中项变化时设置）。</summary>
    private string _target = "";
    private string _targetId = "";

    /// <summary>兼容旧调用；未提供容器身份来源时保守地不接收或显示采样。</summary>
    public StatsSamplingViewModel(IWslcClient client) : this(client, null) { }

    /// <summary>容器回调必须返回当前未过滤的列表，且在 UI 线程上读取。</summary>
    public StatsSamplingViewModel(IWslcClient client, Func<IReadOnlyCollection<ContainerInfo>>? currentContainers)
    {
        _client = client;
        _currentContainers = currentContainers;
        // 先画一次空态：否则 SparkTargetName / SparkSummary 会停在空串，
        // 详情面板在没有选中项时显示一片空白（拆分前由构造后的首帧 RebuildSparklines 兜住）。
        Rebuild();
    }

    /// <summary>
    /// 指定曲线目标。壳在「统计页选中行」或「容器列表选中项」变化时调用；
    /// 传 null/空串表示当前没有目标（曲线清空并提示）。旧的仅名称入口保留源码兼容，
    /// 但不能证明详情所指身份，因此不会显示曲线。
    /// </summary>
    public void SetTarget(string? containerName) => SetTarget(containerName, null);

    /// <summary>指定详情目标的名称及其快照 ID；缺失或不匹配时不显示曲线。</summary>
    public void SetTarget(string? containerName, string? containerId)
    {
        var next = containerName ?? "";
        var nextId = containerId ?? "";
        // 即使目标参数相同，当前容器列表也可能已变化，仍需重验显示与历史。
        _target = next;
        _targetId = nextId;
        Rebuild();
    }

    /// <summary>容器消失或同名重建时丢弃旧桶；在途快照也不能再使用。</summary>
    internal void ForgetContainer(string containerName)
    {
        _identityGeneration++;
        RemoveHistory(containerName);
        Rebuild();
    }

    [RelayCommand]
    private void ToggleSampling()
    {
        if (IsSampling) { Stop(); return; }
        Start();
    }

    private void Start()
    {
        // DispatcherQueueTimer 必须在有 UI 调度队列的线程上创建；没有就明确报错，
        // 不要假装在采样（否则用户会以为图停住了是数据问题）。
        var queue = DispatcherQueue.GetForCurrentThread();
        if (queue is null)
        {
            // 环境限制而非故障：用提示条（Warning）而不是错误条，与原实现一致。
            NotifyRequested?.Invoke(this,
                ("当前环境没有 UI 调度队列，无法启动实时采样。",
                 Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
            return;
        }

        if (!_samplingStarted)
        {
            _sampler = queue.CreateTimer();
            _sampler.Interval = SampleInterval;
            _sampler.IsRepeating = true;
            _sampler.Tick += async (_, _) => await SampleOnceAsync();
            _samplingStarted = true;
        }

        _samplingCts ??= new CancellationTokenSource();
        _sampler!.Start();
        IsSampling = true;
        StatusRequested?.Invoke(this, $"实时采样中（每 {SampleInterval.TotalSeconds:0} 秒一次）");
        _ = SampleOnceAsync(); // 立即取一次，不等第一个 tick
    }

    /// <summary>停止采样（幂等）。离开统计页与 Dispose 都会调。</summary>
    public void Stop()
    {
        // 先撤销当前运行，再发取消：后端的取消回调可能同步完成请求或重入 UI。
        var cts = _samplingCts;
        var finished = cts is not null && ReferenceEquals(cts, _inFlightCts)
            ? _inFlightFinished?.Task : null;
        _samplingCts = null;
        _identityGeneration++;
        try
        {
            _sampler?.Stop();
            IsSampling = false;
        }
        finally
        {
            if (cts is not null)
            {
                // 属性通知等外部回调即使抛错也不能跳过在途请求的取消。
                try { cts.Cancel(); }
                catch (AggregateException) { /* 取消回调异常不能阻止退出；其余回调仍已执行。 */ }
                finally
                {
                    // 在途实现可能仍在使用 token（或尚未遵守取消）；只有续体结束后才释放。
                    // 先等 Cancel 返回，避免同步取消回调重入时 Dispose 正在取消的 CTS。
                    if (finished is null || finished.IsCompleted) cts.Dispose();
                    else _ = DisposeAfterSampleAsync(cts, finished);
                }
            }
        }
        StatusRequested?.Invoke(this, "已停止采样（已采到的历史保留在曲线上）");
    }

    private static async Task DisposeAfterSampleAsync(CancellationTokenSource cts, Task finished)
    {
        await finished.ConfigureAwait(false);
        cts.Dispose();
    }

    private async Task SampleOnceAsync()
    {
        if (!IsSampling || _sampleInFlight) return;
        // 延迟创建也支持无调度队列的测试接缝（直接设置 IsSampling）。
        var cts = _samplingCts ??= new CancellationTokenSource();
        var token = cts.Token;
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sampleInFlight = true;
        _inFlightCts = cts;
        _inFlightFinished = finished;
        var generation = _identityGeneration;
        try
        {
            var snapshot = await _client.GetStatsSnapshotAsync(token);
            // 期间任意容器身份改变就整批放弃，不能依赖后端一定遵守取消。
            if (token.IsCancellationRequested || generation != _identityGeneration || !IsSampling) return;
            var containers = CaptureContainers();
            ReconcileHistories(containers);
            var duplicateNames = snapshot.GroupBy(s => s.Container, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var s in snapshot)
            {
                // 表格路径来的 StatInfo 没有数值（HasNumbers=false），跳过而不是记 0 ——
                // 记 0 会在曲线上画出一个假的「归零」。
                if (!s.HasNumbers || duplicateNames.Contains(s.Container)) continue;
                var target = ResolveTarget(s.Container, s.ContainerId, containers);
                if (target is null) continue;

                // 兼顾两边都是短 ID 的情况：尽可能保留最长的已知身份；如果两次
                // 快照的完整 ID 不同，即使当前列表只给了公共短前缀也不能混桶。
                if (_historyIds.TryGetValue(s.Container, out var knownId) &&
                    (!ContainerIdMatcher.Matches(knownId, target.Id) ||
                     !ContainerIdMatcher.Matches(knownId, s.ContainerId)))
                {
                    RemoveHistory(s.Container);
                    continue;
                }
                var observedId = LongerId(s.ContainerId, target.Id);
                _historyIds[s.Container] = knownId is null ? observedId : LongerId(knownId, observedId);
                Append(_cpuHistory, s.Container, s.CpuPercent);
                Append(_memHistory, s.Container, s.MemUsedBytes / 1024d / 1024d); // 统一成 MB
            }
            Rebuild();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 停止采样触发的取消不是错误。
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || generation != _identityGeneration || !IsSampling) return;
            // 采样是后台行为，失败不该反复弹 InfoBar：报一次 + 自动停采样。
            try { ErrorRaised?.Invoke(this, ex); }
            finally
            {
                // 错误事件可能同步停止并重新开始；不要停止新运行。
                if (generation == _identityGeneration && IsSampling && ReferenceEquals(_samplingCts, cts)) Stop();
            }
        }
        finally
        {
            _sampleInFlight = false;
            _inFlightCts = null;
            _inFlightFinished = null;
            finished.TrySetResult(true);
        }
    }

    private IReadOnlyCollection<ContainerInfo> CaptureContainers()
    {
        var containers = _currentContainers?.Invoke();
        return containers is null
            ? Array.Empty<ContainerInfo>()
            : containers.Select(c => new ContainerInfo { Name = c.Name, Id = c.Id }).ToArray();
    }

    private static ContainerInfo? ResolveTarget(string name, string? id, IReadOnlyCollection<ContainerInfo> containers)
    {
        var result = StatsContainerNavigationResolver.Resolve(name, id, containers);
        return result.IsSuccess && result.Target is { } target &&
               string.Equals(name, target.Name, StringComparison.Ordinal) ? target : null;
    }

    private static string LongerId(string first, string second) => first.Length >= second.Length ? first : second;

    private void ReconcileHistories(IReadOnlyCollection<ContainerInfo> containers)
    {
        foreach (var (name, id) in _historyIds.ToArray())
        {
            var target = ResolveTarget(name, id, containers);
            if (target is null)
                RemoveHistory(name);
            else
                _historyIds[name] = LongerId(id, target.Id);
        }
    }

    private void RemoveHistory(string name)
    {
        _historyIds.Remove(name);
        _cpuHistory.Remove(name);
        _memHistory.Remove(name);
    }

    private static void Append(Dictionary<string, List<double>> bucket, string key, double value)
    {
        if (!bucket.TryGetValue(key, out var list))
        {
            list = new List<double>(MaxSamples);
            bucket[key] = list;
        }
        list.Add(value);
        if (list.Count > MaxSamples) list.RemoveAt(0);
    }

    /// <summary>
    /// 重画曲线。两条曲线都**自动按本批最大值缩放**，因此图上的绝对高度本身没有意义
    /// —— 峰值数字放在 <see cref="SparkSummary"/> 里，避免读图误判。
    /// </summary>
    private void Rebuild()
    {
        var target = _target;
        var containers = target.Length == 0 && _historyIds.Count == 0
            ? Array.Empty<ContainerInfo>() : CaptureContainers();
        ReconcileHistories(containers);
        SparkTargetName = target.Length == 0 ? "（未选中容器）" : target;

        if (target.Length == 0)
        {
            CpuSparkPoints = SparklineData.Empty();
            MemSparkPoints = SparklineData.Empty();
            SparkSummary = "选中一个容器后开始采样。";
            return;
        }

        if (ResolveTarget(target, _targetId, containers) is null ||
            (_historyIds.TryGetValue(target, out var historyId) &&
             !ContainerIdMatcher.Matches(historyId, _targetId)))
        {
            CpuSparkPoints = SparklineData.Empty();
            MemSparkPoints = SparklineData.Empty();
            SparkSummary = "无法确认容器身份，暂不显示采样数据。";
            return;
        }

        if (!_cpuHistory.TryGetValue(target, out var cpu) || cpu.Count == 0 ||
            !_memHistory.TryGetValue(target, out var mem) || mem.Count == 0)
        {
            CpuSparkPoints = SparklineData.Empty();
            MemSparkPoints = SparklineData.Empty();
            SparkSummary = IsSampling
                ? "暂无可验证的采样数据（容器身份或数值不可用）。"
                : "尚无采样数据 —— 点「开始采样」。";
            return;
        }

        CpuSparkPoints = new SparklineData(SparklineGeometry.Build(cpu, SparkWidth, SparkHeight));
        MemSparkPoints = new SparklineData(SparklineGeometry.Build(mem, SparkWidth, SparkHeight));
        SparkSummary = $"CPU 峰值 {cpu.Max():0.0}% · " +
                       $"内存峰值 {SizeParser.Format((long)(mem.Max() * 1024 * 1024))} · " +
                       $"样本 {cpu.Count}";
    }
}
