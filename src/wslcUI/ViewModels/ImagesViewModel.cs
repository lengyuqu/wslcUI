using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using wslcUI.Models;
using wslcUI.Services;

namespace wslcUI.ViewModels;

/// <summary>
/// 镜像页的页面级 ViewModel：列表 / 搜索 / 排序 / 拉取 / 删除 + **出向闭环**
/// （仓库登录、打标签、推送）。
///
/// <para>
/// 这是所有页面里最重的一块 —— 六条命令横跨「进」（pull）与「出」（tag / push /
/// login / logout）。拆出来后 MainViewModel 只剩容器相关的核心逻辑。
/// </para>
///
/// <para>
/// ⚠️ 密码一律走 <c>RegistryLoginAsync</c> 的 <c>--password-stdin</c> 通道，
/// **不存盘、不进日志、不进任何绑定目标**。密码由 UI 层的
/// <see cref="PromptPassword"/> 回调在栈上取到，用完即丢。
/// </para>
/// </summary>
public sealed partial class ImagesViewModel : FilteredListViewModel<ImageInfo>
{
    private readonly IWslcClient _client;
    private readonly IResourceAccess _res;
    private readonly IDialogService? _dialogs;
    private readonly Action<Exception> _observerErrorLogger;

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

    /// <summary>
    /// 密码输入回调。PasswordBox 无法双向绑定，只能由 UI 层弹 ContentDialog 取值；
    /// 回调必须是 <c>Task&lt;string?&gt;</c> —— 同步等待会当场死锁整个窗口。
    /// </summary>
    public Func<Task<string?>>? PromptPassword { get; set; }

    // ---- 拉取 ----
    [ObservableProperty] public partial string PullReference { get; set; } = "alpine:latest";

    // ---- 出向：仓库登录 / 打标签 / 推送 ----
    [ObservableProperty] public partial string RegistryServer { get; set; } = "";
    [ObservableProperty] public partial string RegistryUser { get; set; } = "";
    [ObservableProperty] public partial string TagTarget { get; set; } = "";

    /// <summary>登录结果提示（不显示密码）。</summary>
    [ObservableProperty] public partial string RegistryStatusText { get; set; } = "";

    [ObservableProperty] public partial string PushOutput { get; set; } = "";
    [ObservableProperty] public partial bool HasPushOutput { get; set; }

    // ---- 按钮可用性 ----
    [ObservableProperty] public partial bool CanPull { get; set; }
    [ObservableProperty] public partial bool CanAct { get; set; }
    [ObservableProperty] public partial bool CanPush { get; set; }
    [ObservableProperty] public partial bool CanTag { get; set; }
    [ObservableProperty] public partial bool CanRunSelected { get; set; }
    [ObservableProperty] public partial string SelectedRunReason { get; set; } = "请先选择镜像。";
    [ObservableProperty] public partial bool CanPullToDefaultSession { get; set; }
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
            OnPropertyChanged(nameof(CanCancel));
        }
    }

    /// <summary>有操作在跑时显示「取消」（拉取/推送都可能拖很久，得有后悔药）。</summary>
    public bool CanCancel => IsWorking && _cts is not null && !_cts.IsCancellationRequested;

    // ---- 多选批量删除（经验来自 wslstack #7，交互对齐容器页的 Select 模式）----
    // 选中集合存 **引用**（Reference）而非对象引用：镜像每轮刷新都是新实例，
    // 存引用会因实例替换而失效 —— 与容器页 SelectedNames 存名称同理。
    [ObservableProperty] public partial bool IsSelectMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCountText))]
    public partial HashSet<string> SelectedReferences { get; set; } = new();

    /// <summary>已选数量文本（多选工具条用）。</summary>
    public string SelectedCountText => SelectedReferences.Count.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty] public partial bool CanBatchDelete { get; set; }

    private CancellationTokenSource? _cts;
    private bool _globalBusy;
    private bool _pulling;

    public ImagesViewModel(IResourceAccess res, IWslcClient client, IDialogService? dialogs)
        : this(res, client, dialogs, ex => AppLog.Error("镜像界面通知异常", ex)) { }

    internal ImagesViewModel(IResourceAccess res, IWslcClient client, IDialogService? dialogs,
        Action<Exception> observerErrorLogger)
    {
        _res = res;
        _client = client;
        _dialogs = dialogs;
        _observerErrorLogger = observerErrorLogger;
    }

    // ---- 基类要的四个答案 ----

    protected override IEnumerable<ImageInfo> Source => _res.Images;

    protected override bool IsMatch(ImageInfo item, string query) =>
        item.Repository.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Tag.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Size.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Reference.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.SourceLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Session.Contains(query, StringComparison.OrdinalIgnoreCase)
        || item.Id.Contains(query, StringComparison.OrdinalIgnoreCase);

    protected override string SortKeyOf(ImageInfo item, string column) => column switch
    {
        "Tag" => item.Tag,
        "Size" => item.Size,
        "Source" => item.SourceLabel,
        _ => item.Repository,
    };

    protected override bool IsNumericColumn(string column) => column == "Size";

    protected override string BusinessKeyOf(ImageInfo item) => item.BusinessKey;

    // ---- 可用状态 ----

    protected override void OnSelectionChanged(ImageInfo? value) => RecomputeCanStates();

    partial void OnPullReferenceChanged(string value) => RecomputeCanStates();

    partial void OnTagTargetChanged(string value) => RecomputeCanStates();

    private void RecomputeCanStates()
    {
        var idle = !_globalBusy && !_res.IsBusy && !IsWorking && _cts is null;
        CanPull = idle && !string.IsNullOrWhiteSpace(PullReference);
        CanAct = idle && SelectedItem is not null;
        CanPush = idle && SelectedItem is not null && SelectedItem.CanPushOrTag;
        CanTag = idle && SelectedItem is not null && SelectedItem.CanPushOrTag &&
                 !string.IsNullOrWhiteSpace(TagTarget);
        CanRunSelected = idle && SelectedItem is not null && SelectedItem.IsRunnable;
        SelectedRunReason = SelectedItem?.RunUnavailableReason ?? "请先选择镜像。";
        CanPullToDefaultSession = idle && SelectedItem?.NeedsDefaultPull == true;
        CanBatchDelete = idle && SelectedReferences.Count > 0;
    }

    // ---- 多选批量删除 ----

    /// <summary>进入/退出多选模式。退出时清空选择，避免下次进入残留上次的勾选。</summary>
    [RelayCommand]
    private void ToggleSelectMode()
    {
        IsSelectMode = !IsSelectMode;
        if (!IsSelectMode) SetSelection(Array.Empty<string>());
    }

    /// <summary>
    /// 同步 ListView 多选给批量操作（视图在 SelectionChanged 里调用）。
    /// 唯一入口，避免勾选集合与 UI 各持一份。
    /// </summary>
    public void SetSelection(IEnumerable<string> references)
    {
        // 真实镜像的键是 ImageInfo.BusinessKey（来源+会话+ID+摘要+引用）；
        // 旧测试对象的 SourceKind=Unknown，BusinessKey 退化为 Reference，保持兼容。
        SelectedReferences = new HashSet<string>(references, StringComparer.Ordinal);
        RecomputeCanStates();
    }

    /// <summary>
    /// 批量删除选中镜像。骨架对齐容器页 <c>RunBulkAsync</c>：**单个失败不中断其余**，
    /// 最后汇总成功/失败；全部成功只刷新一次列表。
    /// </summary>
    [RelayCommand]
    private async Task BatchDeleteImagesAsync()
    {
        var targets = SelectedReferences.ToList();
        if (targets.Count == 0) return;
        var snapshots = targets.Select(key => _res.Images
            .FirstOrDefault(image => string.Equals(image.BusinessKey, key, StringComparison.Ordinal)))
            .Select(image => image is null ? null : ImageTarget.Capture(image)).ToArray();

        if (!TryBeginOp(out var ct)) return;
        var ok = 0;
        var failed = new List<string>();
        var skipped = new List<string>();
        var backendStarted = false;
        var completionErrors = new DeferredObserverError();
        try
        {
            if (_dialogs is not null && !await _dialogs.ConfirmAsync(
                    "批量删除镜像", $"确定删除选中的 {targets.Count} 个镜像？此操作不可撤销。"))
                return;
            ct.ThrowIfCancellationRequested();
            if (!SelectedReferences.SetEquals(targets) || snapshots.Any(target => target is null || !ImageExists(target)))
            {
                NotifyRequested?.Invoke(this, ("选择的镜像已变化，请重新确认。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
                return;
            }
            StatusRequested?.Invoke(this, $"批量删除 {targets.Count} 个镜像…");
            ct.ThrowIfCancellationRequested();
            // Status observers are synchronous and may replace a selected image.
            if (!SelectedReferences.SetEquals(targets) || snapshots.Any(target => target is null || !ImageExists(target)))
            {
                NotifyRequested?.Invoke(this, ("选择的镜像已变化，请重新确认。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
                return;
            }
            var canceled = false;
            try
            {
                for (var index = 0; index < targets.Count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    var reference = targets[index];
                    // The preceding backend await can pump a refresh or a new
                    // selection. Never use the old confirmation for a new ID.
                    if (!SelectedReferences.SetEquals(targets))
                    {
                        skipped.AddRange(targets.Skip(index).Select(item => $"{item}：选择已变化，请重新确认"));
                        break;
                    }
                    if (snapshots[index] is not { } target || !ImageExists(target))
                    {
                        skipped.Add($"{reference}：镜像已变化，请重新确认");
                        continue;
                    }
                    try
                    {
                        backendStarted = true;
                        await DeleteImageCoreAsync(target.Original, ct);
                        ok++;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        failed.Add($"{reference}：{ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { canceled = true; }

            // Once the backend was entered even a failed/canceled first delete
            // may have changed the store. Use the shell's independent refresh.
            Exception? refreshFailure = null;
            if (backendStarted)
            {
                completionErrors.Try(() => SelectedItem = null);
                completionErrors.Try(() => SetSelection(Array.Empty<string>()));
                try
                {
                    await _res.RefreshImagesAsync();
                    Refresh();
                }
                catch (Exception ex)
                {
                    refreshFailure = ex;
                }
            }

            var summary = canceled
                ? $"批量删除已取消；已删除 {ok} 个，{failed.Count} 个失败，{targets.Count - ok - failed.Count - skipped.Count} 个取消或未处理"
                : failed.Count == 0 ? $"已删除 {ok} 个镜像" : $"已删除 {ok} 个，{failed.Count} 个失败";
            if (skipped.Count > 0) summary += $"，{skipped.Count} 个跳过";
            if (refreshFailure is not null) summary += "，镜像列表刷新失败";
            completionErrors.Publish(this, StatusRequested, summary);
            if (ok > 0) completionErrors.Publish(this, Succeeded);
            if (failed.Count > 0 || skipped.Count > 0 || refreshFailure is not null)
            {
                // The shell has one InfoBar: keep the cancellation, per-image
                // errors and refresh error in the same final warning.
                var msg = summary;
                if (failed.Count > 0)
                {
                    msg += "\n部分删除失败：\n" + string.Join("\n", failed.Take(5));
                    if (failed.Count > 5) msg += $"\n…另有 {failed.Count - 5} 个";
                }
                if (skipped.Count > 0)
                {
                    msg += "\n已跳过：\n" + string.Join("\n", skipped.Take(5));
                    if (skipped.Count > 5) msg += $"\n…另有 {skipped.Count - 5} 个";
                }
                if (refreshFailure is not null)
                    msg += $"\n镜像列表刷新失败：{refreshFailure.Message}。请手动刷新。";
                completionErrors.Publish(this, NotifyRequested,
                    (msg, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StatusRequested?.Invoke(this, "批量删除已取消");
        }
        catch (Exception ex)
        {
            ErrorRaised?.Invoke(this, ex);
        }
        finally
        {
            EndOp();
        }
        completionErrors.ThrowIfAny();
    }

    /// <summary>由壳同步全局忙碌（主刷新 / 其它页长操作期间不允许并发操作）。</summary>
    public void SetGlobalBusy(bool busy)
    {
        _globalBusy = busy;
        RecomputeCanStates();
    }

    // ---- 操作基础设施 ----

    private bool TryBeginOp(out CancellationToken ct, DeferredObserverError? errors = null)
    {
        ct = default;
        // Check at execution time too: dialog continuations and direct command
        // calls can race even when the buttons have already been disabled.
        // _cts is assigned before IsWorking publishes property notifications;
        // it also protects against synchronous reentry during those callbacks.
        if (_cts is not null || IsWorking || _globalBusy || _res.IsBusy) return false;
        _cts = new CancellationTokenSource();
        ct = _cts.Token;
        try
        {
            // Notify the shell first so callbacks from IsWorking cannot start an
            // operation on another page before global busy becomes observable.
            BusyEventNotifier.Publish(this, BusyChanged, true, errors is null ? null : _observerErrorLogger);
            IsWorking = true;
            return true;
        }
        catch
        {
            if (errors is null) EndOp();
            else EndOp(errors);
            throw;
        }
    }

    private void EndOp()
    {
        var operation = _cts;
        _pulling = false;
        try
        {
            try { IsWorking = false; }
            finally { _isWorking = false; }
        }
        finally
        {
            try { BusyEventNotifier.Publish(this, BusyChanged, false); }
            finally
            {
                if (ReferenceEquals(_cts, operation)) _cts = null;
                try { operation?.Dispose(); }
                finally { RecomputeCanStates(); }
            }
        }
    }

    // Push uses an error collector so one cleanup notification cannot hide
    // another or escape the async command; the CTS still guards reentry until
    // all busy-release subscribers have been called.
    private void EndOp(DeferredObserverError errors)
    {
        var operation = _cts;
        _pulling = false;
        errors.Try(() => IsWorking = false);
        _isWorking = false;
        errors.Publish(this, BusyChanged, false);
        if (ReferenceEquals(_cts, operation)) _cts = null;
        errors.Try(() => operation?.Dispose());
        errors.Try(RecomputeCanStates);
    }

    /// <summary>
    /// 请求取消，直至后端实际结束前保持忙碌。CLI 会尝试终止进程树，
    /// SDK 拉取一旦启动则可能无法中断。
    /// </summary>
    [RelayCommand]
    private void CancelWork()
    {
        var operation = _cts;
        if (operation is null || operation.IsCancellationRequested) return;
        operation.Cancel();
        if (!ReferenceEquals(_cts, operation)) return;
        OnPropertyChanged(nameof(CanCancel));
        StatusRequested?.Invoke(this, _pulling
            ? "已请求取消；SDK 拉取一旦开始可能无法中断，请等待实际结束…"
            : "已请求取消，等待操作结束…");
    }

    private static string AppendLine(string text, string line) =>
        BoundedOutput.Append(text, (string.IsNullOrEmpty(text) ? "" : "\n") + line);

    // Report an independent refresh failure without changing the mutation outcome.
    private async Task RefreshAfterMutationAsync(string refreshContext, DeferredObserverError completionErrors)
    {
        try
        {
            await _res.RefreshImagesAsync();
            Refresh();
        }
        catch (Exception ex)
        {
            completionErrors.Publish(this, StatusRequested, $"{refreshContext}，但镜像列表刷新失败");
            completionErrors.Publish(this, NotifyRequested,
                ($"{refreshContext}，但镜像列表刷新失败：{ex.Message}。请手动刷新。",
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
        }
    }

    private sealed record ImageTarget(
        ImageInfo Original, string Reference, string Id, string BusinessKey, ImageSourceKind SourceKind)
    {
        public static ImageTarget Capture(ImageInfo image) =>
            new(image, image.Reference, image.Id, image.BusinessKey, image.SourceKind);

        public bool Matches(ImageInfo? image)
        {
            if (image is null) return false;
            if (SourceKind != ImageSourceKind.Unknown)
                return string.Equals(image.BusinessKey, BusinessKey, StringComparison.Ordinal) &&
                       Original.Identity.Matches(image);
            return string.Equals(image.Reference, Reference, StringComparison.Ordinal) &&
                   string.Equals(image.Id, Id, StringComparison.OrdinalIgnoreCase) &&
                   (!string.IsNullOrWhiteSpace(Id) || ReferenceEquals(Original, image));
        }
    }

    private bool ImageExists(ImageTarget target)
    {
        if (target.SourceKind != ImageSourceKind.Unknown)
        {
            var sameIdentity = _res.Images.Where(image =>
                string.Equals(image.BusinessKey, target.BusinessKey, StringComparison.Ordinal)).Take(2).ToArray();
            return sameIdentity.Length == 1 && target.Matches(sameIdentity[0]);
        }
        // Backend routing may match references without regard to case. Treat
        // visible case variants as ambiguous too, but retain exact identity.
        var matches = _res.Images.Where(image =>
            string.Equals(image.Reference, target.Reference, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 && target.Matches(matches[0]);
    }

    private bool IsCurrentImage(ImageTarget target) => target.Matches(SelectedItem) && ImageExists(target);

    private Task DeleteImageCoreAsync(ImageInfo target, CancellationToken ct) =>
        target.SourceKind == ImageSourceKind.Unknown
            ? _client.DeleteImageAsync(target.Reference, ct)
            : _client.DeleteImageAsync(target, ct);

    private Task TagImageCoreAsync(ImageInfo source, string target, CancellationToken ct) =>
        source.SourceKind == ImageSourceKind.Unknown
            ? _client.TagImageAsync(source.Reference, target, ct)
            : _client.TagImageAsync(source, target, ct);

    private Task PushImageCoreAsync(
        ImageInfo source, bool allTags, bool quiet, IProgress<string>? progress, CancellationToken ct) =>
        source.SourceKind == ImageSourceKind.Unknown
            ? _client.PushImageAsync(source.Reference, allTags, quiet, progress, ct)
            : _client.PushImageAsync(source, allTags, quiet, progress, ct);

    // ---- 命令：进 ----

    [RelayCommand]
    private async Task PullAsync()
    {
        var reference = PullReference.Trim();
        if (string.IsNullOrWhiteSpace(reference)) return;

        if (!TryBeginOp(out var ct)) return;
        var operation = _cts;
        _pulling = true;
        var acceptingProgress = true;
        LatestProgress<(string Status, long Current, long Total)>? progress = null;
        var progressErrors = new DeferredObserverError(_observerErrorLogger);
        var outcome = "拉取未完成";
        var backendStarted = false;
        var backendSucceeded = false;
        try
        {
            StatusRequested?.Invoke(this, $"拉取 {reference} …");
            progress = new LatestProgress<(string Status, long Current, long Total)>(p =>
            {
                if (acceptingProgress && ReferenceEquals(_cts, operation) && !ct.IsCancellationRequested)
                        StatusRequested?.Invoke(this, p.Total > 0
                            ? $"拉取 {p.Status} ({p.Current}/{p.Total})"
                            : $"拉取 {p.Status}");
            }, _observerErrorLogger);
            ct.ThrowIfCancellationRequested();
            backendStarted = true;
            await _client.PullImageAsync(reference, progress, ct);
            backendSucceeded = true;
            acceptingProgress = false;
            progressErrors.Try(progress.Complete);
            try
            {
                await _res.RefreshImagesAsync();
                Refresh();
            }
            catch (Exception ex)
            {
                outcome = $"镜像 {reference} 已拉取，但列表刷新失败：{ex.Message}";
                progressErrors.Publish(this, StatusRequested, $"镜像 {reference} 已拉取，但列表刷新失败");
                progressErrors.Publish<Exception>(this, ErrorRaised,
                    new InvalidOperationException("镜像拉取已成功，但镜像列表刷新失败。", ex));
                return;
            }
            outcome = ct.IsCancellationRequested
                ? $"镜像 {reference} 已拉取完成（取消未生效）"
                : $"镜像 {reference} 拉取完成";
            progressErrors.Publish(this, StatusRequested, outcome);
            progressErrors.Publish(this, Succeeded);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Capture an already-dispatched progress failure before a cancellation
            // observer can occupy the deferred diagnostic's first-error slot.
            acceptingProgress = false;
            progressErrors.Try(() => progress?.Complete());
            outcome = "拉取已取消";
            progressErrors.Publish(this, StatusRequested, "拉取已取消");
        }
        catch (Exception ex)
        {
            // The backend outcome and progress failure are independent. Capture
            // the latter first, then still deliver the original error to every observer.
            acceptingProgress = false;
            progressErrors.Try(() => progress?.Complete());
            outcome = $"拉取未完成：{ex.Message}";
            progressErrors.Publish(this, ErrorRaised, ex);
        }
        finally
        {
            acceptingProgress = false;
            progressErrors.Try(() => progress?.Complete());
            try
            {
                if (backendStarted && !backendSucceeded)
                {
                    // A failed or canceled pull can still have changed the image
                    // store. Refresh without its canceled token and retain both
                    // the operation outcome and any independent refresh error.
                    try
                    {
                        await _res.RefreshImagesAsync();
                        Refresh();
                    }
                    catch (Exception ex)
                    {
                        var message = $"{outcome}；镜像状态可能已变化，但镜像列表刷新失败";
                        outcome = $"{message}：{ex.Message}";
                        progressErrors.Publish(this, StatusRequested, message);
                        progressErrors.Publish<Exception>(this, ErrorRaised, new InvalidOperationException(message, ex));
                    }
                }
            }
            finally
            {
                try { EndOp(progressErrors); }
                finally { progressErrors.Report(this, ErrorRaised, outcome); }
            }
        }
        // Preserve the pre-backend command contract: an error observer that
        // itself fails during initialization escapes, but only after cleanup and
        // after all error observers had a chance to receive the original failure.
        if (!backendStarted) progressErrors.ThrowIfAny();
    }

    /// <summary>
    /// SDK 独有镜像的显式“在默认会话重新拉取”入口。需要重新下载并占用磁盘，
    /// 必须由用户确认后触发；不会自动执行，也不会把 SDK 镜像当作默认会话镜像。
    /// </summary>
    [RelayCommand]
    private async Task PullToDefaultSessionAsync()
    {
        if (SelectedItem is null || IsWorking || _globalBusy || _res.IsBusy) return;
        var target = ImageTarget.Capture(SelectedItem);
        if (!target.Original.NeedsDefaultPull) return;
        if (_dialogs is not null && !await _dialogs.ConfirmAsync(
                "在默认会话重新拉取",
                $"镜像「{target.Reference}」仅存在于 SDK 会话。重新拉取会从镜像仓库重新下载，" +
                "并可能占用额外磁盘空间；不会修改 SDK 会话中的原镜像。确定继续？"))
            return;
        if (!IsCurrentImage(target) || !target.Original.NeedsDefaultPull) return;
        PullReference = target.Reference;
        await PullAsync();
    }

    [RelayCommand]
    private async Task DeleteImageAsync()
    {
        if (SelectedItem is null) return;
        var target = ImageTarget.Capture(SelectedItem);
        var reference = target.Reference;
        if (!TryBeginOp(out var ct)) return;
        var completionErrors = new DeferredObserverError();
        var backendStarted = false;
        var refreshContext = $"删除镜像 {reference} 未完成，镜像状态可能已变化";
        try
        {
            if (_dialogs is not null &&
                !await _dialogs.ConfirmAsync("删除镜像", $"确定删除镜像「{reference}」吗？此操作不可撤销。"))
                return;
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentImage(target))
            {
                NotifyRequested?.Invoke(this, ("选择的镜像已变化，请重新确认。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
                return;
            }
            StatusRequested?.Invoke(this, $"删除镜像 {reference} …");
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentImage(target))
            {
                NotifyRequested?.Invoke(this, ("选择的镜像已变化，请重新确认。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
                return;
            }
            backendStarted = true;
            await DeleteImageCoreAsync(target.Original, ct);
            completionErrors.Try(() => SelectedItem = null);
            var completedAction = $"镜像 {reference} 已删除";
            refreshContext = completedAction;
            completionErrors.Publish(this, StatusRequested, completedAction);
            completionErrors.Publish(this, Succeeded);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            refreshContext = $"删除镜像 {reference} 已取消，镜像状态可能已变化";
            completionErrors.Publish(this, StatusRequested, "删除已取消");
        }
        catch (Exception ex)
        {
            refreshContext = $"删除镜像 {reference} 未完成：{ex.Message}；镜像状态可能已变化";
            completionErrors.Publish(this, ErrorRaised, ex);
        }
        finally
        {
            try
            {
                if (backendStarted) await RefreshAfterMutationAsync(refreshContext, completionErrors);
            }
            finally { EndOp(); }
        }
        completionErrors.ThrowIfAny();
    }

    // ---- 命令：出 ----

    [RelayCommand]
    private async Task RegistryLoginAsync()
    {
        var user = RegistryUser.Trim();
        var server = RegistryServer.Trim();
        if (!TryBeginOp(out var ct)) return;
        string? password = null;
        try
        {
            if (_dialogs is not null && !await _dialogs.ConfirmAsync(
                    "登录镜像仓库",
                    $"将以用户「{(string.IsNullOrWhiteSpace(user) ? "<空>" : user)}」" +
                    $"登录{(string.IsNullOrWhiteSpace(server) ? "默认服务器" : server)}。密码只经 stdin 传入，不保存。"))
                return;
            ct.ThrowIfCancellationRequested();

            var prompt = PromptPassword;
            password = prompt is null ? null : await prompt();
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(password))
            {
                NotifyRequested?.Invoke(this,
                    ("未输入密码，已取消登录。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational));
                return;
            }
            if (RegistryUser.Trim() != user || RegistryServer.Trim() != server)
            {
                NotifyRequested?.Invoke(this, ("仓库或用户名已变化，请重新确认。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
                return;
            }
            await _client.RegistryLoginAsync(
                string.IsNullOrWhiteSpace(server) ? null : server,
                string.IsNullOrWhiteSpace(user) ? null : user,
                password, ct);
            password = null; // 尽早脱离本方法的局部变量
            RegistryStatusText = $"已登录 {server}";
            StatusRequested?.Invoke(this, "仓库登录成功");
            Succeeded?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StatusRequested?.Invoke(this, "仓库登录已取消");
        }
        catch (Exception ex)
        {
            ErrorRaised?.Invoke(this, ex);
        }
        finally
        {
            password = null;
            EndOp();
        }
    }

    [RelayCommand]
    private async Task RegistryLogoutAsync()
    {
        if (!TryBeginOp(out var ct)) return;
        try
        {
            await _client.RegistryLogoutAsync(
                string.IsNullOrWhiteSpace(RegistryServer) ? null : RegistryServer.Trim(), ct);
            RegistryStatusText = "已注销";
            StatusRequested?.Invoke(this, "仓库已注销");
            Succeeded?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StatusRequested?.Invoke(this, "仓库注销已取消");
        }
        catch (Exception ex)
        {
            ErrorRaised?.Invoke(this, ex);
        }
        finally
        {
            EndOp();
        }
    }

    [RelayCommand]
    private async Task PushImageAsync()
    {
        if (IsWorking || _globalBusy) return;
        if (SelectedItem is null) return;
        var target = ImageTarget.Capture(SelectedItem);
        var reference = target.Reference;
        if (!target.Original.CanPushOrTag)
        {
            NotifyRequested?.Invoke(this,
                (target.Original.PushUnavailableReason, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
            return;
        }
        if (string.IsNullOrWhiteSpace(reference))
        {
            NotifyRequested?.Invoke(this,
                ("该镜像没有可用的引用（reference 为空），无法推送。",
                 Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
            return;
        }

        CancellationToken ct;
        var completionErrors = new DeferredObserverError(_observerErrorLogger);
        try
        {
            if (!TryBeginOp(out ct, completionErrors)) return;
        }
        catch (Exception ex)
        {
            ObserverErrorLog.Write(_observerErrorLogger, ex);
            completionErrors.Publish(this, ErrorRaised, ex);
            completionErrors.Report(this, ErrorRaised, $"推送未开始：{ex.Message}");
            return;
        }
        var operation = _cts;
        BufferedLineProgress? progress = null;
        var outcome = "推送未完成";
        try
        {
            if (_dialogs is not null && !await _dialogs.ConfirmAsync(
                    "推送镜像", $"将 {reference} 推送到镜像仓库。未登录的仓库会失败。"))
                return;
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentImage(target))
            {
                NotifyRequested?.Invoke(this, ("选择的镜像已变化，请重新确认。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
                return;
            }
            StatusRequested?.Invoke(this, $"正在推送 {reference}…");
            PushOutput = "";
            HasPushOutput = true;
            progress = new BufferedLineProgress(lines =>
            {
                if (ReferenceEquals(_cts, operation) && !ct.IsCancellationRequested)
                    PushOutput = BoundedOutput.Append(PushOutput, lines);
            }, _observerErrorLogger);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentImage(target))
            {
                NotifyRequested?.Invoke(this, ("选择的镜像已变化，请重新确认。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
                return;
            }
            await PushImageCoreAsync(target.Original, allTags: false, quiet: false, progress, ct);
            completionErrors.Try(() => progress.Complete());
            outcome = ct.IsCancellationRequested
                ? $"已推送 {reference}（取消未生效）"
                : $"已推送 {reference}";
            completionErrors.Publish(this, StatusRequested, outcome);
            completionErrors.Publish(this, Succeeded);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            completionErrors.Try(() => progress?.Complete());
            outcome = "推送已取消";
            completionErrors.Try(() => PushOutput = AppendLine(PushOutput, "已取消"));
            completionErrors.Publish(this, StatusRequested, outcome);
        }
        catch (Exception ex)
        {
            completionErrors.Try(() => progress?.Complete());
            outcome = $"推送失败：{ex.Message}";
            ObserverErrorLog.Write(_observerErrorLogger, ex);
            completionErrors.Try(() => PushOutput = AppendLine(PushOutput, $"失败：{ex.Message}"));
            completionErrors.Publish(this, ErrorRaised, ex);
        }
        finally
        {
            completionErrors.Try(() => progress?.Complete());
            EndOp(completionErrors);
            completionErrors.Report(this, ErrorRaised, outcome);
        }
    }

    [RelayCommand]
    private async Task TagImageAsync()
    {
        if (SelectedItem is null) return;
        var source = ImageTarget.Capture(SelectedItem);
        var reference = source.Reference;
        var target = TagTarget.Trim();
        if (string.IsNullOrEmpty(target))
        {
            NotifyRequested?.Invoke(this,
                ("请先填写目标标签（如 registry.example.com/app:v1）。",
                 Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational));
            return;
        }
        if (!source.Original.CanPushOrTag)
        {
            NotifyRequested?.Invoke(this,
                (source.Original.PushUnavailableReason, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
            return;
        }

        if (!TryBeginOp(out var ct)) return;
        var completionErrors = new DeferredObserverError();
        var backendStarted = false;
        var refreshContext = $"打标签 {target} 未完成，镜像状态可能已变化";
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentImage(source))
            {
                NotifyRequested?.Invoke(this, ("选择的镜像已变化，请重新确认。", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
            }
            else if (!source.Original.CanPushOrTag)
            {
                NotifyRequested?.Invoke(this,
                    (source.Original.PushUnavailableReason, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
            }
            else
            {
                backendStarted = true;
                await TagImageCoreAsync(source.Original, target, ct);
                refreshContext = $"已打标签 {target}";
                completionErrors.Publish(this, StatusRequested, refreshContext);
                completionErrors.Publish(this, Succeeded);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            refreshContext = $"打标签 {target} 已取消，镜像状态可能已变化";
            completionErrors.Publish(this, StatusRequested, "打标签已取消");
        }
        catch (Exception ex)
        {
            refreshContext = $"打标签 {target} 未完成：{ex.Message}；镜像状态可能已变化";
            completionErrors.Publish(this, ErrorRaised, ex);
        }
        finally
        {
            try
            {
                // A failed/canceled backend call may already have mutated state.
                // Reconcile independently of the operation token before release.
                if (backendStarted) await RefreshAfterMutationAsync(refreshContext, completionErrors);
            }
            finally { EndOp(completionErrors); }
        }
        completionErrors.ThrowIfAny();
    }
}

/// <summary>Keep only the newest SDK progress sample while the UI is busy.</summary>
internal sealed class LatestProgress<T> : IProgress<T>
{
    private readonly SynchronizationContext _context = SynchronizationContext.Current ?? new SynchronizationContext();
    private readonly Action<T> _consume;
    private readonly object _sync = new();
    private T _latest = default!;
    private bool _scheduled;
    private bool _complete;
    private long _scheduleGeneration;
    private readonly Action<Exception> _logger;
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _failure;

    internal LatestProgress(Action<T> consume, Action<Exception>? logger = null)
    {
        _consume = consume;
        _logger = logger ?? (ex => AppLog.Error("进度通知异常", ex));
    }

    public void Report(T value)
    {
        long generation;
        lock (_sync)
        {
            if (_complete) return;
            _latest = value;
            if (_scheduled) return;
            _scheduled = true;
            generation = ++_scheduleGeneration;
        }
        try { _context.Post(_ => Drain(generation), null); }
        catch (Exception ex)
        {
            lock (_sync)
            {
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
            var value = _latest;
            _scheduled = false;
            // Complete cannot return while a callback still has a stale value.
            try { _consume(value); }
            catch (Exception ex)
            {
                RecordFailure(ex);
            }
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
            failure = _failure;
        }
        failure?.Throw();
    }
}
