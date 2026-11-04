using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using wslcUI.Models;
using wslcUI.Services;

namespace wslcUI.ViewModels;

/// <summary>
/// 容器内文件浏览窗口的 ViewModel（对标 Docker Desktop 的 Container File Explorer，
/// 是它的**子集**：浏览 / 上传 / 下载 / 删除；不含在线编辑）。
///
/// <para>
/// 确认对话框**不注入 <see cref="IDialogService"/>**：那个实现从 <c>App.MainWindow</c>
/// 取 XamlRoot，而本窗口是独立窗口，挂上去会弹到主窗口甚至静默失败。
/// 改由窗口在构造时设置 <see cref="ConfirmAsync"/>（用它自己的 <c>Content.XamlRoot</c>）。
/// </para>
/// </summary>
public partial class ContainerFilesViewModel : ObservableObject, IDisposable
{
    private readonly IWslcClient _client;
    private CancellationTokenSource? _opCts;
    private int _opSeq;

    public string ContainerName { get; }

    /// <summary>由窗口注入的确认回调（标题, 正文）→ 是否继续。null 时直接继续。</summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    /// <summary>已成功加载、当前列表所对应的目录（删除/上传/下载只认它）。</summary>
    [ObservableProperty] public partial string CurrentPath { get; set; } = "/";

    /// <summary>路径输入框的文本。与 <see cref="CurrentPath"/> 分开，避免「只打字未回车」
    /// 就把后续删除/上传的目标改到半截路径上。</summary>
    [ObservableProperty] public partial string PathInput { get; set; } = "/";
    [ObservableProperty] public partial ObservableCollection<ContainerFileEntry> Entries { get; set; } = new();
    [ObservableProperty] public partial ContainerFileEntry? SelectedEntry { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "就绪";
    [ObservableProperty] public partial bool HasEntries { get; set; }
    [ObservableProperty] public partial bool HasSelectedEntry { get; set; }
    [ObservableProperty] public partial bool CanGoUp { get; set; }
    [ObservableProperty] public partial string ErrorMessage { get; set; } = "";
    [ObservableProperty] public partial bool IsErrorOpen { get; set; }

    public ContainerFilesViewModel(IWslcClient client, string containerName)
    {
        _client = client;
        ContainerName = containerName;
        CanGoUp = ParentOf(CurrentPath) != CurrentPath;
    }

    private (CancellationToken Token, int Seq) BeginOp()
    {
        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = new CancellationTokenSource();
        return (_opCts.Token, ++_opSeq);
    }

    /// <summary>该序号是否仍是当前操作。旧操作不得再改任何 UI 状态。</summary>
    private bool IsCurrent(int seq) => seq == _opSeq;

    public void Dispose()
    {
        _opCts?.Cancel();
        _opCts?.Dispose();
        _opCts = null;
    }

    partial void OnSelectedEntryChanged(ContainerFileEntry? value) =>
        HasSelectedEntry = value is not null;

    /// <summary>加载指定目录。目录不存在时保留原路径并报错，不把 UI 卡在半路。</summary>
    private async Task LoadAsync(string path, string? successStatus = null)
    {
        var (ct, seq) = BeginOp();
        IsBusy = true;
        Status = $"读取 {path} …";
        try
        {
            var entries = await _client.ListDirectoryAsync(ContainerName, path, ct);
            if (!IsCurrent(seq)) return;
            CurrentPath = path;
            PathInput = path;
            CanGoUp = ParentOf(path) != path;
            Entries = new ObservableCollection<ContainerFileEntry>(entries);
            HasEntries = Entries.Count > 0;
            SelectedEntry = null;
            IsErrorOpen = false;
            Status = successStatus ?? $"{path} — {Entries.Count} 项";
        }
        catch (OperationCanceledException)
        {
            // 被新操作取代：保持沉默，别把「用户切目录」报成错误。
        }
        catch (Exception ex)
        {
            if (!IsCurrent(seq)) return;
            // 路径无效时不切换 CurrentPath（用户仍看到旧目录），只报错。
            ErrorMessage = ex.Message;
            IsErrorOpen = true;
            Status = "读取失败";
            HasEntries = Entries.Count > 0;
        }
        finally
        {
            if (IsCurrent(seq)) IsBusy = false;
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(CurrentPath);

    /// <summary>导航到用户手输的路径（无效路径由 <see cref="LoadAsync"/> 报错并保持原目录）。</summary>
    [RelayCommand]
    private Task NavigateAsync() => LoadAsync(NormalizeInputPath(PathInput));

    [RelayCommand]
    private Task GoUpAsync()
    {
        var parent = ParentOf(CurrentPath);
        return parent == CurrentPath ? Task.CompletedTask : LoadAsync(parent);
    }

    /// <summary>双击 / 回车：目录则进入；文件则无操作（下载由按钮触发）。</summary>
    [RelayCommand]
    private Task OpenSelectedAsync()
    {
        if (SelectedEntry is not { IsDirectory: true } dir) return Task.CompletedTask;
        return LoadAsync(Combine(CurrentPath, dir.Name));
    }

    /// <summary>删除选中项（递归、不可撤销 —— 调用前必然已过确认）。</summary>
    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedEntry is not { } entry) return;
        var target = Combine(CurrentPath, entry.Name);

        if (ConfirmAsync is not null &&
            !await ConfirmAsync("删除",
                $"确定删除「{target}」吗？\n\n" +
                (entry.IsDirectory ? "这是**目录**，其下所有内容会被递归删除。" : "该文件会被删除。") +
                "\n此操作不可撤销。"))
            return;

        var (ct, seq) = BeginOp();
        IsBusy = true;
        Status = $"删除 {target} …";
        try
        {
            await _client.DeletePathAsync(ContainerName, target, ct);
            if (!IsCurrent(seq)) return;
            await LoadAsync(CurrentPath, $"已删除 {entry.Name}");
        }
        catch (OperationCanceledException)
        {
            // 被新操作取代（切换目录/刷新），不报错。
        }
        catch (Exception ex)
        {
            if (!IsCurrent(seq)) return;
            ErrorMessage = ex.Message;
            IsErrorOpen = true;
            Status = "删除失败";
        }
        finally
        {
            // LoadAsync 已接管后续状态（它会推进序号），这里只兜底没走到 LoadAsync 的情况。
            if (IsCurrent(seq)) IsBusy = false;
        }
    }

    /// <summary>
    /// 把本地路径上传到**当前目录**。因为 wslc 的 `container cp` 不支持指定目标文件名
    /// （见 <c>WslcCli.CopyToContainerAsync</c> 注释），文件名沿用本地文件名。
    /// </summary>
    public async Task UploadAsync(IReadOnlyList<string> localPaths)
    {
        if (localPaths.Count == 0) return;
        // 目标目录在开始时固定：上传期间用户切目录不应把后续文件丢到新目录。
        var targetDir = CurrentPath;
        var (ct, seq) = BeginOp();
        IsBusy = true;
        Status = $"上传 {localPaths.Count} 项到 {targetDir} …";
        try
        {
            foreach (var local in localPaths)
                await _client.CopyToContainerAsync(ContainerName, local, targetDir, ct);
            if (!IsCurrent(seq)) return;
            await LoadAsync(CurrentPath, $"已上传 {localPaths.Count} 项到 {targetDir}");
        }
        catch (OperationCanceledException)
        {
            // 被新操作取代，不报错。
        }
        catch (Exception ex)
        {
            if (!IsCurrent(seq)) return;
            ErrorMessage = ex.Message;
            IsErrorOpen = true;
            Status = "上传失败";
        }
        finally
        {
            if (IsCurrent(seq)) IsBusy = false;
        }
    }

    /// <summary>把容器内一个条目下载到本地**文件**路径（目录会被 <c>container cp</c> 递归拷出）。</summary>
    public async Task DownloadAsync(ContainerFileEntry entry, string localPath)
    {
        // 源路径在开始时固定：下载期间切目录不应改到别的文件。
        var sourcePath = Combine(CurrentPath, entry.Name);
        var (ct, seq) = BeginOp();
        IsBusy = true;
        Status = $"下载 {entry.Name} …";
        try
        {
            await _client.CopyFromContainerAsync(ContainerName, sourcePath, localPath, ct);
            if (!IsCurrent(seq)) return;
            Status = $"已下载到 {localPath}";
            IsErrorOpen = false;
        }
        catch (OperationCanceledException)
        {
            // 被新操作取代，不报错。
        }
        catch (Exception ex)
        {
            if (!IsCurrent(seq)) return;
            ErrorMessage = ex.Message;
            IsErrorOpen = true;
            Status = "下载失败";
        }
        finally
        {
            if (IsCurrent(seq)) IsBusy = false;
        }
    }

    // ---------------- 纯路径函数（可单测，无 UI 依赖）----------------

    /// <summary>
    /// 父目录。根 <c>/</c> 的父目录是自己（<see cref="CanGoUp"/> 据此为 false）。
    /// 容忍尾斜杠：<c>/a/b/</c> → <c>/a</c>。
    /// </summary>
    internal static string ParentOf(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/") return "/";
        var p = path.TrimEnd('/');
        if (p.Length == 0) return "/";
        var slash = p.LastIndexOf('/');
        return slash <= 0 ? "/" : p[..slash];
    }

    /// <summary>拼接目录与名字，避免出现 <c>//</c> 或漏掉分隔符。</summary>
    internal static string Combine(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir)) return "/" + name;
        var d = dir.EndsWith('/') ? dir : dir + "/";
        return d + name;
    }

    /// <summary>
    /// 归一化用户手输的路径：去掉首尾空白、把连续斜杠压成一个、相对路径按根处理。
    /// 空串视为根。
    /// </summary>
    internal static string NormalizeInputPath(string? input)
    {
        var s = (input ?? "").Trim();
        if (s.Length == 0) return "/";
        if (!s.StartsWith('/')) s = "/" + s;
        while (s.Contains("//")) s = s.Replace("//", "/");
        if (s.Length == 1) return "/"; // 就是 "/"
        var trimmed = s.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }
}
