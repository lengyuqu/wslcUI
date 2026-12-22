using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// 容器创建/运行与 CLI 默认会话拉取。与 WslcCli.cs 分文件保存，避免继续扩大解析器文件；
/// 所有进程均通过 ProcessStartInfo.ArgumentList 逐参数执行，绝不拼命令行或经 shell 解析。
/// </summary>
internal static partial class WslcCli
{
    private static readonly Regex CidPattern = new(
        @"\A(?:sha256:)?[0-9a-fA-F]{12,64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ImageIdPattern = new(
        @"\A(?:sha256:)?[0-9a-fA-F]{12,64}\z", RegexOptions.CultureInvariant);

    private sealed class PullProgressAdapter(IProgress<(string Status, long Current, long Total)>? progress)
        : IProgress<string>
    {
        public void Report(string value)
        {
            if (progress is null) return;
            var line = (value ?? "").Trim();
            if (line.Length == 0) return;
            progress.Report((line, 0, 0));
        }
    }

    /// <summary>
    /// 拉取镜像到 CLI 默认会话。输出逐行回传，无法可靠解析百分比时保持不确定进度
    /// （Current=Total=0）；取消会尽力结束 wslc 进程树并等待回收。
    /// </summary>
    public static async Task PullImageAsync(
        string reference,
        IProgress<(string Status, long Current, long Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
            throw new ArgumentException("镜像引用不能为空。", nameof(reference));
        ct.ThrowIfCancellationRequested();
        EnsureExe();
        progress?.Report(("正在拉取", 0, 0));
        var psi = new ProcessStartInfo
        {
            FileName = ExePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("pull");
        psi.ArgumentList.Add(reference.Trim());
        await RunStreamingProcessAsync(psi, new PullProgressAdapter(progress), "wslc pull", ct).ConfigureAwait(false);
        progress?.Report(("拉取完成", 1, 1));
    }

    /// <summary>
    /// 严格解析带完整 ID/摘要的 CLI 镜像表。与展示解析器不同，未知表头/坏行一律拒绝，
    /// 因为身份复验不能把空列表或残缺行当作资源不存在/仍一致。
    /// </summary>
    internal static IReadOnlyList<ImageInfo> ParseImageRowsStrict(string output)
    {
        var lines = output.Split('\n');
        var headerSeen = false;
        var headerLine = "";
        var boundaries = Array.Empty<int>();
        var repoIdx = -1;
        var tagIdx = -1;
        var digestIdx = -1;
        var idIdx = -1;
        var sizeIdx = -1;
        var result = new List<ImageInfo>();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!headerSeen)
            {
                var b = ComputeColumnBoundaries(line);
                if (b is null || !HasImageCaptions(b, line))
                    throw new InvalidOperationException("无法可靠识别 CLI 镜像表头，已拒绝操作。");
                headerSeen = true;
                headerLine = line;
                boundaries = b;
                repoIdx = FindColumn(b, line, "存储库");
                if (repoIdx < 0) repoIdx = FindColumn(b, line, "REPOSITORY");
                tagIdx = FindColumn(b, line, "标记");
                if (tagIdx < 0) tagIdx = FindColumn(b, line, "TAG");
                digestIdx = FindColumn(b, line, "摘要");
                if (digestIdx < 0) digestIdx = FindColumn(b, line, "DIGEST");
                idIdx = FindColumn(b, line, "图像 ID");
                if (idIdx < 0) idIdx = FindColumn(b, line, "IMAGE ID");
                sizeIdx = FindColumn(b, line, "大小");
                if (sizeIdx < 0) sizeIdx = FindColumn(b, line, "SIZE");
                if (repoIdx < 0 || tagIdx < 0 || idIdx < 0)
                    throw new InvalidOperationException("无法可靠识别 CLI 镜像表头，已拒绝操作。");
                continue;
            }

            var cells = SplitByColumns(boundaries, line);
            if (cells.Count <= Math.Max(repoIdx, Math.Max(tagIdx, idIdx)))
                throw new InvalidOperationException("无法可靠解析 CLI 镜像行，已拒绝操作。");
            var repo = cells[repoIdx].Trim();
            var tag = cells[tagIdx].Trim();
            var id = cells[idIdx].Trim();
            if (repo.Length == 0 || tag.Length == 0 || !ImageIdPattern.IsMatch(id))
                throw new InvalidOperationException("无法可靠解析 CLI 镜像行，已拒绝操作。");
            if (repo.StartsWith("<none>", StringComparison.OrdinalIgnoreCase) ||
                tag.StartsWith("<none>", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("CLI 镜像表包含未标记镜像，无法可靠复验身份，已拒绝操作。");
            var reference = repo + ":" + tag;
            WslcSdkClient.CanonicalImageReference(reference);
            var digest = digestIdx >= 0 && cells.Count > digestIdx ? cells[digestIdx].Trim() : "";
            if (digest is "<none>" or "N/A") digest = "";
            var normalizedId = id.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? id[7..] : id;
            result.Add(new ImageInfo
            {
                Id = normalizedId,
                Repository = repo,
                Tag = tag,
                Digest = digest,
                Size = sizeIdx >= 0 && cells.Count > sizeIdx ? cells[sizeIdx].Trim() : "",
                SourceKind = ImageSourceKind.CliDefaultSession,
                Session = "default",
            });
        }
        if (!headerSeen)
            throw new InvalidOperationException("CLI 镜像表缺少已知表头，已拒绝操作。");
        return result;
    }

    internal static async Task<IReadOnlyList<ImageInfo>> ListImageRowsStrictAsync(CancellationToken ct)
    {
        var (exit, stdout, stderr) = await RunAsync(
            new[] { "images", "--no-trunc", "--digests" }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (exit != 0) throw CliFailed("wslc images", exit, stderr);
        return ParseImageRowsStrict(stdout);
    }

    /// <summary>操作前复验 CLI 默认会话中仍存在与所选镜像完全一致且唯一的身份。</summary>
    internal static async Task VerifyCliImageIdentityAsync(ImageInfo image, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.SourceKind != ImageSourceKind.CliDefaultSession)
            throw new InvalidOperationException("该镜像不在 CLI 默认会话，已拒绝操作。");
        if (string.IsNullOrWhiteSpace(image.NormalizedId) && string.IsNullOrWhiteSpace(image.Digest))
            throw new InvalidOperationException("所选镜像缺少完整 ID/摘要，无法复验内容身份，已拒绝操作。");
        ct.ThrowIfCancellationRequested();
        var rows = await ListImageRowsStrictAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var matches = rows.Where(row => image.Identity.MatchesStrict(row)).ToList();
        if (matches.Count != 1)
            throw new InvalidOperationException("CLI 默认会话中找不到与所选身份一致的唯一镜像（可能已被替换或删除），已拒绝操作。");
        var sameReference = rows.Count(row =>
            string.Equals(row.Reference, image.Reference, StringComparison.Ordinal));
        if (sameReference != 1)
            throw new InvalidOperationException("CLI 默认会话中同一引用存在多个镜像行，无法确认目标，已拒绝操作。");
    }

    private static async Task<ImageInfo?> VerifyCliIdentityForCreateAsync(
        ContainerCreateOptions options, CancellationToken ct)
    {
        var identity = options.ImageIdentity;
        if (identity is not null)
        {
            if (identity.SourceKind == ImageSourceKind.SdkSession)
                throw new InvalidOperationException("SDK 会话镜像不能直接创建持久化容器；请先在默认会话重新拉取。");
            if (identity.SourceKind == ImageSourceKind.Unknown)
                throw new InvalidOperationException("镜像来源未知，已拒绝创建容器。");
            if (identity.SourceKind == ImageSourceKind.CliDefaultSession &&
                (!string.IsNullOrWhiteSpace(identity.NormalizedId) || !string.IsNullOrWhiteSpace(identity.NormalizedDigest)))
            {
                var selected = options.Image ?? new ImageInfo
                {
                    Id = identity.Id,
                    Digest = identity.Digest,
                    Repository = identity.Repository,
                    Tag = identity.Tag,
                    SourceKind = identity.SourceKind,
                    Session = identity.Session,
                };
                await VerifyCliImageIdentityAsync(selected, ct).ConfigureAwait(false);
                return selected;
            }
        }
        if (options.Image is { } image && image.SourceKind != ImageSourceKind.Unknown)
        {
            if (image.SourceKind != ImageSourceKind.CliDefaultSession)
                throw new InvalidOperationException("SDK 会话镜像不能直接创建持久化容器；请先在默认会话重新拉取。");
            await VerifyCliImageIdentityAsync(image, ct).ConfigureAwait(false);
            return image;
        }
        return null;
    }

    public static Task<ContainerCreateResult> CreateContainerAsync(
        ContainerCreateOptions options, CancellationToken ct = default) =>
        ExecuteCreateOrRunAsync(options, run: false, progress: null, ct);

    public static Task<ContainerCreateResult> RunContainerAsync(
        ContainerCreateOptions options, IProgress<string>? progress = null, CancellationToken ct = default) =>
        ExecuteCreateOrRunAsync(options, run: true, progress, ct);

    private static async Task<ContainerCreateResult> ExecuteCreateOrRunAsync(
        ContainerCreateOptions options, bool run, IProgress<string>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        var imageRef = options.ImageReference?.Trim() ?? "";
        var validation = ContainerOptionsValidator.Validate(options);
        if (!validation.IsValid)
        {
            var errors = string.Join("；", validation.Errors.Select(e => e.Message));
            return new ContainerCreateResult
            {
                Outcome = ContainerCreateOutcome.ValidationFailed,
                ImageReference = imageRef,
                Message = "参数校验失败，未执行创建。",
                Error = errors,
            };
        }
        if (ct.IsCancellationRequested)
        {
            return new ContainerCreateResult
            {
                Outcome = ContainerCreateOutcome.Canceled,
                ImageReference = imageRef,
                Message = "操作在执行前已取消，未创建容器。",
            };
        }

        string preview;
        try
        {
            preview = ContainerCommandBuilder.BuildPreview(options, run).PreviewText;
            var image = await VerifyCliIdentityForCreateAsync(options, ct).ConfigureAwait(false);
            if (image is not null)
            {
                // 以已复验的完整引用执行，避免选项与身份不一致。
                if (!string.Equals(image.Reference, imageRef, StringComparison.Ordinal))
                    throw new InvalidOperationException("镜像引用与所选镜像身份不一致，已拒绝创建。");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ContainerCreateResult
            {
                Outcome = ContainerCreateOutcome.Canceled,
                ImageReference = imageRef,
                Message = "操作在执行前已取消，未创建容器。",
            };
        }
        catch (Exception ex)
        {
            return new ContainerCreateResult
            {
                Outcome = ContainerCreateOutcome.Failed,
                ImageReference = imageRef,
                Message = "镜像身份复验失败，未执行创建。",
                Error = ex.Message,
            };
        }

        var cidFile = Path.Combine(Path.GetTempPath(), $"wslcui-cid-{Guid.NewGuid():N}.cid");
        string? capturedId = null;
        var commandPreview = preview;
        try
        {
            EnsureExe();
            var plan = ContainerCommandBuilder.Build(options, run, cidFile);
            commandPreview = ContainerCommandBuilder.BuildPreview(options, run).PreviewText;
            ct.ThrowIfCancellationRequested();
            progress?.Report(run ? "正在创建并启动容器…" : "正在创建容器…");

            var psi = new ProcessStartInfo
            {
                FileName = ExePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in plan.Arguments) psi.ArgumentList.Add(arg);

            int exit;
            string stdout = "";
            string stderr = "";
            var canceled = false;
            try
            {
                (exit, stdout, stderr) = await RunContainerCommandProcessAsync(psi, progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                canceled = true;
                exit = -1;
            }
            catch (Exception ex)
            {
                capturedId = ReadCidFile(cidFile) ?? FindUniqueStdoutId("");
                var reconciledOnError = await TryReconcileAsync(capturedId, options.ContainerName, ct: CancellationToken.None)
                    .ConfigureAwait(false);
                if (reconciledOnError.Container is not null)
                {
                    return Classify(exit: -1, run, options, imageRef, reconciledOnError, commandPreview,
                        "命令进程异常退出，但检测到容器已存在，请核实状态。");
                }
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.Failed,
                    ImageReference = imageRef,
                    Message = "启动 wslc 进程失败，未确认创建容器。",
                    Error = ex.Message,
                    RequiresReconciliation = reconciledOnError.QueryFailed,
                    CommandPreview = commandPreview,
                };
            }

            capturedId = ReadCidFile(cidFile) ?? FindUniqueStdoutId(stdout);
            if (canceled)
            {
                var reconciled = await TryReconcileAsync(capturedId, options.ContainerName, ct: CancellationToken.None)
                    .ConfigureAwait(false);
                var container = reconciled.Container;
                if (container is not null)
                {
                    var running = container.IsRunning;
                    return new ContainerCreateResult
                    {
                        Outcome = ContainerCreateOutcome.Canceled,
                        Created = true,
                        Started = run && running,
                        ExitedImmediately = run && (container.IsStopped || container.IsError),
                        ContainerId = container.Id,
                        ContainerName = container.Name,
                        ImageReference = imageRef,
                        Message = run
                            ? $"已请求取消；检测到容器已创建（当前状态：{container.Status}），不会自动删除，请核实后管理。"
                            : $"已请求取消；检测到容器已创建（{container.Name}），不会自动删除，请核实后管理。",
                        RequiresReconciliation = reconciled.QueryFailed,
                        CommandPreview = commandPreview,
                    };
                }
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.Canceled,
                    ImageReference = imageRef,
                    Message = reconciled.QueryFailed
                        ? "已请求取消，但无法查询最终容器状态；结果待确认，请刷新列表核实，不要重复提交。"
                        : "已请求取消，未发现已创建的容器。",
                    RequiresReconciliation = reconciled.QueryFailed,
                    CommandPreview = commandPreview,
                };
            }

            var final = await TryReconcileAsync(capturedId, options.ContainerName, ct: CancellationToken.None)
                .ConfigureAwait(false);
            var result = Classify(exit, run, options, imageRef, final, commandPreview, stderr.Trim(), stdout.Trim());
            return result;
        }
        finally
        {
            try { if (File.Exists(cidFile)) File.Delete(cidFile); } catch { /* best effort */ }
        }
    }

    private static ContainerCreateResult Classify(
        int exit, bool run, ContainerCreateOptions options, string imageRef,
        ReconcileResult reconciled, string preview, string stderr = "", string stdout = "")
    {
        var container = reconciled.Container;
        var cid = container?.Id ?? "";
        var name = container?.Name ?? options.ContainerName?.Trim() ?? "";
        var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr
            : !string.IsNullOrWhiteSpace(stdout) ? stdout : "";

        if (container is not null)
        {
            if (!run)
            {
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.CreatedOnly,
                    Created = true,
                    Started = container.IsRunning,
                    ContainerId = cid,
                    ContainerName = name,
                    ImageReference = imageRef,
                    Message = exit == 0
                        ? $"容器 {name} 已创建。"
                        : $"创建命令返回错误，但容器已存在（{container.Status}），请核实状态，不会自动重复创建。",
                    Error = exit == 0 ? "" : detail,
                    RequiresReconciliation = exit != 0 || reconciled.QueryFailed,
                    CommandPreview = preview,
                };
            }

            if (container.IsRunning)
            {
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.Succeeded,
                    Created = true,
                    Started = true,
                    ContainerId = cid,
                    ContainerName = name,
                    ImageReference = imageRef,
                    Message = exit == 0
                        ? $"容器 {name} 已创建并启动。"
                        : $"启动命令返回错误，但容器正在运行（{container.Status}），请核实。",
                    Error = exit == 0 ? "" : detail,
                    RequiresReconciliation = exit != 0 || reconciled.QueryFailed,
                    CommandPreview = preview,
                };
            }

            if (container.IsStopped || container.IsError)
            {
                // Exited / 异常退出：容器确实启动过又退出；Created 状态则视为启动失败。
                var createdOnly = container.Status.Contains("created", StringComparison.OrdinalIgnoreCase) ||
                                  container.Status.Contains("已创建", StringComparison.Ordinal);
                return new ContainerCreateResult
                {
                    Outcome = createdOnly ? ContainerCreateOutcome.CreatedButStartFailed
                        : ContainerCreateOutcome.StartedButExited,
                    Created = true,
                    Started = !createdOnly,
                    ExitedImmediately = !createdOnly,
                    ContainerId = cid,
                    ContainerName = name,
                    ImageReference = imageRef,
                    Message = createdOnly
                        ? $"容器 {name} 已创建，但未能启动（{container.Status}）；可查看日志或重新启动。"
                        : $"容器 {name} 已启动，但当前已退出（{container.Status}）；可查看日志或重新启动。",
                    Error = detail,
                    RequiresReconciliation = exit != 0 || reconciled.QueryFailed,
                    CommandPreview = preview,
                };
            }

            return new ContainerCreateResult
            {
                Outcome = ContainerCreateOutcome.OutcomeUnknown,
                Created = true,
                ContainerId = cid,
                ContainerName = name,
                ImageReference = imageRef,
                Message = $"容器 {name} 已创建，但状态无法可靠判定（{container.Status}）；请刷新列表核实。",
                Error = detail,
                RequiresReconciliation = true,
                CommandPreview = preview,
            };
        }

        // 未在列表中找到容器。
        if (exit == 0)
        {
            var hasId = !string.IsNullOrWhiteSpace(reconciled.RequestedId);
            return new ContainerCreateResult
            {
                Outcome = run ? ContainerCreateOutcome.OutcomeUnknown : ContainerCreateOutcome.CreatedOnly,
                Created = hasId,
                ContainerId = reconciled.RequestedId ?? "",
                ContainerName = name,
                ImageReference = imageRef,
                Message = reconciled.QueryFailed
                    ? "创建命令已成功，但后续容器列表刷新失败；请手动刷新核实，不要重复提交。"
                    : run
                        ? "创建并启动命令已返回成功，但暂未在列表中确认容器状态；请手动刷新核实，不要重复提交。"
                        : "创建命令已返回成功，但暂未在列表中确认容器；请手动刷新核实，不要重复提交。",
                RequiresReconciliation = true,
                CommandPreview = preview,
            };
        }

        return new ContainerCreateResult
        {
            Outcome = ContainerCreateOutcome.Failed,
            ContainerId = reconciled.RequestedId ?? "",
            ContainerName = name,
            ImageReference = imageRef,
            Message = reconciled.QueryFailed
                ? "创建命令未成功，且无法查询最终容器状态；结果待确认，请刷新列表核实，不要重复提交。"
                : "创建容器失败。",
            Error = detail,
            RequiresReconciliation = reconciled.QueryFailed,
            CommandPreview = preview,
        };
    }

    private sealed record ReconcileResult(ContainerInfo? Container, bool QueryFailed, string? RequestedId);

    private static async Task<ReconcileResult> TryReconcileAsync(
        string? id, string? explicitName, CancellationToken ct)
    {
        var normalizedId = NormalizeContainerId(id);
        var name = explicitName?.Trim() ?? "";
        var attempts = 3;
        var lastError = "";
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var containers = await ListContainersAsync(ct).ConfigureAwait(false);
                var match = FindTrustedContainer(containers, normalizedId, name);
                if (match is not null)
                    return new ReconcileResult(match, false, normalizedId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex.Message;
            }
            if (attempt < attempts - 1)
                await Task.Delay(150 * (attempt + 1), ct).ConfigureAwait(false);
        }
        return new ReconcileResult(null, !string.IsNullOrEmpty(lastError), normalizedId);
    }

    /// <summary>只按可信 ID 精确匹配；无 ID 时仅在用户明确填写名称时按精确名称匹配。</summary>
    internal static ContainerInfo? FindTrustedContainer(
        IReadOnlyList<ContainerInfo> containers, string? id, string? explicitName = null)
    {
        var normalized = NormalizeContainerId(id);
        if (normalized.Length > 0)
        {
            var exact = containers.Where(c =>
                string.Equals(NormalizeContainerId(c.Id), normalized, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1) return exact[0];
            if (exact.Count > 1) return null;
            var prefix = containers.Where(c =>
            {
                var candidate = NormalizeContainerId(c.Id);
                return candidate.Length >= 12 && normalized.Length >= 12 &&
                       (normalized.StartsWith(candidate, StringComparison.OrdinalIgnoreCase) ||
                        candidate.StartsWith(normalized, StringComparison.OrdinalIgnoreCase));
            }).ToList();
            return prefix.Count == 1 ? prefix[0] : null;
        }
        if (normalized.Length == 0 && !string.IsNullOrWhiteSpace(explicitName))
        {
            var byName = containers.Where(c =>
                string.Equals(c.Name, explicitName.Trim(), StringComparison.Ordinal)).ToList();
            return byName.Count == 1 ? byName[0] : null;
        }
        return null;
    }

    internal static string NormalizeContainerId(string? id)
    {
        var value = (id ?? "").Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) value = value[7..];
        return value;
    }

    private static string? ReadCidFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            return CidPattern.IsMatch(text) ? NormalizeContainerId(text) : null;
        }
        catch { return null; }
    }

    private static string? FindUniqueStdoutId(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in stdout.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (ImageIdPattern.IsMatch(token)) ids.Add(NormalizeContainerId(token));
        }
        return ids.Count == 1 ? ids.First() : null;
    }

    /// <summary>
    /// 执行 create/run -d 并回传 stdout/stderr。与 RunStreamingProcessAsync 一样在取消时
    /// 尽力终止进程树、等待父进程并排空双流；失败/取消都不自动重试。
    /// </summary>
    internal static async Task<(int Exit, string Stdout, string Stderr)> RunContainerCommandProcessAsync(
        ProcessStartInfo psi, IProgress<string>? progress, CancellationToken ct,
        Action<Process>? terminate = null, Func<Process, Task>? waitForExit = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!psi.RedirectStandardOutput || !psi.RedirectStandardError)
            throw new ArgumentException("进程必须重定向输出流。", nameof(psi));

        using var proc = new Process { StartInfo = psi };
        var gate = new object();
        var killedForCancellation = false;
        void TryKill(bool forCancellation)
        {
            lock (gate)
            {
                try
                {
                    if (proc.HasExited) return;
                    if (terminate is null) proc.Kill(entireProcessTree: true);
                    else terminate(proc);
                    if (forCancellation) killedForCancellation = true;
                }
                catch { /* 系统拒绝或退出竞态：尽力而为，继续等待回收。 */ }
            }
        }
        using var registration = ct.Register(() => TryKill(true));
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!proc.Start()) throw new InvalidOperationException("无法启动 wslc 进程。");
        }

        async Task WaitForParentAsync()
        {
            try
            {
                await (waitForExit is null ? proc.WaitForExitAsync() : waitForExit(proc)).ConfigureAwait(false);
            }
            catch (Exception asyncWaitError)
            {
                TryKill(false);
                try { await Task.Run(() => proc.WaitForExit()).ConfigureAwait(false); }
                catch (Exception syncWaitError)
                {
                    throw new AggregateException("无法确认 wslc 父进程已退出。", asyncWaitError, syncWaitError);
                }
                throw;
            }
        }

        async Task<string> DrainAsync(StreamReader reader, bool streamLines)
        {
            var all = new StringBuilder();
            try
            {
                if (!streamLines)
                    return await reader.ReadToEndAsync().ConfigureAwait(false);
                var buffer = new char[4096];
                var line = new StringBuilder();
                int read;
                while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
                {
                    all.Append(buffer, 0, read);
                    for (var i = 0; i < read; i++)
                    {
                        var ch = buffer[i];
                        if (ch == '\n')
                        {
                            try { progress?.Report(line.ToString().TrimEnd('\r')); } catch { }
                            line.Clear();
                        }
                        else if (line.Length < 8192) line.Append(ch);
                    }
                }
                if (line.Length > 0)
                {
                    try { progress?.Report(line.ToString().TrimEnd('\r')); } catch { }
                }
                return all.ToString();
            }
            catch
            {
                TryKill(false);
                throw;
            }
        }

        var stdoutTask = DrainAsync(proc.StandardOutput, streamLines: true);
        var stderrTask = DrainAsync(proc.StandardError, streamLines: false);
        var exitTask = WaitForParentAsync();
        try { await Task.WhenAll(stdoutTask, stderrTask, exitTask).ConfigureAwait(false); }
        catch
        {
            // 等待所有任务结束；保留首个/聚合异常，不提前返回留下活子进程。
            var errors = new[] { stdoutTask, stderrTask, exitTask }
                .Where(t => t.IsFaulted).SelectMany(t => t.Exception!.InnerExceptions).ToArray();
            if (errors.Length == 1) throw errors[0];
            if (errors.Length > 1) throw new AggregateException(errors);
            throw;
        }

        bool killed;
        lock (gate) killed = killedForCancellation;
        if (killed && proc.ExitCode != 0 && ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);
        return (proc.ExitCode, stdoutTask.Result, stderrTask.Result);
    }
}
