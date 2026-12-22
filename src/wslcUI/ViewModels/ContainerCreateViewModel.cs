using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;
using wslcUI.Models;
using wslcUI.Services;

namespace wslcUI.ViewModels;

/// <summary>
/// 「创建容器」独立窗口的 ViewModel。复杂参数校验/命令构建在纯逻辑服务中，
/// 这里只维护表单状态、把结构化参数交给 IWslcClient，并在完成后让主壳刷新/定位。
/// 环境变量值只存在于当前窗口内存，不写设置、日志或普通诊断输出。
/// </summary>
public sealed partial class ContainerCreateViewModel : ObservableObject, IDisposable
{
    private readonly IWslcClient _client;
    private readonly MainViewModel _shell;
    private readonly ContainerTemplateStore _templateStore;
    private List<ImageInfo> _allImages = new();
    private bool _initializing = true;
    private bool _suppressImageText;
    private bool _suppressConfigEvents;
    private bool _suppressDirty;
    private bool _formDirty;
    private bool _imageSelectionInvalid;
    private string? _labelParseError;
    private ContainerTemplateImageSnapshot? _pendingTemplateImage;
    private string _templateImageIssue = "";
    private string _templateExtraWarnings = "";
    private bool _templateConfirmationRequired;
    private bool _templateConfirmed;
    private ContainerTemplate? _pendingLoadTemplate;
    private ContainerTemplate? _pendingDeleteTemplate;
    private ContainerTemplate? _renamingTemplate;
    private ContainerCreateOptions? _currentOptions;
    private bool _lastValidationValid;
    private bool _forceBlockSubmit;
    private bool _submitting;
    private bool _cancelRequested;
    private bool _shellBusyHeld;
    private bool _disposed;

    private static readonly HashSet<string> InputProperties = new(StringComparer.Ordinal)
    {
        nameof(ImageSearchText), nameof(SelectedImage), nameof(ContainerName), nameof(Hostname),
        nameof(WorkingDirectory), nameof(User), nameof(Command), nameof(CommandArgumentsText),
        nameof(Entrypoint), nameof(SelectedNetwork), nameof(NetworkAliasesText), nameof(StaticIPv4),
        nameof(PublishAllExposedPorts), nameof(SelectedVolumeToAdd), nameof(TmpfsText),
        nameof(EnvironmentFile), nameof(LabelsText), nameof(CpuLimit), nameof(MemoryAmount),
        nameof(MemoryUnit), nameof(ShmAmount), nameof(ShmUnit), nameof(GpuDevices),
        nameof(RestartPolicy), nameof(RestartMaxRetries), nameof(StopTimeout), nameof(AutoRemove),
        nameof(PullPolicy), nameof(DnsText), nameof(HealthCheckCommand), nameof(HealthInterval),
        nameof(HealthTimeout), nameof(HealthRetries), nameof(HealthStartPeriod),
        nameof(DisableHealthCheck), nameof(PreviewModeIndex),
    };

    // ---------------- 资源选项 ----------------
    public ObservableCollection<ImageInfo> FilteredImages { get; } = new();
    public ObservableCollection<string> NetworkOptions { get; } = new();
    public ObservableCollection<string> VolumeOptions { get; } = new();
    public IReadOnlyList<string> MemoryUnits { get; } = new[] { "M", "G" };
    public IReadOnlyList<string> ShmUnits { get; } = new[] { "M", "G" };
    public IReadOnlyList<string> RestartPolicyOptions { get; } = new[] { "no", "on-failure", "always", "unless-stopped" };
    public IReadOnlyList<string> PullPolicyOptions { get; } = new[] { "missing", "always", "never" };

    // ---------------- 表单集合 ----------------
    public ObservableCollection<ContainerPortMapping> PortMappings { get; } = new();
    public ObservableCollection<ContainerVolumeMapping> VolumeMappings { get; } = new();
    public ObservableCollection<ContainerEnvironmentVariable> EnvironmentVariables { get; } = new();
    public ObservableCollection<ContainerTemplate> Templates { get; } = new();

    // ---------------- 基本配置 ----------------
    [ObservableProperty] public partial string ImageSearchText { get; set; } = "";
    [ObservableProperty] public partial ImageInfo? SelectedImage { get; set; }
    [ObservableProperty] public partial string ImageHint { get; set; } = "请选择镜像或输入完整引用。";
    [ObservableProperty] public partial string ContainerName { get; set; } = "";
    [ObservableProperty] public partial string Hostname { get; set; } = "";
    [ObservableProperty] public partial string WorkingDirectory { get; set; } = "";
    [ObservableProperty] public partial string User { get; set; } = "";
    [ObservableProperty] public partial string Command { get; set; } = "";
    [ObservableProperty] public partial string CommandArgumentsText { get; set; } = "";
    [ObservableProperty] public partial string Entrypoint { get; set; } = "";

    // ---------------- 端口与网络 ----------------
    [ObservableProperty] public partial string? SelectedNetwork { get; set; }
    [ObservableProperty] public partial string NetworkAliasesText { get; set; } = "";
    [ObservableProperty] public partial string StaticIPv4 { get; set; } = "";
    [ObservableProperty] public partial bool PublishAllExposedPorts { get; set; }

    // ---------------- 存储 ----------------
    [ObservableProperty] public partial string? SelectedVolumeToAdd { get; set; }
    [ObservableProperty] public partial string TmpfsText { get; set; } = "";

    // ---------------- 环境变量 / 标签 ----------------
    [ObservableProperty] public partial string EnvironmentFile { get; set; } = "";
    [ObservableProperty] public partial string EnvBatchText { get; set; } = "";
    [ObservableProperty] public partial string EnvBatchError { get; set; } = "";
    [ObservableProperty] public partial string LabelsText { get; set; } = "";

    // ---------------- 高级配置 ----------------
    [ObservableProperty] public partial string CpuLimit { get; set; } = "";
    [ObservableProperty] public partial string MemoryAmount { get; set; } = "";
    [ObservableProperty] public partial string MemoryUnit { get; set; } = "M";
    [ObservableProperty] public partial string ShmAmount { get; set; } = "";
    [ObservableProperty] public partial string ShmUnit { get; set; } = "M";
    [ObservableProperty] public partial string GpuDevices { get; set; } = "";
    [ObservableProperty] public partial string RestartPolicy { get; set; } = "no";
    [ObservableProperty] public partial string RestartMaxRetries { get; set; } = "";
    [ObservableProperty] public partial string StopTimeout { get; set; } = "";
    [ObservableProperty] public partial bool AutoRemove { get; set; }
    [ObservableProperty] public partial string PullPolicy { get; set; } = "missing";
    [ObservableProperty] public partial string DnsText { get; set; } = "";
    [ObservableProperty] public partial string HealthCheckCommand { get; set; } = "";
    [ObservableProperty] public partial string HealthInterval { get; set; } = "";
    [ObservableProperty] public partial string HealthTimeout { get; set; } = "";
    [ObservableProperty] public partial string HealthRetries { get; set; } = "";
    [ObservableProperty] public partial string HealthStartPeriod { get; set; } = "";
    [ObservableProperty] public partial bool DisableHealthCheck { get; set; }

    // ---------------- 预览 / 校验 / 操作状态 ----------------
    [ObservableProperty] public partial int PreviewModeIndex { get; set; } = 1;
    public bool PreviewRunMode => PreviewModeIndex == 1;
    [ObservableProperty] public partial bool PreviewShowFreeText { get; set; }
    [ObservableProperty] public partial string PreviewText { get; set; } = "";
    [ObservableProperty] public partial bool PreviewIsRedacted { get; set; }
    public string PreviewNote => PreviewIsRedacted
        ? "预览已隐藏环境变量值，并默认隐藏命令/参数/Entrypoint/标签/健康检查命令等自由文本；勾选“在预览中显示自由文本”才会显示原文（可能含敏感值）。复制内容不可直接执行，需补充隐藏值。实际执行不解析此字符串。"
        : "预览仅用于查看/复制；命令/参数等自由文本会显示在预览中，请勿填写敏感值。实际执行使用结构化参数，不解析此字符串。";

    [ObservableProperty] public partial string ImageError { get; set; } = "";
    [ObservableProperty] public partial string NameError { get; set; } = "";
    [ObservableProperty] public partial string BasicError { get; set; } = "";
    [ObservableProperty] public partial string PortError { get; set; } = "";
    [ObservableProperty] public partial string NetworkError { get; set; } = "";
    [ObservableProperty] public partial string MountError { get; set; } = "";
    [ObservableProperty] public partial string EnvError { get; set; } = "";
    [ObservableProperty] public partial string LabelsError { get; set; } = "";
    [ObservableProperty] public partial string ResourceError { get; set; } = "";
    [ObservableProperty] public partial string AdvancedError { get; set; } = "";
    [ObservableProperty] public partial string ValidationSummary { get; set; } = "";
    [ObservableProperty] public partial string WarningsSummary { get; set; } = "";
    [ObservableProperty] public partial bool HasWarnings { get; set; }
    [ObservableProperty] public partial bool CanSubmit { get; set; }

    [ObservableProperty] public partial bool IsSubmitting { get; set; }
    public bool CanCancel => IsSubmitting && !_cancelRequested;
    [ObservableProperty] public partial string OperationStatus { get; set; } = "";
    [ObservableProperty] public partial string OperationMessage { get; set; } = "";
    [ObservableProperty] public partial bool IsOperationMessageOpen { get; set; }
    [ObservableProperty] public partial InfoBarSeverity OperationSeverity { get; set; } = InfoBarSeverity.Informational;

    // ---------------- 模板面板 / 确认状态 ----------------
    [ObservableProperty] public partial bool IsTemplatePanelOpen { get; set; }
    [ObservableProperty] public partial bool IsTemplateBusy { get; set; }
    public bool CanEditTemplates => !IsSubmitting && !IsTemplateBusy;
    [ObservableProperty] public partial string NewTemplateName { get; set; } = "";
    [ObservableProperty] public partial bool IncludeFreeTextInTemplate { get; set; }
    [ObservableProperty] public partial string TemplateNameError { get; set; } = "";
    [ObservableProperty] public partial string TemplateMessage { get; set; } = "";
    [ObservableProperty] public partial string TemplateLoadIssues { get; set; } = "";
    [ObservableProperty] public partial bool IsTemplateConfirmationOpen { get; set; }
    [ObservableProperty] public partial string TemplateConfirmationText { get; set; } = "";
    [ObservableProperty] public partial bool IsTemplateNoticeOpen { get; set; }
    [ObservableProperty] public partial string TemplateNotice { get; set; } = "";
    [ObservableProperty] public partial bool IsLoadReplaceConfirmOpen { get; set; }
    [ObservableProperty] public partial string PendingLoadTemplateName { get; set; } = "";
    [ObservableProperty] public partial bool IsDeleteConfirmOpen { get; set; }
    [ObservableProperty] public partial string PendingDeleteTemplateName { get; set; } = "";
    public string LoadReplaceConfirmMessage =>
        $"当前表单有未保存的输入。加载模板「{PendingLoadTemplateName}」将替换当前表单（不会自动创建容器）。";
    public string DeleteConfirmMessage =>
        $"确定删除模板「{PendingDeleteTemplateName}」？此操作不可撤销。";
    [ObservableProperty] public partial bool IsRenameOpen { get; set; }
    [ObservableProperty] public partial string RenamingTemplateName { get; set; } = "";
    [ObservableProperty] public partial string RenameTemplateName { get; set; } = "";
    [ObservableProperty] public partial string RenameTemplateError { get; set; } = "";

    partial void OnPendingLoadTemplateNameChanged(string value) =>
        OnPropertyChanged(nameof(LoadReplaceConfirmMessage));

    partial void OnPendingDeleteTemplateNameChanged(string value) =>
        OnPropertyChanged(nameof(DeleteConfirmMessage));

    public IntPtr OwnerHandle { get; set; }

    /// <summary>成功创建（或已确认部分创建）后请求关闭窗口并回到主界面。</summary>
    public event EventHandler? CloseRequested;
    /// <summary>一次提交任务完全结束（含取消后的状态复核与忙碌释放）。</summary>
    public event EventHandler? OperationFinished;

    public ContainerCreateViewModel(IWslcClient client, MainViewModel shell,
        ImageInfo? prefillImage = null, string? prefillReference = null,
        ContainerTemplateStore? templateStore = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _templateStore = templateStore ?? ContainerTemplateStore.CreateDefault();
        _shell.PropertyChanged += OnShellPropertyChanged;
        HookCollection(PortMappings);
        HookCollection(VolumeMappings);
        HookCollection(EnvironmentVariables);
        PropertyChanged += OnOwnPropertyChanged;

        LoadResourcesFromShell();
        if (prefillImage is not null)
            SelectImage(prefillImage);
        else if (!string.IsNullOrWhiteSpace(prefillReference))
        {
            ImageSearchText = prefillReference.Trim();
            ResolveImageText(ImageSearchText);
        }

        _initializing = false;
        // 从镜像/构建入口带入的预填镜像也属于当前表单输入，加载模板前应先确认替换。
        _formDirty = prefillImage is not null || !string.IsNullOrWhiteSpace(prefillReference);
        ValidateNow();
        UpdatePreview();
    }

    private void HookCollection<T>(ObservableCollection<T> collection) where T : INotifyPropertyChanged
    {
        collection.CollectionChanged += OnConfigCollectionChanged;
    }

    private void OnConfigCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
            foreach (INotifyPropertyChanged item in e.NewItems) item.PropertyChanged += OnConfigItemChanged;
        if (e.OldItems is not null)
            foreach (INotifyPropertyChanged item in e.OldItems) item.PropertyChanged -= OnConfigItemChanged;
        OnConfigChanged();
    }

    private void OnConfigItemChanged(object? sender, PropertyChangedEventArgs e) => OnConfigChanged();

    private void OnOwnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null) return;
        if (e.PropertyName == nameof(PreviewIsRedacted))
        {
            OnPropertyChanged(nameof(PreviewNote));
            return;
        }
        if (e.PropertyName is nameof(IsSubmitting) or nameof(IsTemplateBusy))
        {
            OnPropertyChanged(nameof(CanEditTemplates));
            RecomputeCanSubmit();
        }
        if (e.PropertyName == nameof(PreviewModeIndex))
            OnPropertyChanged(nameof(PreviewRunMode));
        if (e.PropertyName == nameof(PreviewShowFreeText))
            UpdatePreview();
        if (InputProperties.Contains(e.PropertyName))
            OnConfigChanged();
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsBusy))
            RecomputeCanSubmit();
    }

    private void OnConfigChanged()
    {
        if (_initializing || _disposed || _suppressConfigEvents) return;
        if (!_suppressDirty) _formDirty = true;
        _forceBlockSubmit = false;
        ValidateNow();
        UpdatePreview();
    }

    // ---------------- 资源加载 / 镜像搜索 ----------------

    private void LoadResourcesFromShell()
    {
        _allImages = _shell.Images.ToList();
        UpdateFilteredImages(ImageSearchText);

        var networks = _shell.Networks.Select(n => n.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();
        NetworkOptions.Clear();
        foreach (var n in networks) NetworkOptions.Add(n);
        // 保留当前选择（即使后端列表暂时没有它），让校验器给出“网络不存在”的可操作错误，
        // 而不是静默清空后落到引擎默认网络。
        if (!string.IsNullOrWhiteSpace(SelectedNetwork) && !NetworkOptions.Contains(SelectedNetwork))
            NetworkOptions.Add(SelectedNetwork);

        var volumes = _shell.Volumes.Select(v => v.Name).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal).ToList();
        VolumeOptions.Clear();
        foreach (var v in volumes) VolumeOptions.Add(v);
        if (SelectedVolumeToAdd is not null && !VolumeOptions.Contains(SelectedVolumeToAdd)) SelectedVolumeToAdd = null;

        if (SelectedImage is not null)
        {
            var current = _allImages.FirstOrDefault(i =>
                string.Equals(i.BusinessKey, SelectedImage.BusinessKey, StringComparison.Ordinal));
            if (current is null)
            {
                SelectedImage = null;
                _imageSelectionInvalid = true;
            }
            else SelectedImage = current;
        }
        UpdateImageHint();
    }

    private void UpdateFilteredImages(string? query)
    {
        var q = (query ?? "").Trim();
        var matches = string.IsNullOrEmpty(q)
            ? _allImages
            : _allImages.Where(i =>
                i.ChoiceLabel.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Reference.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Repository.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Tag.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.SourceLabel.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Id.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        FilteredImages.Clear();
        foreach (var image in matches) FilteredImages.Add(image);
    }

    partial void OnImageSearchTextChanged(string value)
    {
        UpdateFilteredImages(value);
        if (_suppressImageText || _initializing || _suppressConfigEvents) return;
        ResolveImageText(value);
    }

    private void ResolveImageText(string value)
    {
        var text = value.Trim();
        _imageSelectionInvalid = false;
        _templateImageIssue = "";
        _pendingTemplateImage = null;
        if (SelectedImage is not null &&
            string.Equals(SelectedImage.Reference, text, StringComparison.Ordinal))
        {
            UpdateImageHint();
            return;
        }
        SelectedImage = null;
        if (text.Length == 0)
        {
            UpdateImageHint();
            return;
        }
        var exact = _allImages.Where(i => string.Equals(i.Reference, text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1)
            SelectedImage = exact[0];
        else if (exact.Count > 1)
            _imageSelectionInvalid = true;
        UpdateImageHint();
    }

    public void SelectImage(ImageInfo image)
    {
        ArgumentNullException.ThrowIfNull(image);
        _templateImageIssue = "";
        _pendingTemplateImage = null;
        _suppressImageText = true;
        try
        {
            SelectedImage = image;
            ImageSearchText = image.Reference;
        }
        finally { _suppressImageText = false; }
        _imageSelectionInvalid = false;
        UpdateFilteredImages(image.Reference);
        UpdateImageHint();
        if (!_initializing) OnConfigChanged();
    }

    private void UpdateImageHint()
    {
        if (!string.IsNullOrEmpty(_templateImageIssue))
        {
            ImageHint = "模板镜像需要重新确认：" + _templateImageIssue;
            return;
        }
        if (SelectedImage is { } image)
        {
            ImageHint = $"{image.SourceDetail} · {(image.IsRunnable ? "可以直接创建容器" : image.RunUnavailableReason)}";
            return;
        }
        var text = ImageSearchText.Trim();
        if (text.Length == 0)
        {
            ImageHint = "请选择镜像或输入完整引用。";
            return;
        }
        var sameRef = _allImages.Count(i => string.Equals(i.Reference, text, StringComparison.OrdinalIgnoreCase));
        if (sameRef > 1)
            ImageHint = "存在多个来源的同名镜像，请从下拉列表明确选择来源。";
        else
            ImageHint = "手动引用（按 CLI 默认会话处理）：未核对本地镜像内容身份，创建时由引擎按引用/拉取策略解析。";
    }

    [RelayCommand]
    private async Task RefreshResourcesAsync()
    {
        if (IsSubmitting || _shell.IsBusy) return;
        var (imageFailed, imageError, errors) = await RefreshResourcesCoreAsync();
        LoadResourcesFromShell();
        RetryPendingTemplateImageResolution(imageFailed, imageError);
        OperationMessage = errors.Count == 0 ? "资源列表已刷新。" : "部分资源刷新失败：" + string.Join("；", errors);
        OperationSeverity = errors.Count == 0 ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        IsOperationMessageOpen = true;
        // 刷新资源不应把表单标记为“有未保存输入”，也不应解除结果待确认的提交锁。
        if (!_initializing && !_disposed)
        {
            ValidateNow();
            UpdatePreview();
        }
    }

    private async Task<(bool ImageFailed, string ImageError, List<string> Errors)> RefreshResourcesCoreAsync()
    {
        var errors = new List<string>();
        var imageFailed = false;
        var imageError = "";
        try { await _shell.RefreshImagesAsync(); }
        catch (Exception ex) { imageFailed = true; imageError = ex.Message; errors.Add($"镜像：{ex.Message}"); }
        try { await _shell.RefreshNetworksAsync(); } catch (Exception ex) { errors.Add($"网络：{ex.Message}"); }
        try { await _shell.RefreshVolumesAsync(); } catch (Exception ex) { errors.Add($"卷：{ex.Message}"); }
        try { await _shell.RefreshContainersAsync(); } catch (Exception ex) { errors.Add($"容器：{ex.Message}"); }
        return (imageFailed, imageError, errors);
    }

    // ---------------- 配置模板保存 / 加载 / 管理 ----------------

    [RelayCommand]
    private void OpenTemplatePanel()
    {
        if (IsSubmitting) return;
        IsTemplatePanelOpen = true;
        ReloadTemplatesCore(clearMessage: true);
    }

    [RelayCommand]
    private void CloseTemplatePanel()
    {
        IsTemplatePanelOpen = false;
        IsLoadReplaceConfirmOpen = false;
        IsDeleteConfirmOpen = false;
        IsRenameOpen = false;
        _pendingLoadTemplate = null;
        _pendingDeleteTemplate = null;
        _renamingTemplate = null;
        RenameTemplateError = "";
    }

    private void ReloadTemplatesCore(bool clearMessage = true)
    {
        var load = _templateStore.LoadAll();
        Templates.Clear();
        foreach (var template in load.Templates) Templates.Add(template);
        TemplateLoadIssues = load.Issues.Count == 0
            ? ""
            : "有模板文件无法读取（已跳过，未覆盖原文件）：\n" +
              string.Join("\n", load.Issues.Select(i =>
                  string.IsNullOrWhiteSpace(i.FileName) ? i.Message : $"{i.FileName}：{i.Message}"));
        if (clearMessage)
        {
            TemplateMessage = "";
            TemplateNameError = "";
            RenameTemplateError = "";
        }
    }

    private ContainerTemplate BuildTemplateFromForm(string name, bool includeFreeText)
    {
        var options = BuildOptions();
        var imageSnapshot = options.Image is not null
            ? ContainerTemplateImageSnapshot.FromImage(options.Image)
            : string.IsNullOrWhiteSpace(options.ImageReference)
                ? null
                : ManualImageSnapshot(options.ImageReference);
        return new ContainerTemplate
        {
            SchemaVersion = ContainerTemplateSchemaMigrator.CurrentVersion,
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            Image = imageSnapshot,
            ContainerName = options.ContainerName,
            Hostname = options.Hostname,
            WorkingDirectory = options.WorkingDirectory,
            User = options.User,
            Command = includeFreeText ? options.Command : "",
            CommandArguments = includeFreeText ? options.CommandArguments.ToList() : new(),
            Entrypoint = includeFreeText ? options.Entrypoint : "",
            Network = options.Network,
            NetworkAliases = options.NetworkAliases.ToList(),
            StaticIPv4 = options.StaticIPv4,
            PortMappings = options.PortMappings.Select(p => new ContainerTemplatePortMapping
            {
                HostAddress = p.HostAddress,
                HostPort = p.HostPort,
                ContainerPort = p.ContainerPort,
                Protocol = p.Protocol,
            }).ToList(),
            PublishAllExposedPorts = options.PublishAllExposedPorts,
            VolumeMappings = options.VolumeMappings.Select(v => new ContainerTemplateVolumeMapping
            {
                Kind = v.Kind,
                Source = v.Source,
                Target = v.Target,
                ReadOnly = v.ReadOnly,
            }).ToList(),
            TmpfsMounts = options.TmpfsMounts.ToList(),
            // 永不写入环境变量值：只保存键名与敏感标记。
            EnvironmentKeys = options.EnvironmentVariables
                .Where(e => !string.IsNullOrWhiteSpace(e.Key))
                .Select(e => new ContainerTemplateEnvironmentKey
                {
                    Key = e.Key.Trim(),
                    IsSensitive = e.IsSensitive,
                })
                .ToList(),
            EnvironmentFile = options.EnvironmentFile,
            Labels = includeFreeText ? options.Labels.ToList() : new(),
            CpuLimit = options.CpuLimit,
            MemoryAmount = MemoryAmount.Trim(),
            MemoryUnit = NormalizeUiUnit(MemoryUnit, "M"),
            ShmAmount = ShmAmount.Trim(),
            ShmUnit = NormalizeUiUnit(ShmUnit, "M"),
            GpuDevices = options.GpuDevices,
            DnsServers = options.DnsServers.ToList(),
            RestartPolicy = RestartPolicyToString(options.RestartPolicy),
            RestartMaxRetries = options.RestartMaxRetries,
            StopTimeout = options.StopTimeout,
            AutoRemove = options.AutoRemove,
            PullPolicy = PullPolicyToString(options.PullPolicy),
            HealthCheckCommand = includeFreeText ? options.HealthCheckCommand : "",
            HealthInterval = includeFreeText ? options.HealthInterval : "",
            HealthTimeout = includeFreeText ? options.HealthTimeout : "",
            HealthRetries = includeFreeText ? options.HealthRetries : "",
            HealthStartPeriod = includeFreeText ? options.HealthStartPeriod : "",
            DisableHealthCheck = options.DisableHealthCheck,
            IncludeFreeText = includeFreeText,
        };
    }

    private static ContainerTemplateImageSnapshot ManualImageSnapshot(string reference)
    {
        var (repo, tag) = ImageIdentity.SplitReference(reference);
        return new ContainerTemplateImageSnapshot
        {
            Reference = reference.Trim(),
            Repository = repo,
            Tag = tag,
            SourceKind = ImageSourceKind.CliDefaultSession,
            Session = "default",
            Id = "",
            Digest = "",
        };
    }

    private static string NormalizeUiUnit(string? unit, string fallback) =>
        string.Equals(unit?.Trim(), "G", StringComparison.OrdinalIgnoreCase) ? "G" : fallback;

    private static string RestartPolicyToString(ContainerRestartPolicy policy) => policy switch
    {
        ContainerRestartPolicy.OnFailure => "on-failure",
        ContainerRestartPolicy.Always => "always",
        ContainerRestartPolicy.UnlessStopped => "unless-stopped",
        _ => "no",
    };

    private static string PullPolicyToString(ContainerPullPolicy policy) => policy switch
    {
        ContainerPullPolicy.Always => "always",
        ContainerPullPolicy.Never => "never",
        _ => "missing",
    };

    [RelayCommand]
    private void SaveCurrentAsTemplate()
    {
        if (IsSubmitting || IsTemplateBusy) return;
        TemplateMessage = "";
        var nameError = ContainerTemplateNameValidator.ValidateBasic(NewTemplateName, out var normalizedName);
        if (nameError.Length > 0)
        {
            TemplateNameError = nameError;
            return;
        }
        var imageRef = SelectedImage?.Reference ?? ImageSearchText.Trim();
        if (string.IsNullOrWhiteSpace(imageRef))
        {
            TemplateNameError = "请先选择镜像或填写镜像引用，再保存为模板。";
            return;
        }
        var template = BuildTemplateFromForm(normalizedName, IncludeFreeTextInTemplate);
        var result = _templateStore.Create(template);
        if (!result.Success || result.Template is null)
        {
            TemplateNameError = result.Error;
            return;
        }
        TemplateNameError = "";
        NewTemplateName = "";
        ReloadTemplatesCore(clearMessage: false);
        TemplateMessage = IncludeFreeTextInTemplate
            ? $"已保存模板「{result.Template.Name}」。环境变量仅保存键名（值未保存）；命令/参数/Entrypoint/标签/健康检查配置已按本次选择包含。"
            : $"已保存模板「{result.Template.Name}」。环境变量仅保存键名（值未保存）；命令/参数/Entrypoint/标签/健康检查配置未保存。";
    }

    public void BeginRename(ContainerTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (IsSubmitting || IsTemplateBusy) return;
        _renamingTemplate = template;
        RenamingTemplateName = template.Name;
        RenameTemplateName = template.Name;
        RenameTemplateError = "";
        IsRenameOpen = true;
        IsDeleteConfirmOpen = false;
        IsLoadReplaceConfirmOpen = false;
    }

    [RelayCommand]
    private void ConfirmRename()
    {
        if (_renamingTemplate is null) return;
        var result = _templateStore.Rename(_renamingTemplate.Id, RenameTemplateName);
        if (!result.Success || result.Template is null)
        {
            RenameTemplateError = result.Error;
            return;
        }
        var newName = result.Template.Name;
        IsRenameOpen = false;
        _renamingTemplate = null;
        RenameTemplateError = "";
        ReloadTemplatesCore(clearMessage: false);
        TemplateMessage = $"模板已重命名为「{newName}」。";
    }

    [RelayCommand]
    private void CancelRename()
    {
        IsRenameOpen = false;
        _renamingTemplate = null;
        RenameTemplateError = "";
    }

    public void RequestDelete(ContainerTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (IsSubmitting || IsTemplateBusy) return;
        _pendingDeleteTemplate = template;
        PendingDeleteTemplateName = template.Name;
        IsDeleteConfirmOpen = true;
        IsRenameOpen = false;
        IsLoadReplaceConfirmOpen = false;
    }

    [RelayCommand]
    private void ConfirmDelete()
    {
        if (_pendingDeleteTemplate is null) return;
        var name = _pendingDeleteTemplate.Name;
        var result = _templateStore.Delete(_pendingDeleteTemplate.Id);
        IsDeleteConfirmOpen = false;
        _pendingDeleteTemplate = null;
        if (!result.Success)
        {
            TemplateMessage = result.Error;
            return;
        }
        ReloadTemplatesCore(clearMessage: false);
        TemplateMessage = $"已删除模板「{name}」。";
    }

    [RelayCommand]
    private void CancelDelete()
    {
        IsDeleteConfirmOpen = false;
        _pendingDeleteTemplate = null;
    }

    public async Task RequestLoadTemplateAsync(ContainerTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (IsSubmitting || IsTemplateBusy) return;
        if (_formDirty)
        {
            _pendingLoadTemplate = template;
            PendingLoadTemplateName = template.Name;
            IsLoadReplaceConfirmOpen = true;
            IsDeleteConfirmOpen = false;
            IsRenameOpen = false;
            return;
        }
        await LoadTemplateCoreAsync(template);
    }

    [RelayCommand]
    private async Task ConfirmReplaceAndLoadAsync()
    {
        var pending = _pendingLoadTemplate;
        IsLoadReplaceConfirmOpen = false;
        _pendingLoadTemplate = null;
        if (pending is not null) await LoadTemplateCoreAsync(pending);
    }

    [RelayCommand]
    private void CancelReplaceAndLoad()
    {
        IsLoadReplaceConfirmOpen = false;
        _pendingLoadTemplate = null;
    }

    private async Task LoadTemplateCoreAsync(ContainerTemplate template)
    {
        if (IsSubmitting || IsTemplateBusy || _disposed) return;
        if (_shell.IsBusy)
        {
            TemplateMessage = "主窗口有另一项操作正在进行，请等待完成后再加载模板。";
            return;
        }
        IsTemplateBusy = true;
        TemplateMessage = "";
        try
        {
            var (imageFailed, imageError, refreshErrors) = await RefreshResourcesCoreAsync();
            if (_disposed) return;
            LoadResourcesFromShell();
            ApplyTemplate(template, imageFailed, imageError, refreshErrors);
            IsTemplatePanelOpen = false;
        }
        finally
        {
            IsTemplateBusy = false;
        }
    }

    private void ApplyTemplate(ContainerTemplate template, bool imageRefreshFailed, string imageError,
        List<string> refreshErrors)
    {
        _suppressConfigEvents = true;
        _suppressDirty = true;
        try
        {
            SelectedImage = null;
            _imageSelectionInvalid = false;
            _templateImageIssue = "";
            _pendingTemplateImage = template.Image;
            ImageSearchText = template.Image?.Reference ?? "";

            PortMappings.Clear();
            foreach (var port in template.PortMappings ?? new List<ContainerTemplatePortMapping>())
            {
                PortMappings.Add(new ContainerPortMapping
                {
                    HostAddress = port.HostAddress ?? "",
                    HostPort = port.HostPort ?? "",
                    ContainerPort = port.ContainerPort ?? "80",
                    Protocol = string.IsNullOrWhiteSpace(port.Protocol) ? "tcp" : port.Protocol,
                });
            }
            VolumeMappings.Clear();
            foreach (var mount in template.VolumeMappings ?? new List<ContainerTemplateVolumeMapping>())
            {
                VolumeMappings.Add(new ContainerVolumeMapping
                {
                    Kind = string.IsNullOrWhiteSpace(mount.Kind) ? ContainerVolumeMapping.NamedVolumeKind : mount.Kind,
                    Source = mount.Source ?? "",
                    Target = mount.Target ?? "",
                    ReadOnly = mount.ReadOnly,
                });
            }
            EnvironmentVariables.Clear();
            foreach (var env in template.EnvironmentKeys ?? new List<ContainerTemplateEnvironmentKey>())
            {
                if (string.IsNullOrWhiteSpace(env.Key)) continue;
                EnvironmentVariables.Add(new ContainerEnvironmentVariable
                {
                    Key = env.Key,
                    Value = "",
                    IsSensitive = env.IsSensitive,
                    // 模板不保存值：敏感行初始显示为空的可编辑框，便于重新输入；
                    // 输入后可点击“隐藏”恢复遮罩，避免首字符输入时控件被折叠。
                    IsRevealed = env.IsSensitive,
                    RequiresValueEntry = true,
                    ValueEntryConfirmed = false,
                });
            }

            ContainerName = template.ContainerName ?? "";
            Hostname = template.Hostname ?? "";
            WorkingDirectory = template.WorkingDirectory ?? "";
            User = template.User ?? "";
            var includeFreeText = template.IncludeFreeText;
            Command = includeFreeText ? (template.Command ?? "") : "";
            CommandArgumentsText = includeFreeText
                ? string.Join("\n", template.CommandArguments ?? new List<string>())
                : "";
            Entrypoint = includeFreeText ? (template.Entrypoint ?? "") : "";
            var templateNetwork = template.Network?.Trim() ?? "";
            if (templateNetwork.Length > 0 && !NetworkOptions.Contains(templateNetwork))
                NetworkOptions.Add(templateNetwork);
            SelectedNetwork = templateNetwork.Length == 0 ? null : templateNetwork;
            NetworkAliasesText = string.Join("\n", template.NetworkAliases ?? new List<string>());
            StaticIPv4 = template.StaticIPv4 ?? "";
            PublishAllExposedPorts = template.PublishAllExposedPorts;
            TmpfsText = string.Join("\n", template.TmpfsMounts ?? new List<string>());
            EnvironmentFile = template.EnvironmentFile ?? "";
            LabelsText = includeFreeText ? string.Join("\n", template.Labels ?? new List<string>()) : "";
            CpuLimit = template.CpuLimit ?? "";
            MemoryAmount = template.MemoryAmount ?? "";
            MemoryUnit = NormalizeUiUnit(template.MemoryUnit, "M");
            ShmAmount = template.ShmAmount ?? "";
            ShmUnit = NormalizeUiUnit(template.ShmUnit, "M");
            GpuDevices = template.GpuDevices ?? "";
            DnsText = string.Join("\n", template.DnsServers ?? new List<string>());
            RestartPolicy = template.RestartPolicy is "on-failure" or "always" or "unless-stopped"
                ? template.RestartPolicy
                : "no";
            RestartMaxRetries = template.RestartMaxRetries ?? "";
            StopTimeout = template.StopTimeout ?? "";
            AutoRemove = template.AutoRemove;
            PullPolicy = template.PullPolicy is "always" or "never" ? template.PullPolicy : "missing";
            HealthCheckCommand = includeFreeText ? (template.HealthCheckCommand ?? "") : "";
            HealthInterval = includeFreeText ? (template.HealthInterval ?? "") : "";
            HealthTimeout = includeFreeText ? (template.HealthTimeout ?? "") : "";
            HealthRetries = includeFreeText ? (template.HealthRetries ?? "") : "";
            HealthStartPeriod = includeFreeText ? (template.HealthStartPeriod ?? "") : "";
            DisableHealthCheck = template.DisableHealthCheck;

            _templateExtraWarnings = BuildTemplateExtraWarnings(refreshErrors);
            var resolution = ContainerTemplateImageResolver.Resolve(
                template.Image, _allImages, imageRefreshFailed, imageError);
            ApplyImageResolution(resolution);

            _templateConfirmationRequired = true;
            _templateConfirmed = false;
            IsTemplateConfirmationOpen = true;
            TemplateConfirmationText =
                "模板已加载。请核对容器名称、固定宿主机端口、网络、卷、镜像与宿主机路径；确认后才会启用创建按钮。模板不会自动创建容器。";
            TemplateNotice = BuildTemplateNotice(template, resolution);
            IsTemplateNoticeOpen = true;
        }
        finally
        {
            _suppressConfigEvents = false;
            _suppressDirty = false;
            // 模板加载后的表单仍属于未保存的用户输入；再次加载其他模板前应确认替换。
            _formDirty = true;
        }
        UpdateFilteredImages(ImageSearchText);
        UpdateImageHint();
        ValidateNow();
        UpdatePreview();
    }

    private static string BuildTemplateExtraWarnings(IReadOnlyList<string> refreshErrors)
    {
        var others = refreshErrors
            .Where(e => !e.StartsWith("镜像：", StringComparison.Ordinal))
            .ToList();
        return others.Count == 0
            ? ""
            : "部分资源列表刷新失败：" + string.Join("；", others) +
              "。模板中的网络、卷、端口或路径可能尚未完成核对，请刷新资源后确认。";
    }

    private static string BuildTemplateNotice(ContainerTemplate template, ContainerTemplateImageResolution resolution)
    {
        var lines = new List<string>
        {
            $"已加载模板「{template.Name}」。请核对容器名称、固定宿主机端口、网络、卷与宿主机路径；点击“确认模板配置”后才能创建。",
        };
        if (template.EnvironmentKeys.Count > 0)
        {
            var keys = template.EnvironmentKeys.Select(e => e.Key).Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
            var shown = string.Join("、", keys.Take(6));
            lines.Add($"环境变量只保存了键名（{shown}{(keys.Count > 6 ? " 等" : "")}），值未保存；请逐项重新输入，留空请点击“使用空值”。");
        }
        lines.Add(template.IncludeFreeText
            ? "命令/参数/Entrypoint/标签/健康检查配置已按保存时选择包含在模板中。"
            : "命令/参数/Entrypoint/标签/健康检查配置默认未保存，请按需重新填写。");
        lines.Add("镜像复验：" + resolution.Message);
        return string.Join("\n", lines);
    }

    private void ApplyImageResolution(ContainerTemplateImageResolution resolution)
    {
        if (resolution.IsUsable && resolution.CurrentImage is { } current)
        {
            SelectedImage = current;
            ImageSearchText = current.Reference;
            _imageSelectionInvalid = false;
            _templateImageIssue = "";
            UpdateFilteredImages(current.Reference);
        }
        else
        {
            SelectedImage = null;
            _imageSelectionInvalid = false;
            _templateImageIssue = resolution.Message;
        }
        UpdateImageHint();
    }

    private void RetryPendingTemplateImageResolution(bool imageRefreshFailed, string imageError)
    {
        if (_pendingTemplateImage is null) return;
        var resolution = ContainerTemplateImageResolver.Resolve(
            _pendingTemplateImage, _allImages, imageRefreshFailed, imageError);
        _suppressConfigEvents = true;
        try { ApplyImageResolution(resolution); }
        finally { _suppressConfigEvents = false; }
        if (resolution.IsUsable && IsTemplateNoticeOpen)
            TemplateNotice += "\n镜像复验更新：" + resolution.Message;
        ValidateNow();
        UpdatePreview();
    }

    [RelayCommand]
    private void ConfirmTemplateConfiguration()
    {
        if (IsSubmitting || IsTemplateBusy) return;
        _templateConfirmed = true;
        IsTemplateConfirmationOpen = false;
        ValidateNow();
    }

    // ---------------- 集合编辑命令 ----------------

    [RelayCommand]
    private void AddPort()
    {
        PortMappings.Add(new ContainerPortMapping { HostAddress = "127.0.0.1", HostPort = "8080", ContainerPort = "80", Protocol = "tcp" });
    }

    public void RemovePort(ContainerPortMapping port) => PortMappings.Remove(port);

    [RelayCommand]
    private void AddNamedVolumeMount()
    {
        var name = SelectedVolumeToAdd?.Trim() ?? "";
        if (name.Length == 0)
        {
            OperationMessage = "请先在下拉列表选择一个已有命名卷。";
            OperationSeverity = InfoBarSeverity.Informational;
            IsOperationMessageOpen = true;
            return;
        }
        VolumeMappings.Add(new ContainerVolumeMapping
        {
            Kind = ContainerVolumeMapping.NamedVolumeKind, Source = name, Target = "/data", ReadOnly = false,
        });
    }

    [RelayCommand]
    private async Task AddDirectoryMountAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        if (OwnerHandle != IntPtr.Zero) InitializeWithWindow.Initialize(picker, OwnerHandle);
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;
        VolumeMappings.Add(new ContainerVolumeMapping
        {
            Kind = ContainerVolumeMapping.BindKind, Source = folder.Path, Target = "/data", ReadOnly = false,
        });
    }

    public void RemoveVolumeMount(ContainerVolumeMapping mount) => VolumeMappings.Remove(mount);

    [RelayCommand]
    private void AddEnvironmentVariable()
    {
        EnvironmentVariables.Add(new ContainerEnvironmentVariable { Key = "", Value = "", IsSensitive = false });
    }

    public void RemoveEnvironmentVariable(ContainerEnvironmentVariable variable) =>
        EnvironmentVariables.Remove(variable);

    [RelayCommand]
    private void ParseEnvironmentBatch()
    {
        EnvBatchError = "";
        var lines = NormalizeNewlines(EnvBatchText).Split('\n');
        var parsed = new List<(string Key, string Value)>();
        var errors = new List<string>();
        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (raw.TrimStart().StartsWith('#')) continue;
            var eq = raw.IndexOf('=');
            if (eq < 0)
            {
                errors.Add($"「{raw.Trim()}」不是 KEY=VALUE 形式");
                continue;
            }
            var key = raw[..eq].Trim();
            var value = raw[(eq + 1)..]; // 保留值中的等号与有效空格
            if (key.Length == 0) { errors.Add("存在空的变量名称"); continue; }
            parsed.Add((key, value));
        }
        if (errors.Count > 0)
        {
            EnvBatchError = "批量解析失败：" + string.Join("；", errors.Take(5));
            return;
        }
        foreach (var (key, value) in parsed)
            EnvironmentVariables.Add(new ContainerEnvironmentVariable { Key = key, Value = value, IsSensitive = false });
        EnvBatchText = "";
    }

    [RelayCommand]
    private async Task PickEnvironmentFileAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        if (OwnerHandle != IntPtr.Zero) InitializeWithWindow.Initialize(picker, OwnerHandle);
        var file = await picker.PickSingleFileAsync();
        if (file is not null) EnvironmentFile = file.Path;
    }

    [RelayCommand]
    private void GenerateContainerName() => ContainerName = "wslcui-" + Guid.NewGuid().ToString("N")[..8];

    // ---------------- 选项构建 / 校验 / 预览 ----------------

    internal ContainerCreateOptions BuildOptions()
    {
        _labelParseError = null;
        var imageRef = SelectedImage?.Reference ?? ImageSearchText.Trim();
        var (labels, labelError) = LabelParser.Parse(LabelsText);
        if (labelError is not null) _labelParseError = labelError;

        var options = new ContainerCreateOptions
        {
            Image = SelectedImage,
            ImageIdentity = SelectedImage?.Identity ?? (imageRef.Length > 0 ? ImageIdentity.ManualCli(imageRef) : null),
            ImageReference = imageRef,
            ContainerName = ContainerName.Trim(),
            Hostname = Hostname.Trim(),
            WorkingDirectory = WorkingDirectory.Trim(),
            User = User.Trim(),
            Command = Command.Trim(),
            CommandArguments = NormalizeNewlines(CommandArgumentsText).Split('\n')
                .Where(line => line.Length > 0).ToList(),
            Entrypoint = Entrypoint.Trim(),
            Network = SelectedNetwork?.Trim() ?? "",
            NetworkAliases = SplitLines(NetworkAliasesText),
            StaticIPv4 = StaticIPv4.Trim(),
            PortMappings = PortMappings.Select(p => new ContainerPortMapping
            {
                HostAddress = p.HostAddress, HostPort = p.HostPort, ContainerPort = p.ContainerPort, Protocol = p.Protocol,
            }).ToList(),
            PublishAllExposedPorts = PublishAllExposedPorts,
            VolumeMappings = VolumeMappings.Select(v => new ContainerVolumeMapping
            {
                Kind = v.Kind, Source = v.Source, Target = v.Target, ReadOnly = v.ReadOnly,
            }).ToList(),
            TmpfsMounts = SplitLines(TmpfsText),
            EnvironmentVariables = EnvironmentVariables.Select(e => new ContainerEnvironmentVariable
            {
                Key = e.Key, Value = e.Value, IsSensitive = e.IsSensitive,
            }).ToList(),
            EnvironmentFile = EnvironmentFile.Trim(),
            Labels = labels.ToList(),
            CpuLimit = CpuLimit.Trim(),
            MemoryLimit = string.IsNullOrWhiteSpace(MemoryAmount) ? "" : MemoryAmount.Trim() + MemoryUnit,
            ShmSize = string.IsNullOrWhiteSpace(ShmAmount) ? "" : ShmAmount.Trim() + ShmUnit,
            GpuDevices = GpuDevices.Trim(),
            DnsServers = SplitLines(DnsText),
            RestartPolicy = ParseRestartPolicy(RestartPolicy),
            RestartMaxRetries = RestartMaxRetries.Trim(),
            StopTimeout = StopTimeout.Trim(),
            AutoRemove = AutoRemove,
            PullPolicy = PullPolicy.Trim().ToLowerInvariant() switch
            {
                "always" => ContainerPullPolicy.Always,
                "never" => ContainerPullPolicy.Never,
                _ => ContainerPullPolicy.Missing,
            },
            HealthCheckCommand = HealthCheckCommand.Trim(),
            HealthInterval = HealthInterval.Trim(),
            HealthTimeout = HealthTimeout.Trim(),
            HealthRetries = HealthRetries.Trim(),
            HealthStartPeriod = HealthStartPeriod.Trim(),
            DisableHealthCheck = DisableHealthCheck,
        };
        return options;
    }

    private static List<string> SplitLines(string? text) =>
        NormalizeNewlines(text).Split('\n')
            .Select(line => line.Trim()).Where(line => line.Length > 0).ToList();

    // WinUI TextBox 可能把换行规范成单独的 '\r'（UIA SetValue 与真实按键均可能）。
    private static string NormalizeNewlines(string? text) =>
        (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

    private static ContainerRestartPolicy ParseRestartPolicy(string? value) =>
        (value ?? "").Trim().ToLowerInvariant() switch
        {
            "on-failure" => ContainerRestartPolicy.OnFailure,
            "always" => ContainerRestartPolicy.Always,
            "unless-stopped" => ContainerRestartPolicy.UnlessStopped,
            _ => ContainerRestartPolicy.No,
        };

    private void ValidateNow()
    {
        if (_initializing) return;
        var options = BuildOptions();
        _currentOptions = options;
        var occupiedPorts = _shell.Containers
            .Where(c => c.IsRunning)
            .SelectMany(c => EndpointParser.Parse(c.Ports, c.Name))
            .Select(e => e.HostPort)
            .Distinct()
            .ToList();
        var validation = ContainerOptionsValidator.Validate(
            options,
            _shell.Containers.Select(c => c.Name).ToList(),
            _shell.Networks.Select(n => n.Name).ToList(),
            _shell.Volumes.Select(v => v.Name).ToList(),
            occupiedPorts);

        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Add(string field, string message)
        {
            if (!groups.TryGetValue(field, out var list)) groups[field] = list = new List<string>();
            if (!list.Contains(message)) list.Add(message);
        }
        string GroupOf(string field) => field switch
        {
            "Image" => "Image",
            "Name" => "Name",
            "Hostname" or "WorkingDirectory" or "Entrypoint" => "Basic",
            "Ports" => "Ports",
            "Network" or "NetworkAliases" or "StaticIPv4" => "Network",
            "Mounts" => "Mounts",
            "Environment" or "EnvironmentFile" => "Environment",
            "Labels" => "Labels",
            "CpuLimit" or "MemoryLimit" or "ShmSize" or "GpuDevices" or "Dns" => "Resource",
            _ => "Advanced",
        };
        foreach (var issue in validation.Errors)
            Add(GroupOf(issue.Field), issue.Message);
        if (_imageSelectionInvalid && !groups.ContainsKey("Image"))
            Add("Image", "存在多个来源的同名镜像，请从下拉列表明确选择；或所选镜像已不在当前列表中。");
        if (!string.IsNullOrEmpty(_templateImageIssue))
            Add("Image", _templateImageIssue);
        if (!string.IsNullOrEmpty(_labelParseError))
            Add("Labels", _labelParseError);
        var unconfirmedEnvKeys = EnvironmentVariables
            .Where(e => e.RequiresValueEntry && !e.ValueEntryConfirmed)
            .Select(e => e.Key?.Trim() ?? "")
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (unconfirmedEnvKeys.Count > 0)
            Add("Environment",
                $"模板未保存环境变量值，请重新输入或点击“使用空值”确认：{string.Join("、", unconfirmedEnvKeys)}。");

        string Join(string key) => groups.TryGetValue(key, out var list) ? string.Join("；", list) : "";
        ImageError = Join("Image");
        NameError = Join("Name");
        BasicError = Join("Basic");
        PortError = Join("Ports");
        NetworkError = Join("Network");
        MountError = Join("Mounts");
        EnvError = Join("Environment");
        LabelsError = Join("Labels");
        ResourceError = Join("Resource");
        AdvancedError = Join("Advanced");
        ValidationSummary = string.Join("\n", new[]
        {
            ImageError, NameError, BasicError, PortError, NetworkError, MountError,
            EnvError, LabelsError, ResourceError, AdvancedError,
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var warningLines = validation.Warnings.Select(w => w.Message).ToList();
        if (!string.IsNullOrWhiteSpace(_templateExtraWarnings))
            warningLines.Insert(0, _templateExtraWarnings);
        WarningsSummary = string.Join("\n", warningLines);
        HasWarnings = warningLines.Count > 0;
        _lastValidationValid = validation.IsValid && !_imageSelectionInvalid &&
                               string.IsNullOrEmpty(_labelParseError) &&
                               string.IsNullOrEmpty(_templateImageIssue) &&
                               unconfirmedEnvKeys.Count == 0;
        RecomputeCanSubmit();
    }

    private void RecomputeCanSubmit()
    {
        CanSubmit = _lastValidationValid && !IsSubmitting && !_shell.IsBusy && !_forceBlockSubmit &&
                    !IsTemplateBusy && (!_templateConfirmationRequired || _templateConfirmed);
    }

    private void UpdatePreview()
    {
        var options = _currentOptions ?? BuildOptions();
        try
        {
            var plan = ContainerCommandBuilder.BuildPreview(options, PreviewRunMode, PreviewShowFreeText);
            PreviewText = plan.PreviewText;
            PreviewIsRedacted = plan.IsRedacted;
        }
        catch (ArgumentException)
        {
            PreviewText = "填写镜像引用后生成命令预览。";
            PreviewIsRedacted = false;
        }
    }

    // ---------------- 提交 / 取消 ----------------

    [RelayCommand]
    private Task CreateOnlyAsync() => SubmitAsync(false);

    [RelayCommand]
    private Task CreateAndStartAsync() => SubmitAsync(true);

    private async Task SubmitAsync(bool run)
    {
        if (_submitting || _disposed) return;
        ValidateNow();
        if (!CanSubmit || _currentOptions is not { } options) return;

        if (!_shell.TryBeginCreateOperation(out var ct))
        {
            OperationMessage = "主窗口有另一项操作正在进行，请等待完成后再提交。";
            OperationSeverity = InfoBarSeverity.Warning;
            IsOperationMessageOpen = true;
            return;
        }
        _shellBusyHeld = true;
        _submitting = true;
        _cancelRequested = false;
        IsSubmitting = true;
        OnPropertyChanged(nameof(CanCancel));
        RecomputeCanSubmit();
        OperationMessage = "";
        IsOperationMessageOpen = false;
        OperationStatus = run ? "正在创建并启动容器…" : "正在创建容器…";

        ContainerCreateResult? result = null;
        ContainerCreationRefreshReport? report = null;
        var warnings = new List<string>();
        var shouldClose = false;
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (!string.IsNullOrWhiteSpace(message) && !_disposed)
                    OperationStatus = message;
            });
            try
            {
                result = run
                    ? await _client.RunContainerAsync(options, progress, ct)
                    : await _client.CreateContainerAsync(options, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                result = new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.Canceled,
                    ImageReference = options.ImageReference,
                    Message = "已请求取消；正在重新查询资源，确认是否已创建容器。",
                    RequiresReconciliation = true,
                };
            }
            catch (Exception ex)
            {
                result = new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.OutcomeUnknown,
                    ImageReference = options.ImageReference,
                    Message = "创建过程发生异常，结果待确认；请刷新列表核实，不要立即重复提交。",
                    Error = ex.Message,
                    RequiresReconciliation = true,
                };
            }

            var needsRefresh = result.Created || result.RequiresReconciliation ||
                result.Outcome is ContainerCreateOutcome.Canceled or ContainerCreateOutcome.OutcomeUnknown;
            if (needsRefresh)
            {
                OperationStatus = "正在刷新受影响资源并定位容器…";
                try
                {
                    var expectContainer = result.Created ||
                        result.Outcome == ContainerCreateOutcome.OutcomeUnknown ||
                        result.RequiresReconciliation;
                    report = await _shell.RefreshAfterContainerCreationAsync(
                        result.ContainerId, expectContainer, CancellationToken.None);
                    warnings.AddRange(report.Warnings);
                }
                catch (Exception ex)
                {
                    warnings.Add($"刷新失败：{ex.Message}。请手动刷新核实。");
                }
            }

            var summary = BuildOutcomeMessage(result, report, warnings);
            var severity = result.Outcome is ContainerCreateOutcome.Failed or ContainerCreateOutcome.ValidationFailed
                ? InfoBarSeverity.Error
                : result.IsPartialSuccess || result.Outcome is ContainerCreateOutcome.Canceled or ContainerCreateOutcome.OutcomeUnknown ||
                  warnings.Count > 0 || !string.IsNullOrEmpty(result.Error)
                    ? InfoBarSeverity.Warning
                    : InfoBarSeverity.Success;
            OperationMessage = summary;
            OperationSeverity = severity;
            IsOperationMessageOpen = true;
            OperationStatus = result.Outcome switch
            {
                ContainerCreateOutcome.Succeeded => $"已创建并启动 {result.ContainerName}",
                ContainerCreateOutcome.CreatedOnly => $"已创建 {result.ContainerName}",
                ContainerCreateOutcome.CreatedButStartFailed => $"已创建 {result.ContainerName}，启动失败",
                ContainerCreateOutcome.StartedButExited => $"已启动 {result.ContainerName}，但已退出",
                ContainerCreateOutcome.Canceled => "已取消",
                ContainerCreateOutcome.OutcomeUnknown => "结果待确认",
                _ => "创建未完成",
            };
            _shell.Status = OperationStatus;
            _shell.InfoMessage = summary;
            _shell.InfoSeverity = severity;
            _shell.IsInfoBarOpen = true;

            shouldClose = result.Created && result.Outcome is not ContainerCreateOutcome.Failed
                and not ContainerCreateOutcome.ValidationFailed;
            if (!shouldClose &&
                (result.Outcome == ContainerCreateOutcome.OutcomeUnknown ||
                 (result.RequiresReconciliation && !result.Created)))
                _forceBlockSubmit = true;
        }
        finally
        {
            IsSubmitting = false;
            _submitting = false;
            _cancelRequested = false;
            OnPropertyChanged(nameof(CanCancel));
            if (_shellBusyHeld)
            {
                _shellBusyHeld = false;
                try { _shell.EndCreateOperation(); }
                catch (Exception ex) { AppLog.Error("释放创建操作忙碌状态失败", ex); }
            }
            ValidateNow();
            OperationFinished?.Invoke(this, EventArgs.Empty);
        }
        if (shouldClose)
            CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private static string BuildOutcomeMessage(
        ContainerCreateResult result, ContainerCreationRefreshReport? report, IReadOnlyList<string> warnings)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(result.Message);
        if (!string.IsNullOrWhiteSpace(result.Error))
            sb.Append("\n详情：").Append(result.Error);
        if (report?.Located == true)
            sb.Append($"\n已在容器页定位并选中「{report.ContainerName}」。");
        if (warnings.Count > 0)
            sb.Append('\n').Append(string.Join("\n", warnings.Distinct()));
        return sb.ToString();
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!IsSubmitting || _cancelRequested) return;
        _cancelRequested = true;
        OnPropertyChanged(nameof(CanCancel));
        OperationStatus = "已请求取消，正在等待并复核容器状态…";
        _shell.CancelCreateOperation();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shell.PropertyChanged -= OnShellPropertyChanged;
        PropertyChanged -= OnOwnPropertyChanged;
        PortMappings.CollectionChanged -= OnConfigCollectionChanged;
        VolumeMappings.CollectionChanged -= OnConfigCollectionChanged;
        EnvironmentVariables.CollectionChanged -= OnConfigCollectionChanged;
    }
}
