using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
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
public sealed class WslcSdkClient : IWslcClient, IImageSourceAwareClient, IContainerLogsClient, IContainerDiagnosticsClient, IDisposable
{
    private readonly string _storagePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "wslcUI", "session");

    private Session? _session;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lifetimeLock = new();
    private bool _disposed;

    public Task<bool> IsReadyAsync(CancellationToken ct = default)
    {
        // GetMissingComponents() returns IReadOnlyList<Component>; empty == ready.
        var missing = WslcService.GetMissingComponents();
        return Task.FromResult(missing.Count == 0);
    }

    private async Task<Session> GetSessionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_lifetimeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is not null) return _session;
        }

        await _gate.WaitAsync(ct);
        try
        {
            lock (_lifetimeLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ct.ThrowIfCancellationRequested();
                if (_session is not null) return _session;

                // SDK sessions have their own image namespace, separate from CLI.
                Directory.CreateDirectory(_storagePath);
                var settings = new SessionSettings("wslcUI", _storagePath)
                {
                    CpuCount = 2U,
                    MemorySizeInMB = 2048U,
                };

                var session = new Session(settings);
                session.Terminated += reason =>
                    System.Diagnostics.Debug.WriteLine($"[wslcUI] session terminated: {reason}");
                session.ProcessCrashed += info =>
                    System.Diagnostics.Debug.WriteLine($"[wslcUI] process crashed: {info.ProcessName} (pid {info.Pid})");
                session.Start();
                _session = session;
                return session;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // SDK gap → CLI bridge (see WslcCli.cs).
    public Task<IReadOnlyList<ContainerInfo>> ListContainersAsync(CancellationToken ct = default) =>
        WslcCli.ListContainersAsync(ct);

    public async Task<IReadOnlyList<UiImageInfo>> ListImagesAsync(CancellationToken ct = default) =>
        (await ListImagesDetailedAsync(ct)).Images;

    /// <summary>
    /// 分别查询 SDK Session 与 CLI 默认会话，绝不按短 ID 合并。单个来源失败时
    /// 保留另一来源的结果并返回来源警告；两个来源都失败才上抛错误。
    /// </summary>
    public async Task<ImageListResult> ListImagesDetailedAsync(CancellationToken ct = default)
    {
        return await CollectImagesAsync(
            GetSessionAsync,
            session => session.GetImages(),
            WslcCli.ListImagesAsync,
            ToUiImages, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 可测试的来源合并核心：两个命名空间独立查询、独立失败，永不按短 ID 去重。
    /// </summary>
    internal static async Task<ImageListResult> CollectImagesAsync<TSession>(
        Func<CancellationToken, Task<TSession>> getSession,
        Func<TSession, IReadOnlyList<Microsoft.WSL.Containers.ImageInfo>> getSdkImages,
        Func<CancellationToken, Task<IReadOnlyList<UiImageInfo>>> getCliImages,
        Func<IReadOnlyList<Microsoft.WSL.Containers.ImageInfo>, List<UiImageInfo>> convertSdk,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var images = new List<UiImageInfo>();
        var warnings = new List<ImageSourceWarning>();
        Exception? sdkError = null;
        Exception? cliError = null;

        try
        {
            var session = await getSession(ct);
            ct.ThrowIfCancellationRequested();
            images.AddRange(convertSdk(getSdkImages(session)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            sdkError = ex;
            warnings.Add(new ImageSourceWarning(ImageSourceKind.SdkSession, "wslcUI",
                $"SDK 会话镜像查询失败：{ex.Message}"));
        }

        try
        {
            images.AddRange(await getCliImages(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            cliError = ex;
            warnings.Add(new ImageSourceWarning(ImageSourceKind.CliDefaultSession, "default",
                $"CLI 默认会话镜像查询失败：{ex.Message}"));
        }

        if (sdkError is not null && cliError is not null)
            throw new InvalidOperationException(
                $"两个镜像来源均不可用。SDK：{sdkError.Message}；CLI：{cliError.Message}", cliError);

        return new ImageListResult { Images = images, Warnings = warnings };
    }

    private static List<UiImageInfo> ToUiImages(IReadOnlyList<Microsoft.WSL.Containers.ImageInfo> sdkImages)
    {
        var result = new List<UiImageInfo>();
        foreach (var img in sdkImages)
        {
            var (repo, tag) = SplitName(img.Name);
            var hex = ToHex(img.Sha256);
            result.Add(new UiImageInfo
            {
                Id = hex,
                Repository = repo,
                Tag = tag,
                Size = FormatBytes(img.Size),
                Digest = string.IsNullOrEmpty(hex) ? "" : "sha256:" + hex,
                SourceKind = ImageSourceKind.SdkSession,
                Session = "wslcUI",
            });
        }
        return result;
    }

    /// <summary>
    /// v1.6.0 方案 A：普通用户的默认拉取统一走 CLI 默认会话，使拉取结果
    /// 直接可被 GUI 的持久化容器创建流程使用。保留真实流式输出与取消时
    /// 终止 CLI 进程树的能力（取消后仍需重新查询确认最终状态）。
    /// </summary>
    public Task PullImageAsync(
        string reference,
        IProgress<(string Status, long Current, long Total)>? progress = null,
        CancellationToken ct = default) =>
        WslcCli.PullImageAsync(reference, progress, ct);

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
    /// Removes an image only after both unmerged namespaces have been checked.
    /// This reference-only API cannot bind a selection to an immutable identity;
    /// either store can change after the checks and before the actual deletion.
    /// </summary>
    public Task DeleteImageAsync(string reference, CancellationToken ct = default) =>
        DeleteImageAsync(reference, GetSessionAsync,
            session => session.GetImages().Select(i => i.Name).ToList(),
            WslcCli.ListImageReferencesStrictAsync,
            (session, name) => session.DeleteImage(name), WslcCli.DeleteImageAsync, ct);

    /// <summary>
    /// 来源感知的镜像删除。CLI 来源只操作默认会话；SDK 来源只在 SDK Session 内
    /// 精确匹配完整 ID/摘要/引用后删除，绝不跨命名空间回退。
    /// </summary>
    public async Task DeleteImageAsync(UiImageInfo image, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.SourceKind == ImageSourceKind.Unknown)
        {
            await DeleteImageAsync(image.Reference, ct);
            return;
        }
        ct.ThrowIfCancellationRequested();
        if (image.SourceKind == ImageSourceKind.CliDefaultSession)
        {
            await WslcCli.VerifyCliImageIdentityAsync(image, ct);
            ct.ThrowIfCancellationRequested();
            await WslcCli.DeleteImageAsync(image.Reference, ct);
            return;
        }
        if (image.SourceKind != ImageSourceKind.SdkSession)
            throw new InvalidOperationException("镜像来源未知，已拒绝删除。");

        var session = await GetSessionAsync(ct);
        ct.ThrowIfCancellationRequested();
        var matches = ToUiImages(session.GetImages())
            .Where(candidate => image.Identity.MatchesStrict(candidate)).ToList();
        if (matches.Count != 1)
            throw new InvalidOperationException("SDK 会话中找不到与所选身份一致的唯一镜像，已拒绝删除。");
        ct.ThrowIfCancellationRequested();
        var actualName = matches[0].Reference;
        try
        {
            session.DeleteImage(actualName);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            throw new InvalidOperationException($"删除会话镜像失败: {ex.Message}", ex);
        }
    }

    // Delegates exercise the same routing path without starting either backend.
    internal static async Task DeleteImageAsync<TSession>(
        string reference, Func<CancellationToken, Task<TSession>> getSession,
        Func<TSession, IReadOnlyList<string>> getSessionImages,
        Func<CancellationToken, Task<IReadOnlyList<string>>> getCliImages,
        Action<TSession, string> deleteSessionImage,
        Func<string, CancellationToken, Task> deleteCli, CancellationToken ct)
        where TSession : class
    {
        var (session, sdkMatches, cliMatches) = await InspectImageNamespacesAsync(
            reference, getSession, getSessionImages, getCliImages, ct);
        if (sdkMatches.Count + cliMatches.Count != 1)
            throw new InvalidOperationException("镜像引用不存在或在命名空间中有歧义，已拒绝删除。");

        var actualName = sdkMatches.Count == 1 ? sdkMatches[0] : cliMatches[0];
        // Ignore-case and registry alias matching detects conflicts, but must not
        // route a differently displayed row to the wrong namespace on its own.
        EnsureSameDisplayedReference(reference, actualName);
        ct.ThrowIfCancellationRequested();
        if (sdkMatches.Count == 1)
        {
            // DeleteImage is synchronous: after it starts cancellation cannot
            // establish that the SDK has stopped or undo a completed deletion.
            try
            {
                deleteSessionImage(session, actualName);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                // e.g. 0x80070020: the image is referenced by a running container.
                throw new InvalidOperationException($"删除会话镜像失败: {ex.Message}", ex);
            }
            return;
        }

        await deleteCli(reference, ct);
    }

    private static async Task<(TSession Session, List<string> SdkMatches, List<string> CliMatches)>
        InspectImageNamespacesAsync<TSession>(string reference,
            Func<CancellationToken, Task<TSession>> getSession,
            Func<TSession, IReadOnlyList<string>> getSessionImages,
            Func<CancellationToken, Task<IReadOnlyList<string>>> getCliImages,
            CancellationToken ct, bool entireSdkRepository = false) where TSession : class
    {
        ct.ThrowIfCancellationRequested();
        var key = CanonicalImageReference(reference);
        var session = await getSession(ct)
            ?? throw new InvalidOperationException("无法检查会话镜像，已拒绝操作。");
        ct.ThrowIfCancellationRequested();
        var sdkNames = getSessionImages(session)
            ?? throw new InvalidOperationException("无法检查会话镜像列表，已拒绝操作。");
        ct.ThrowIfCancellationRequested();
        // Evaluate all names (including ones hidden by the UI's ID merge).
        var sdkMatches = MatchingReferences(sdkNames, key, entireSdkRepository);
        ct.ThrowIfCancellationRequested();
        var cliNames = await getCliImages(ct)
            ?? throw new InvalidOperationException("无法检查 CLI 镜像列表，已拒绝操作。");
        ct.ThrowIfCancellationRequested();
        var cliMatches = MatchingReferences(cliNames, key);
        ct.ThrowIfCancellationRequested();
        return (session, sdkMatches, cliMatches);
    }

    private static List<string> MatchingReferences(IReadOnlyList<string> names, string key, bool entireRepository = false)
    {
        var matches = new List<string>();
        foreach (var name in names)
        {
            var candidate = CanonicalImageReference(name);
            var expected = key;
            if (entireRepository)
            {
                candidate = candidate[..candidate.LastIndexOf(':')];
                expected = expected[..expected.LastIndexOf(':')];
            }
            if (string.Equals(candidate, expected, StringComparison.OrdinalIgnoreCase))
                matches.Add(name);
        }
        return matches;
    }

    private static void EnsureSameDisplayedReference(string requested, string actual)
    {
        var (requestedRepo, requestedTag) = SplitName(requested);
        var (actualRepo, actualTag) = SplitName(actual);
        if (!string.Equals(requestedRepo + ":" + requestedTag, actualRepo + ":" + actualTag,
                StringComparison.Ordinal))
            throw new InvalidOperationException("镜像名称与所选引用不一致，已拒绝操作。");
    }

    // Conservative subset of named references. Reject digests, dangling rows,
    // abbreviations and malformed names instead of guessing. Docker Hub's
    // familiar aliases and implicit latest are treated as possible collisions.
    internal static string CanonicalImageReference(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 384 || name.Contains("...", StringComparison.Ordinal))
            throw new InvalidOperationException("无法可靠识别镜像引用，已拒绝操作。");
        var (repo, tag) = SplitName(name);
        if (repo.Length == 0 || repo.Length > 255 ||
            !Regex.IsMatch(tag, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("无法可靠识别镜像引用，已拒绝操作。");
        var parts = repo.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var isRegistry = i == 0 && parts.Length > 1 &&
                (parts[0].Contains('.') || parts[0].Contains(':') ||
                 parts[0].Equals("localhost", StringComparison.OrdinalIgnoreCase));
            var pattern = isRegistry ? @"\A[A-Za-z0-9]+(?:[.-][A-Za-z0-9]+)*(?::[0-9]+)?\z"
                : @"\A[A-Za-z0-9]+(?:[._-]+[A-Za-z0-9]+)*\z";
            if (!Regex.IsMatch(parts[i], pattern, RegexOptions.CultureInvariant))
                throw new InvalidOperationException("无法可靠识别镜像引用，已拒绝操作。");
        }

        // Bare hexadecimal names and sha256:<hex> can also be interpreted as IDs.
        if ((parts.Length == 1 && Regex.IsMatch(repo, @"\A[0-9a-fA-F]{12,64}\z") && !name.Contains(':')) ||
            (repo.Equals("sha256", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(tag, @"\A[0-9a-fA-F]{12,64}\z")))
            throw new InvalidOperationException("镜像 ID 不能用作引用路由，已拒绝操作。");

        var firstIsRegistry = parts.Length > 1 &&
            (parts[0].Contains('.') || parts[0].Contains(':') ||
             parts[0].Equals("localhost", StringComparison.OrdinalIgnoreCase));
        if (!firstIsRegistry) repo = "docker.io/" + (parts.Length == 1 ? "library/" : "") + repo;
        else if (parts[0].Equals("index.docker.io", StringComparison.OrdinalIgnoreCase) ||
                 parts[0].Equals("registry-1.docker.io", StringComparison.OrdinalIgnoreCase))
            repo = "docker.io/" + string.Join("/", parts.Skip(1));
        if (repo.StartsWith("docker.io/", StringComparison.OrdinalIgnoreCase) &&
            repo.IndexOf('/', "docker.io/".Length) < 0)
            repo = "docker.io/library/" + repo["docker.io/".Length..];
        return repo + ":" + tag;
    }

    // ---- image build (no SDK projection for Dockerfile builds → CLI bridge) ----
    public Task BuildImageAsync(
        string contextDir, string tag, IProgress<string>? progress = null, CancellationToken ct = default) =>
        WslcCli.BuildImageAsync(contextDir, tag, progress, ct);

    public Task<string> GetLogsAsync(string name, CancellationToken ct = default) =>
        WslcCli.GetLogsAsync(name, ct);

    // v1.8.0 日志能力（SDK 3.1.0 仍无 logs 投影，走 CLI 结构化参数/流式进程）。
    public Task<ContainerLogReadResult> GetContainerLogsAsync(
        ContainerLogQuery query, CancellationToken ct = default) =>
        WslcCli.GetContainerLogsAsync(query, ct);

    public IAsyncEnumerable<ContainerLogStreamEvent> FollowContainerLogsAsync(
        ContainerLogQuery query, CancellationToken ct = default) =>
        WslcCli.FollowContainerLogsAsync(query, ct);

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

    public Task<ContainerInspectSnapshot> InspectContainerDetailsAsync(
        string containerId, CancellationToken ct = default) =>
        WslcCli.InspectContainerDetailsAsync(containerId, ct);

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

    // ---- 镜像 push/tag/save/load/import（CLI bridge）----
    // CLI operates on a separate namespace. Push/tag check the unmerged SDK
    // list as well as the CLI list, but cannot eliminate reference-only races.
    public Task PushImageAsync(
        string reference,
        bool allTags = false,
        bool quiet = false,
        IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        ExecuteCliImageOperationAsync(reference, allTags, GetSessionAsync,
            session => session.GetImages().Select(i => i.Name).ToList(),
            WslcCli.ListImageReferencesStrictAsync,
            (name, token) => WslcCli.PushImageAsync(name, allTags, quiet, progress, token), ct);

    public async Task PushImageAsync(
        UiImageInfo image, bool allTags = false, bool quiet = false,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.SourceKind == ImageSourceKind.Unknown)
        {
            await PushImageAsync(image.Reference, allTags, quiet, progress, ct);
            return;
        }
        if (image.SourceKind != ImageSourceKind.CliDefaultSession)
            throw new InvalidOperationException("SDK 会话镜像不能直接推送到 CLI 默认会话；请先在默认会话重新拉取。");
        await WslcCli.VerifyCliImageIdentityAsync(image, ct);
        ct.ThrowIfCancellationRequested();
        await WslcCli.PushImageAsync(image.Reference, allTags, quiet, progress, ct);
    }

    public Task TagImageAsync(string source, string target, CancellationToken ct = default) =>
        ExecuteCliImageOperationAsync(source, false, GetSessionAsync,
            session => session.GetImages().Select(i => i.Name).ToList(),
            WslcCli.ListImageReferencesStrictAsync,
            (name, token) => WslcCli.TagImageAsync(name, target, token), ct);

    public async Task TagImageAsync(UiImageInfo source, string target, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.SourceKind == ImageSourceKind.Unknown)
        {
            await TagImageAsync(source.Reference, target, ct);
            return;
        }
        if (source.SourceKind != ImageSourceKind.CliDefaultSession)
            throw new InvalidOperationException("SDK 会话镜像不能直接在 CLI 默认会话打标签；请先在默认会话重新拉取。");
        await WslcCli.VerifyCliImageIdentityAsync(source, ct);
        ct.ThrowIfCancellationRequested();
        await WslcCli.TagImageAsync(source.Reference, target, ct);
    }

    public Task<ContainerCreateResult> CreateContainerAsync(
        ContainerCreateOptions options, CancellationToken ct = default) =>
        WslcCli.CreateContainerAsync(options, ct);

    public Task<ContainerCreateResult> RunContainerAsync(
        ContainerCreateOptions options, IProgress<string>? progress = null, CancellationToken ct = default) =>
        WslcCli.RunContainerAsync(options, progress, ct);

    internal static async Task ExecuteCliImageOperationAsync<TSession>(
        string reference, bool allTags, Func<CancellationToken, Task<TSession>> getSession,
        Func<TSession, IReadOnlyList<string>> getSessionImages,
        Func<CancellationToken, Task<IReadOnlyList<string>>> getCliImages,
        Func<string, CancellationToken, Task> operation, CancellationToken ct)
        where TSession : class
    {
        var (_, sdkMatches, cliMatches) = await InspectImageNamespacesAsync(
            reference, getSession, getSessionImages, getCliImages, ct, allTags);
        if (sdkMatches.Count != 0 || cliMatches.Count != 1)
            throw new InvalidOperationException("镜像引用不存在或与会话镜像有歧义，已拒绝 CLI 操作。");
        EnsureSameDisplayedReference(reference, cliMatches[0]);
        ct.ThrowIfCancellationRequested();
        await operation(reference, ct);
    }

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
        Session? terminate = null;
        lock (_lifetimeLock)
        {
            if (_disposed) return;
            _disposed = true;
            terminate = _session;
            _session = null;
        }
        if (terminate is not null)
            try { terminate.Terminate(); } catch { /* best effort */ }
        // Waiters may still be using the semaphores; do not dispose them here.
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
