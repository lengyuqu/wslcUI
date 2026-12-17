using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.WSL.Containers;
using wslcUI.Models;

// Disambiguate the SDK's ImageInfo / NetworkInfo from wslcUI.Models.*
// (SDK 3.1.0 added Microsoft.WSL.Containers.NetworkInfo; 3.0.x had only ImageInfo).
using UiImageInfo = wslcUI.Models.ImageInfo;
using UiNetworkInfo = wslcUI.Models.NetworkInfo;

namespace wslcUI.Services;

/// <summary>
/// Real backend driving wslc via the Microsoft.WSL.Containers 3.0.1 SDK.
///
/// Coverage (verified against https://wsl.dev/api-reference/csharp/):
///   - IsReadyAsync        ← WslcService.GetMissingComponents()
///   - ListImagesAsync     ← Session.GetImages()               (pure SDK)
///   - PullImageAsync      ← Session.PullImageAsync()         (pure SDK)
///   - RunAndCaptureAsync  ← Session.CreateContainer() + Start (pure SDK)
///
/// SDK GAPS in 3.0.1 (the C# projection does not expose these, see
/// wsl.dev/api-reference/csharp/known-gaps/): there is no
/// Session.GetContainers() and no Session.GetContainer(name). Those and a
/// few more operations are bridged through the `wslc` CLI in WslcCli.cs:
///   - ListContainersAsync  ← `wslc list -a`
///   - StartAsync(name)      ← `wslc start &lt;name&gt;`
///   - StopAsync(name)       ← `wslc stop &lt;name&gt;`
///   - RestartAsync(name)    ← `wslc restart &lt;name&gt;`（wslc 2.9.12+；SDK 无 C# 投影）
///   - DeleteContainerAsync  ← `wslc rm &lt;name&gt;`
///   - DeleteImageAsync      ← Session.DeleteImage (session images, 2.9.9) / `wslc image rm` (CLI images)
///   - BuildImageAsync       ← `wslc build -t &lt;tag&gt; &lt;context&gt;`
///   - GetLogsAsync(name)   ← `wslc logs &lt;name&gt;`
///
/// Networks and volumes have NO C# projection at all, so every operation is
/// CLI-bridged (see WslcCli.cs):
///   - ListNetworksAsync    ← `wslc network ls`
///   - CreateNetworkAsync   ← `wslc network create &lt;name&gt;`
///   - RemoveNetworkAsync   ← `wslc network remove &lt;name&gt;`
///   - ListVolumesAsync     ← `wslc volume ls`
///   - CreateVolumeAsync    ← `wslc volume create &lt;name&gt;`
///   - RemoveVolumeAsync    ← `wslc volume remove &lt;name&gt;`
/// </summary>
public sealed class WslcSdkClient : IWslcClient, IDisposable
{
    private readonly string _storagePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "wslcUI", "session");

    private Session? _session;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task<bool> IsReadyAsync(CancellationToken ct = default)
    {
        // GetMissingComponents() returns IReadOnlyList<Component>; empty == ready.
        var missing = WslcService.GetMissingComponents();
        return Task.FromResult(missing.Count == 0);
    }

    private async Task<Session> GetSessionAsync(CancellationToken ct)
    {
        if (_session is not null)
            return _session;

        await _gate.WaitAsync(ct);
        try
        {
            if (_session is not null)
                return _session;

            // Session stores its own image namespace here (separate from the
            // wslc CLI's WSL2 rootfs). ListImagesAsync bridges via the CLI
            // AND merges with Session.GetImages() so the UI sees both.
            Directory.CreateDirectory(_storagePath);
            var settings = new SessionSettings("wslcUI", _storagePath)
            {
                CpuCount = 2U,
                MemorySizeInMB = 2048U,
            };

            var session = new Session(settings);
            // 2.9.9: surface session-level lifecycle events instead of
            // swallowing them silently.
            session.Terminated += reason =>
                System.Diagnostics.Debug.WriteLine($"[wslcUI] session terminated: {reason}");
            session.ProcessCrashed += info =>
                System.Diagnostics.Debug.WriteLine($"[wslcUI] process crashed: {info.ProcessName} (pid {info.Pid})");
            session.Start();
            _session = session;
            return session;
        }
        finally
        {
            _gate.Release();
        }
    }

    // SDK gap → CLI bridge (see WslcCli.cs).
    public Task<IReadOnlyList<ContainerInfo>> ListContainersAsync(CancellationToken ct = default) =>
        WslcCli.ListContainersAsync(ct);

    public async Task<IReadOnlyList<UiImageInfo>> ListImagesAsync(CancellationToken ct = default)
    {
        // Session.GetImages() sees only the Session's own storagePath (e.g. images
        // pulled by the SDK). `wslc images` sees the CLI's WSL2 rootfs. Merge both
        // so the UI shows the union, deduped by Id.
        var session = await GetSessionAsync(ct);
        var sdkImages = new List<UiImageInfo>();
        foreach (var img in session.GetImages())
        {
            var (repo, tag) = SplitName(img.Name);
            var hex = ToHex(img.Sha256);
            sdkImages.Add(new UiImageInfo
            {
                Id = hex,
                Repository = repo,
                Tag = tag,
                Size = FormatBytes(img.Size),
                // SDK 侧能拿到完整 sha256；CLI 侧只有短 IMAGE ID，Digest 留空。
                Digest = string.IsNullOrEmpty(hex) ? "" : "sha256:" + hex,
            });
        }

        var cliImages = await WslcCli.ListImagesAsync(ct);

        // SDK 给完整 64 位 sha256，CLI 只给 12 位短 ID —— 用短 ID 作键才能真正去重。
        static string ImageKey(string id) => id.Length > 12 ? id[..12] : id;

        var byId = new Dictionary<string, UiImageInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in sdkImages) byId[ImageKey(i.Id)] = i;
        foreach (var i in cliImages) byId.TryAdd(ImageKey(i.Id), i);
        return byId.Values.ToList();
    }

    public async Task PullImageAsync(
        string reference,
        IProgress<(string Status, long Current, long Total)>? progress = null,
        CancellationToken ct = default)
    {
        var session = await GetSessionAsync(ct);
        var pull = session.PullImageAsync(new PullImageOptions(reference));
        if (progress is not null)
        {
            pull.Progress = (_, p) => progress!.Report((p.Status.ToString(), (long)p.CurrentBytes, (long)p.TotalBytes));
        }
        await pull;
    }

    public async Task<string> RunAndCaptureAsync(string image, string[] command, CancellationToken ct = default)
    {
        var session = await GetSessionAsync(ct);

        var init = new ProcessSettings
        {
            CommandLine = new List<string>(command),
            OutputMode = ProcessOutputMode.Event,
        };

        var settings = new ContainerSettings(image) { InitProcess = init };

        using var container = session.CreateContainer(settings);

        var sb = new StringBuilder();
        var sbGate = new object();
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Append(byte[] data)
        {
            var text = Encoding.UTF8.GetString(data);
            lock (sbGate) sb.Append(text);
        }
        container.InitProcess.OutputReceived += data => Append(data.ToArray());
        container.InitProcess.ErrorReceived  += data => Append(data.ToArray());
        container.InitProcess.Exited        += code => tcs.TrySetResult(code);

        container.Start();
        try
        {
            await tcs.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // 取消时不能只抛异常：容器已经 Start，放着不管会在后台继续运行。
            // Stop 后不能 Start（2.9.9 限制），但 Delete(Force) 仍可用。
            try { container.Stop(Signal.SIGTERM, TimeSpan.FromSeconds(5)); } catch { /* best effort */ }
            try { container.Delete(DeleteContainerOption.Force); } catch { /* 清理失败不能盖住原取消异常 */ }
            throw;
        }
        container.Delete(DeleteContainerOption.Force);
        lock (sbGate) return sb.ToString();
    }

    // SDK gap → CLI bridge (see WslcCli.cs).
    public Task StartAsync(string name, CancellationToken ct = default) =>
        WslcCli.StartAsync(name, ct);

    public Task StopAsync(string name, CancellationToken ct = default) =>
        WslcCli.StopAsync(name, ct);

    public Task RestartAsync(string name, CancellationToken ct = default) =>
        WslcCli.RestartAsync(name, ct);

    // SDK gap → CLI bridge (see WslcCli.cs).
    public Task DeleteContainerAsync(string name, CancellationToken ct = default) =>
        WslcCli.DeleteContainerAsync(name, ct);

    /// <summary>
    /// Removes an image. Namespace-aware since SDK 2.9.9: images pulled through
    /// the SDK session live in the session's own storage (invisible to `wslc image
    /// rm`) and are deleted via <c>Session.DeleteImage</c>; everything else still
    /// goes through the CLI bridge.
    /// </summary>
    public async Task DeleteImageAsync(string reference, CancellationToken ct = default)
    {
        Session? session = null;
        try { session = await GetSessionAsync(ct); }
        catch { /* session unavailable; fall through to the CLI bridge */ }

        if (session is not null)
        {
            var sdkImage = session.GetImages().FirstOrDefault(i =>
                string.Equals(i.Name, reference, StringComparison.OrdinalIgnoreCase));
            if (sdkImage is not null)
            {
                try
                {
                    session.DeleteImage(reference);
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
                {
                    // e.g. 0x80070020: the image is referenced by a running container.
                    throw new InvalidOperationException($"删除会话镜像失败: {ex.Message}", ex);
                }
                return;
            }
        }

        await WslcCli.DeleteImageAsync(reference, ct);
    }

    // ---- image build (no SDK projection for Dockerfile builds → CLI bridge) ----
    public Task BuildImageAsync(
        string contextDir, string tag, IProgress<string>? progress = null, CancellationToken ct = default) =>
        WslcCli.BuildImageAsync(contextDir, tag, progress, ct);

    public Task<string> GetLogsAsync(string name, CancellationToken ct = default) =>
        WslcCli.GetLogsAsync(name, ct);

    // ---- stats (no SDK projection → CLI bridge, see WslcCli.cs) ----
    public Task<IReadOnlyList<StatInfo>> GetStatsAsync(CancellationToken ct = default) =>
        WslcCli.GetStatsAsync(ct);

    public Task<IReadOnlyList<StatInfo>> GetStatsSnapshotAsync(CancellationToken ct = default) =>
        WslcCli.GetStatsSnapshotAsync(ct);

    // ---- networks (no SDK projection → CLI bridge, see WslcCli.cs) ----
    public Task<IReadOnlyList<UiNetworkInfo>> ListNetworksAsync(CancellationToken ct = default) =>
        WslcCli.ListNetworksAsync(ct);
    public Task CreateNetworkAsync(string name, IEnumerable<string>? labels = null, CancellationToken ct = default) =>
        WslcCli.CreateNetworkAsync(name, labels, ct);
    public Task RemoveNetworkAsync(string name, CancellationToken ct = default) =>
        WslcCli.RemoveNetworkAsync(name, ct);

    // ---- volumes (no SDK projection → CLI bridge, see WslcCli.cs) ----
    public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default) =>
        WslcCli.ListVolumesAsync(ct);
    public Task CreateVolumeAsync(string name, IEnumerable<string>? labels = null, CancellationToken ct = default) =>
        WslcCli.CreateVolumeAsync(name, labels, ct);
    public Task RemoveVolumeAsync(string name, CancellationToken ct = default) =>
        WslcCli.RemoveVolumeAsync(name, ct);

    // ---- container inspect (CLI bridge: SDK 3.0.1 无 inspect 投影，wslc list -a 不带 Mounts) ----
    public Task<IReadOnlyList<ContainerMount>> InspectContainerAsync(string name, CancellationToken ct = default) =>
        WslcCli.InspectContainerAsync(name, ct);

    // ---- prune（SDK 3.0.1 无 prune 投影，四个全走 CLI）----
    // 注意：CLI prune 只作用于 **CLI 命名空间**（wslc 会话的 dockerd），
    // 拿不到 SDK 自己 storagePath 下的 session 资源 —— 与容器列举同源限制。
    public Task<string> PruneContainersAsync(CancellationToken ct = default) =>
        WslcCli.PruneContainersAsync(ct);

    public Task<string> PruneImagesAsync(bool all, CancellationToken ct = default) =>
        WslcCli.PruneImagesAsync(all, ct);

    public Task<string> PruneNetworksAsync(CancellationToken ct = default) =>
        WslcCli.PruneNetworksAsync(ct);

    public Task<string> PruneVolumesAsync(CancellationToken ct = default) =>
        WslcCli.PruneVolumesAsync(ct);

    // ---- 容器内文件系统（SDK 3.0.1 无文件系统投影，全走 CLI）----
    public Task<IReadOnlyList<ContainerFileEntry>> ListDirectoryAsync(
        string container, string path, CancellationToken ct = default) =>
        WslcCli.ListDirectoryAsync(container, path, ct);

    public Task CopyFromContainerAsync(
        string container, string containerPath, string localPath, CancellationToken ct = default) =>
        WslcCli.CopyFromContainerAsync(container, containerPath, localPath, ct);

    public Task CopyToContainerAsync(
        string container, string localPath, string containerDir, CancellationToken ct = default) =>
        WslcCli.CopyToContainerAsync(container, localPath, containerDir, ct);

    public Task DeletePathAsync(string container, string path, CancellationToken ct = default) =>
        WslcCli.DeletePathAsync(container, path, ct);

    // ---- 事件流历史回读（CLI bridge：SDK 3.0.1 无事件流投影）----
    // ⚠️ 不是一次性命令：`wslc events` 永不自行退出，实现是「逐行读 + 空闲即止」，
    // 详见 WslcCli.ListEventsAsync 的注释。持续监听走 EventStreamService（不进接口）。
    public Task<IReadOnlyList<ContainerEvent>> ListEventsAsync(
        string? since, CancellationToken ct = default) =>
        WslcCli.ListEventsAsync(since, ct);

    // ---- 镜像 push/tag/save/load/import（CLI bridge：SDK 3.0.1 无这些投影）----
    // ⚠️ 命名空间限制同 prune：CLI 只作用于 CLI 命名空间（wslc 会话的 dockerd），
    // 碰不到 SDK 自己 storagePath 下的 session 镜像。
    public Task PushImageAsync(
        string reference,
        bool allTags = false,
        bool quiet = false,
        IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        WslcCli.PushImageAsync(reference, allTags, quiet, progress, ct);

    public Task TagImageAsync(string source, string target, CancellationToken ct = default) =>
        WslcCli.TagImageAsync(source, target, ct);

    public Task<string> SaveImagesAsync(
        IReadOnlyList<string> references, string outputPath, CancellationToken ct = default) =>
        WslcCli.SaveImagesAsync(references, outputPath, ct);

    public Task<string> LoadImagesAsync(
        string inputPath, bool quiet = false, CancellationToken ct = default) =>
        WslcCli.LoadImagesAsync(inputPath, quiet, ct);

    public Task<string> ImportImageAsync(
        string filePath, string? reference = null, CancellationToken ct = default) =>
        WslcCli.ImportImageAsync(filePath, reference, ct);

    // ---- registry 登录（CLI bridge）----
    // 密码走 --password-stdin，绝不走 -p（命令行同机可见）。详见 WslcCli.RegistryLoginAsync。
    public Task RegistryLoginAsync(
        string? server, string? username, string password, CancellationToken ct = default) =>
        WslcCli.RegistryLoginAsync(server, username, password, ct);

    public Task RegistryLogoutAsync(string? server = null, CancellationToken ct = default) =>
        WslcCli.RegistryLogoutAsync(server, ct);

    // ---- 容器导出 / 强杀（CLI bridge）----
    public Task ExportContainerAsync(
        string container, string outputPath, CancellationToken ct = default) =>
        WslcCli.ExportContainerAsync(container, outputPath, ct);

    public Task KillContainerAsync(
        string container, string? signal = null, CancellationToken ct = default) =>
        WslcCli.KillContainerAsync(container, signal, ct);

    // ---- 网络接入 / 断开（CLI bridge）----
    public Task ConnectNetworkAsync(
        string network, string container, CancellationToken ct = default) =>
        WslcCli.ConnectNetworkAsync(network, container, ct);

    public Task DisconnectNetworkAsync(
        string network, string container, CancellationToken ct = default) =>
        WslcCli.DisconnectNetworkAsync(network, container, ct);

    // ---- 系统信息（CLI bridge：SDK 3.0.1 无「版本 / 会话」查询投影）----
    public Task<SystemInfo> GetSystemInfoAsync(CancellationToken ct = default) =>
        WslcCli.GetSystemInfoAsync(ct);

    public void Dispose()
    {
        try { _session?.Terminate(); } catch { /* best effort */ }
        _session = null;
        _gate.Dispose();
    }

    // ---- helpers ----

    private static (string Repo, string Tag) SplitName(string name)
    {
        // 只有「最后一个 / 之后的冒号」才是 tag 分隔符：
        // localhost:5000/app 是「带端口的仓库、默认 tag」，不是 repo=localhost、tag=5000/app。
        var slash = name.LastIndexOf('/');
        var i = name.LastIndexOf(':');
        return i > slash ? (name[..i], name[(i + 1)..]) : (name, "latest");
    }

    private static string FormatBytes(ulong bytes)
    {
        double v = bytes;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        var u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        // SizeParser / 维护页合计按不变文化解析：这里若用当前区域格式化，
        // 逗号小数区域会产出 "14,2 KB"，被解析器判为不可识别而静默漏算。
        return $"{v.ToString("0.##", CultureInfo.InvariantCulture)} {units[u]}";
    }

    private static string ToHex(Windows.Storage.Streams.IBuffer? buffer)
    {
        if (buffer is null) return "";
        var bytes = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(buffer);
        return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }
}
