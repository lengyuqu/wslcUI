using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// In-memory backend for UI development without WSL installed. Swap it in
/// App.xaml.cs to design the XAML/ViewModel flow offline.
/// </summary>
public sealed class FakeWslcClient : IWslcClient
{
    // Keep each fixture's identity stable across list, stats, sampling and events.
    private const string WebContainerId = "0f1e2d3c4b5a6789abcdef0123456789abcdef0123456789abcdef0123456789";
    private const string DbContainerId = "1a2b3c4d5e6f7890abcdef0123456789abcdef0123456789abcdef0123456789";

    private static string ResolveContainerName(string reference)
    {
        // Like the UI's identity matching, accept unambiguous ID prefixes of at least 12 characters.
        if (reference is { Length: >= 12 })
        {
            if (WebContainerId.StartsWith(reference, StringComparison.OrdinalIgnoreCase)) return "web";
            if (DbContainerId.StartsWith(reference, StringComparison.OrdinalIgnoreCase)) return "db";
        }
        return reference;
    }

    public Task<bool> IsReadyAsync(CancellationToken ct = default) => Task.FromResult(true);

    public Task<IReadOnlyList<ContainerInfo>> ListContainersAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ContainerInfo>>(new List<ContainerInfo>
        {
            new() { Id = WebContainerId, Name = "web", Image = "nginx:latest", Status = "Running" },
            new() { Id = DbContainerId, Name = "db", Image = "redis:latest", Status = "Stopped" },
        });

    public Task<IReadOnlyList<ImageInfo>> ListImagesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ImageInfo>>(new List<ImageInfo>
        {
            new() { Repository = "nginx", Tag = "latest", Size = "187 MB" },
            new() { Repository = "alpine", Tag = "latest", Size = "7.3 MB" },
        });

    public Task PullImageAsync(
        string reference,
        IProgress<(string Status, long Current, long Total)>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report((reference, 100, 100));
        return Task.CompletedTask;
    }

    public Task<string> RunAndCaptureAsync(string image, string[] command, CancellationToken ct = default) =>
        Task.FromResult($"fake output from {image}: {string.Join(' ', command)}");

    public Task StartAsync(string name, CancellationToken ct = default) => Task.CompletedTask;

    public Task StopAsync(string name, CancellationToken ct = default) => Task.CompletedTask;

    public Task RestartAsync(string name, CancellationToken ct = default) => Task.CompletedTask;

    public Task DeleteContainerAsync(string name, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task DeleteImageAsync(string reference, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task BuildImageAsync(
        string contextDir, string tag, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        progress?.Report($"[fake] 从 {contextDir} 构建镜像 {tag} …");
        progress?.Report("[fake] STEP 1/5 : 解析 Dockerfile");
        progress?.Report("[fake] STEP 3/5 : 拉取基础镜像");
        progress?.Report($"[fake] STEP 5/5 : 成功标记 {tag}");
        return Task.CompletedTask;
    }

    public Task<string> GetLogsAsync(string name, CancellationToken ct = default) =>
        Task.FromResult($"[fake logs] container {ResolveContainerName(name)} is running…");

    public Task<IReadOnlyList<StatInfo>> GetStatsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StatInfo>>(new List<StatInfo>
        {
            new() { ContainerId = WebContainerId, Container = "web", Cpu = "0.52%", Mem = "14.2MiB / 2GiB", MemPercent = "0.69%", NetIo = "1.2kB / 0B", BlockIo = "0B / 0B", Pids = "12" },
            new() { ContainerId = DbContainerId, Container = "db", Cpu = "2.31%", Mem = "48.7MiB / 2GiB", MemPercent = "2.38%", NetIo = "3.4kB / 1.1kB", BlockIo = "2.0MB / 0B", Pids = "21" },
        });

    public Task<IReadOnlyList<StatInfo>> GetStatsSnapshotAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StatInfo>>(new List<StatInfo>
        {
            new() { ContainerId = WebContainerId, Container = "web", Cpu = "0.52%", Mem = "14.2MiB / 2GiB", MemPercent = "0.69%",
                    NetIo = "1.2kB / 0B", BlockIo = "0B / 0B", Pids = "12",
                    CpuPercent = 0.52, MemUsedBytes = 14889779, HasNumbers = true },
            new() { ContainerId = DbContainerId, Container = "db", Cpu = "2.31%", Mem = "48.7MiB / 2GiB", MemPercent = "2.38%",
                    NetIo = "3.4kB / 1.1kB", BlockIo = "2.0MB / 0B", Pids = "21",
                    CpuPercent = 2.31, MemUsedBytes = 51060327, HasNumbers = true },
        });

    public Task<IReadOnlyList<NetworkInfo>> ListNetworksAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<NetworkInfo>>(new List<NetworkInfo>
        {
            new() { Name = "bridge", Driver = "bridge", Scope = "local" },
            new() { Name = "wslcUI-net", Driver = "bridge", Scope = "local" },
        });

    public Task CreateNetworkAsync(string name, IEnumerable<string>? labels = null, CancellationToken ct = default) => Task.CompletedTask;

    public Task RemoveNetworkAsync(string name, CancellationToken ct = default) => Task.CompletedTask;

    public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<VolumeInfo>>(new List<VolumeInfo>
        {
            new() { Name = "data-vol", Driver = "guest" },
            new() { Name = "cache-vol", Driver = "vhd" },
        });

    public Task CreateVolumeAsync(string name, IEnumerable<string>? labels = null, CancellationToken ct = default) => Task.CompletedTask;

    public Task RemoveVolumeAsync(string name, CancellationToken ct = default) => Task.CompletedTask;

    public Task<IReadOnlyList<ContainerMount>> InspectContainerAsync(string name, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ContainerMount>>(ResolveContainerName(name) switch
        {
            "web" => new List<ContainerMount>
            {
                new() { Name = "web-data", Destination = "/usr/share/nginx/html",
                        Source = "web-data", Type = "volume", ReadWrite = true },
            },
            "db" => new List<ContainerMount>
            {
                // 双卷覆盖多挂载显示 + RO 徽章
                new() { Name = "redis-data", Destination = "/data",
                        Source = "redis-data", Type = "volume", ReadWrite = true },
                new() { Name = "", Destination = "/etc/redis/conf.d",
                        Source = "/Users/me/cfg/redis", Type = "bind", ReadWrite = false },
            },
            _ => Array.Empty<ContainerMount>(),
        });

    // ---- prune（离线开发用：回显一段与真实 CLI 同形状的输出）----
    public Task<string> PruneContainersAsync(CancellationToken ct = default) =>
        Task.FromResult("Deleted Containers:\n0f1e2d3c4b5a\n\nTotal reclaimed space: 0B\n");

    public Task<string> PruneImagesAsync(bool all, CancellationToken ct = default) =>
        Task.FromResult(all
            ? "Deleted Images:\nuntagged: nginx:latest\n\nTotal reclaimed space: 187MB\n"
            : "Total reclaimed space: 0B\n");

    public Task<string> PruneNetworksAsync(CancellationToken ct = default) =>
        Task.FromResult("Deleted Networks:\nwslcUI-net\n");

    public Task<string> PruneVolumesAsync(CancellationToken ct = default) =>
        Task.FromResult("Deleted Volumes:\ncache-vol\n");

    // ---- 容器内文件系统（离线开发用假树）----
    public Task<IReadOnlyList<ContainerFileEntry>> ListDirectoryAsync(
        string container, string path, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ContainerFileEntry>>(path switch
        {
            "/" => new List<ContainerFileEntry>
            {
                new() { Name = "etc", Kind = ContainerFileKind.Directory, Permissions = "drwxr-xr-x",
                        Owner = "root", Group = "root", SizeBytes = 4096, Modified = "Jun 13 16:38" },
                new() { Name = "usr", Kind = ContainerFileKind.Directory, Permissions = "drwxr-xr-x",
                        Owner = "root", Group = "root", SizeBytes = 4096, Modified = "Jun 13 16:38" },
                new() { Name = "etc-link", Kind = ContainerFileKind.Link, Permissions = "lrwxrwxrwx",
                        Owner = "root", Group = "root", SizeBytes = 4, Modified = "Oct 1 16:44",
                        LinkTarget = "/etc" },
                new() { Name = "name with space.txt", Kind = ContainerFileKind.File,
                        Permissions = "-rw-r--r--", Owner = "root", Group = "root",
                        SizeBytes = 3, Modified = "Oct 1 16:44" },
            },
            _ => new List<ContainerFileEntry>
            {
                new() { Name = "alpine-release", Kind = ContainerFileKind.File,
                        Permissions = "-rw-r--r--", Owner = "root", Group = "root",
                        SizeBytes = 7, Modified = "Jun 13 15:17" },
                new() { Name = "apk", Kind = ContainerFileKind.Directory, Permissions = "drwxr-xr-x",
                        Owner = "root", Group = "root", SizeBytes = 4096, Modified = "Jun 13 16:38" },
            },
        });

    public Task CopyFromContainerAsync(
        string container, string containerPath, string localPath, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task CopyToContainerAsync(
        string container, string localPath, string containerPath, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task DeletePathAsync(string container, string path, CancellationToken ct = default) =>
        Task.CompletedTask;

    // ---- 镜像 push/tag/save/load/import（离线假实现）----
    public Task PushImageAsync(
        string reference,
        bool allTags = false,
        bool quiet = false,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        // 与真机一致的进度流形态，让 UI 在离线开发时也能验证滚动日志区。
        progress?.Report($"[fake] 正在推送 {reference}{(allTags ? "（含全部标签）" : "")} …");
        progress?.Report("[fake] 推送完成");
        return Task.CompletedTask;
    }

    public Task TagImageAsync(string source, string target, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<string> SaveImagesAsync(
        IReadOnlyList<string> references, string outputPath, CancellationToken ct = default) =>
        Task.FromResult($"[fake] 已导出 {references.Count} 个镜像到 {outputPath}");

    public Task<string> LoadImagesAsync(
        string inputPath, bool quiet = false, CancellationToken ct = default) =>
        Task.FromResult($"已加载映像: nginx:latest\n已加载映像: alpine:latest");

    public Task<string> ImportImageAsync(
        string filePath, string? reference = null, CancellationToken ct = default) =>
        Task.FromResult("5444d31e953a");

    // ---- registry 登录（离线假实现）----
    // 假实现**不回显也不存储**密码：离线开发同样不该养成把凭据写进日志的习惯。
    public Task RegistryLoginAsync(
        string? server, string? username, string password, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task RegistryLogoutAsync(string? server = null, CancellationToken ct = default) =>
        Task.CompletedTask;

    // ---- 容器导出 / 强杀 ----
    public Task ExportContainerAsync(
        string container, string outputPath, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task KillContainerAsync(
        string container, string? signal = null, CancellationToken ct = default) =>
        Task.CompletedTask;

    // ---- 网络接入 / 断开 ----
    public Task ConnectNetworkAsync(
        string network, string container, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task DisconnectNetworkAsync(
        string network, string container, CancellationToken ct = default) =>
        Task.CompletedTask;

    // ---- 系统信息（离线假数据）----
    public Task<SystemInfo> GetSystemInfoAsync(CancellationToken ct = default) =>
        Task.FromResult(new SystemInfo
        {
            WslVersion = "3.0.1.0",
            KernelVersion = "6.18.40.1-1",
            Direct3DVersion = "1.611.1-81528511",
            DxCoreVersion = "10.0.26100.1-240331-1435.ge-release",
            WindowsVersion = "10.0.26300.9550",
            SettingsFile = @"C:\Users\demo\AppData\Local\wslc\settings.yaml",
            SessionManagerVersion = "3.0.1",
            SessionCount = 1,
            Sessions = new List<WslcSessionInfo>
            {
                new() { Id = "1", CreatorPid = 36352, DisplayName = "wslcui-fake-Administrator" },
            },
        });

    // ---- 事件流历史回读（离线开发用：回显几行与真实 CLI 同形状的事件）----
    // 真实 `wslc events` 永不自行退出，实现是「逐行读 + 空闲即止」；这里直接给结果。
    public Task<IReadOnlyList<ContainerEvent>> ListEventsAsync(
        string? since, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ContainerEvent>>(new List<ContainerEvent>
        {
            new()
            {
                Timestamp = DateTimeOffset.Now.AddSeconds(-30),
                Category = "container", Action = "create", ObjectId = WebContainerId,
                Name = "web", Image = "nginx:latest", Details = "image=nginx:latest, name=web",
                Fields = new Dictionary<string, string> { ["image"] = "nginx:latest", ["name"] = "web" },
            },
            new()
            {
                Timestamp = DateTimeOffset.Now.AddSeconds(-20),
                Category = "container", Action = "start", ObjectId = WebContainerId,
                Name = "web", Image = "nginx:latest", Details = "image=nginx:latest, name=web",
                Fields = new Dictionary<string, string> { ["image"] = "nginx:latest", ["name"] = "web" },
            },
            new()
            {
                Timestamp = DateTimeOffset.Now.AddSeconds(-10),
                Category = "container", Action = "stop", ObjectId = WebContainerId,
                Name = "web", Image = "nginx:latest", Details = "exitCode=137, image=nginx:latest, name=web",
                Fields = new Dictionary<string, string>
                {
                    ["exitCode"] = "137", ["image"] = "nginx:latest", ["name"] = "web",
                },
            },
        });
}
