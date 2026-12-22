using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>Fake 诊断可控场景（仅内存 Fake；不读取真实容器 inspect）。</summary>
public enum FakeDiagnosticScenario
{
    HealthyRunning,
    UnhealthyRunning,
    Starting,
    StoppedClean,
    AbnormalExit,
    NoHealthCheck,
    MissingFields,
    PartialFailure,
    Unsupported,
    QueryFailed,
}

/// <summary>
/// In-memory backend for UI development without WSL installed. The resource store is
/// instance-scoped and mutable across refreshes, so create/run/start/stop/delete flows
/// behave like a small session instead of returning a fixed snapshot every time.
/// </summary>
public sealed class FakeWslcClient : IWslcClient, IImageSourceAwareClient, IContainerLogsClient, IContainerDiagnosticsClient
{
    private const string WebContainerId = "0f1e2d3c4b5a6789abcdef0123456789abcdef0123456789abcdef0123456789";
    private const string DbContainerId = "1a2b3c4d5e6f7890abcdef0123456789abcdef0123456789abcdef0123456789";
    private const string WebImageId = "e9567a94eddcc1f293d083044d4c988b853fe17c2a462f343704bcb1ea01c9a6";
    private const string WebImageDigest = "sha256:abe47724e466aeab9a345d8e46a221c2fa8953c7848bb4a3bd9976a7199f8cf2";
    private const string AlpineImageId = "d529dd0c6e5597ac7e4a3e2dea65c3fcc6173f4cae713c409265c1dd9914a11b";
    private const string AlpineImageDigest = "sha256:28bd5fe8b56d1bd048e5babf5b10710ebe0bae67db86916198a6eec434943f8b";
    private const string SdkImageId = "5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d";
    private const string SdkImageDigest = "sha256:5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d5d";
    private const string WebReplacementId = "9e8d7c6b5a4938271605f4e3d2c1b0a9f8e7d6c5b4a39281706f5e4d3c2b1a09";
    private static readonly DateTimeOffset SyntheticBaseTime =
        new(2026, 12, 22, 10, 0, 0, TimeSpan.FromHours(8));

    private readonly object _gate = new();
    private readonly List<ContainerInfo> _containers;
    private readonly List<ImageInfo> _images;
    private readonly List<NetworkInfo> _networks;
    private readonly List<VolumeInfo> _volumes;
    private readonly List<StatInfo> _stats = new();
    private readonly Dictionary<string, List<ContainerMount>> _mounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _logs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _logLines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FakeLogFollower> _followers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<int>> _containerHostPorts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FakeDiagnosticScenario> _diagnosticScenarios = new(StringComparer.OrdinalIgnoreCase);
    private int _createCalls;
    private int _listContainersCalls;
    private int _diagnosticCalls;
    private bool _diagnosticFailOnceConsumed;
    private bool _diagnosticReplaceConsumed;
    private readonly bool _diagnosticUnsupportedFromEnv;
    private readonly bool _diagnosticFailOnceFromEnv;
    private readonly bool _diagnosticReplaceFromEnv;
    private readonly TimeSpan _diagnosticDelayFromEnv;
    private TaskCompletionSource<bool> _logFollowerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _autoPlayLogs;
    private readonly int _autoPlayIntervalMs;
    private readonly int _autoPlayMaxLines;
    private readonly bool _failFollowFromEnv;
    private readonly int _seedLines;

    public FakeWslcClient()
    {
        _containers = new List<ContainerInfo>
        {
            new() { Id = WebContainerId, Name = "web", Image = "nginx:latest", Status = "Running" },
            new() { Id = DbContainerId, Name = "db", Image = "redis:latest", Status = "Stopped" },
        };
        _mounts["web"] = new List<ContainerMount>
        {
            new() { Name = "web-data", Destination = "/usr/share/nginx/html", Source = "web-data", Type = "volume", ReadWrite = true },
        };
        _mounts["db"] = new List<ContainerMount>
        {
            new() { Name = "redis-data", Destination = "/data", Source = "redis-data", Type = "volume", ReadWrite = true },
            new() { Name = "", Destination = "/etc/redis/conf.d", Source = "/Users/me/cfg/redis", Type = "bind", ReadWrite = false },
        };
        foreach (var container in _containers)
        {
            var mounts = _mounts[container.Name];
            container.Mounts = mounts;
            container.MountsLoaded = true;
        }
        _images = new List<ImageInfo>
        {
            new()
            {
                Repository = "nginx", Tag = "latest", Id = WebImageId, Digest = WebImageDigest,
                Size = "162 MB", SourceKind = ImageSourceKind.CliDefaultSession, Session = "default",
            },
            new()
            {
                Repository = "alpine", Tag = "latest", Id = AlpineImageId, Digest = AlpineImageDigest,
                Size = "8.42 MB", SourceKind = ImageSourceKind.CliDefaultSession, Session = "default",
            },
            new()
            {
                Repository = "legacy-sdk", Tag = "dev", Id = SdkImageId, Digest = SdkImageDigest,
                Size = "42 MB", SourceKind = ImageSourceKind.SdkSession, Session = "wslcUI",
            },
        };
        _networks = new List<NetworkInfo>
        {
            new() { Name = "bridge", Driver = "bridge", Scope = "local" },
            new() { Name = "wslcUI-net", Driver = "bridge", Scope = "local" },
        };
        _volumes = new List<VolumeInfo>
        {
            new() { Name = "data-vol", Driver = "guest" },
            new() { Name = "cache-vol", Driver = "vhd" },
        };
        foreach (var container in _containers) AddOrUpdateStatLocked(container);
        _autoPlayLogs = IsEnvEnabled("WSLCUI_FAKE_LOG_AUTOPLAY");
        _failFollowFromEnv = IsEnvEnabled("WSLCUI_FAKE_LOG_FAIL_FOLLOW");
        if (int.TryParse(Environment.GetEnvironmentVariable("WSLCUI_FAKE_LOG_INTERVAL_MS"),
                out var logIntervalMs))
            _autoPlayIntervalMs = Math.Clamp(logIntervalMs, 10, 60_000);
        else
            _autoPlayIntervalMs = 350;
        if (int.TryParse(Environment.GetEnvironmentVariable("WSLCUI_FAKE_LOG_MAX_LINES"),
                out var logMaxLines) && logMaxLines > 0)
            _autoPlayMaxLines = logMaxLines;
        if (int.TryParse(Environment.GetEnvironmentVariable("WSLCUI_FAKE_LOG_SEED_LINES"),
                out var seedLines) && seedLines > 0)
            _seedLines = Math.Clamp(seedLines, 1, 500);
        if (IsEnvEnabled("WSLCUI_FAKE_LOG_EMPTY")) EmptyLogs = true;
        _diagnosticUnsupportedFromEnv = IsEnvEnabled("WSLCUI_FAKE_DIAGNOSTIC_UNSUPPORTED");
        _diagnosticFailOnceFromEnv = IsEnvEnabled("WSLCUI_FAKE_DIAGNOSTIC_FAIL_ONCE");
        _diagnosticReplaceFromEnv = IsEnvEnabled("WSLCUI_FAKE_DIAGNOSTIC_REPLACE_WEB");
        if (int.TryParse(Environment.GetEnvironmentVariable("WSLCUI_FAKE_DIAGNOSTIC_DELAY_MS"),
                out var diagnosticDelayMs) && diagnosticDelayMs > 0)
            _diagnosticDelayFromEnv = TimeSpan.FromMilliseconds(Math.Clamp(diagnosticDelayMs, 1, 30_000));
        lock (_gate)
        {
            foreach (var container in _containers)
            {
                EnsureSeedLogsLocked(container);
                var envName = container.Name == "web"
                    ? "WSLCUI_FAKE_DIAGNOSTIC_SCENARIO"
                    : container.Name == "db" ? "WSLCUI_FAKE_DIAGNOSTIC_DB_SCENARIO" : null;
                if (envName is not null &&
                    Enum.TryParse<FakeDiagnosticScenario>(
                        Environment.GetEnvironmentVariable(envName), true, out var scenario))
                    _diagnosticScenarios[container.Id] = scenario;
            }
        }
        // Fake 隔离 GUI 验收钩子：仅影响内存 Fake，不连接真实后端。
        if (string.Equals(Environment.GetEnvironmentVariable("WSLCUI_FAKE_FAIL_NEXT_CREATE"), "1",
                StringComparison.OrdinalIgnoreCase))
            NextCreateError = new InvalidOperationException("模拟创建失败（Fake 验收）");
        if (int.TryParse(Environment.GetEnvironmentVariable("WSLCUI_FAKE_CREATE_DELAY_MS"),
                out var delayMs) && delayMs > 0)
            CreateDelay = TimeSpan.FromMilliseconds(delayMs);
        if (string.Equals(Environment.GetEnvironmentVariable("WSLCUI_FAKE_CREATE_SURVIVES_CANCEL"), "1",
                StringComparison.OrdinalIgnoreCase))
            CreateSurvivesCancellation = true;
        if (string.Equals(Environment.GetEnvironmentVariable("WSLCUI_FAKE_EMPTY"), "1",
                StringComparison.OrdinalIgnoreCase))
        {
            _containers.Clear();
            _stats.Clear();
            _mounts.Clear();
            _logs.Clear();
            _logLines.Clear();
            _followers.Clear();
            _containerHostPorts.Clear();
        }
    }

    private static bool IsEnvEnabled(string name) =>
        string.Equals(Environment.GetEnvironmentVariable(name), "1", StringComparison.OrdinalIgnoreCase);

    // ---- deterministic fault/latency hooks for view-model tests ----
    public TimeSpan CreateDelay { get; set; }
    public TaskCompletionSource<bool>? CreateGate { get; set; }
    public bool CreateSurvivesCancellation { get; set; }
    public Exception? NextCreateError { get; set; }
    public bool FailNextStart { get; set; }
    public bool ExitImmediatelyAfterStart { get; set; }
    public int CreateCalls => Volatile.Read(ref _createCalls);
    public int ListContainersCalls => Volatile.Read(ref _listContainersCalls);
    public HashSet<int> OccupiedHostPorts { get; } = new();
    public List<ImageSourceWarning> ImageSourceWarnings { get; } = new();

    // ---- deterministic hooks for log history/follow tests (in-memory only) ----
    public Func<CancellationToken, Task<IReadOnlyList<ContainerInfo>>>? ListContainersHandler { get; set; }
    public TaskCompletionSource<bool>? ListContainersGate { get; set; }
    public TaskCompletionSource<bool>? LogHistoryGate { get; set; }
    public Exception? NextLogHistoryError { get; set; }
    public bool FailNextLogHistory { get; set; }
    public TaskCompletionSource<bool>? LogFollowStartGate { get; set; }
    public Exception? NextLogFollowStartError { get; set; }
    public bool FailNextLogFollowStart { get; set; }
    public bool EmptyLogs { get; set; }
    public List<ContainerLogQuery> LogHistoryQueries { get; } = new();
    public List<ContainerLogQuery> LogFollowQueries { get; } = new();
    public int LogHistoryCalls { get; private set; }
    public int LogFollowCalls { get; private set; }
    public int ActiveLogFollowerCount
    {
        get { lock (_gate) return _followers.Count; }
    }

    // ---- deterministic hooks for diagnostics tests / Fake GUI scenarios (in-memory only) ----
    public TaskCompletionSource<bool>? DiagnosticGate { get; set; }
    public Exception? NextDiagnosticError { get; set; }
    public bool FailNextDiagnostic { get; set; }
    public TimeSpan DiagnosticDelay { get; set; }
    public bool ReplaceOnNextDiagnostic { get; set; }
    public int DiagnosticCalls => Volatile.Read(ref _diagnosticCalls);
    public List<string> DiagnosticQueries { get; } = new();
    public void SetFakeDiagnosticsScenario(string reference, FakeDiagnosticScenario scenario)
    {
        lock (_gate)
        {
            var target = FindContainerLocked(reference);
            if (target is not null) _diagnosticScenarios[target.Id] = scenario;
        }
    }

    private sealed class FakeLogFollower
    {
        public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();
        public TaskCompletionSource<(int ExitCode, string? Error)> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void EnsureSeedLogsLocked(ContainerInfo container)
    {
        if (_logLines.ContainsKey(container.Id)) return;
        var count = _seedLines > 0 ? _seedLines : (container.Name == "db" ? 4 : 12);
        var lines = new List<string>(count);
        for (var i = 1; i <= count; i++)
        {
            lines.Add(container.Name == "db"
                ? $"[fake] db #{i:D2} 合成缓存日志 · 状态 {container.Status}"
                : $"[fake] {container.Name} #{i:D2} 请求示例 GET /health -> 200 · 合成日志");
        }
        _logLines[container.Id] = lines;
    }

    private ContainerInfo? FindContainerByIdLocked(string? reference)
    {
        var id = WslcCli.NormalizeContainerId(reference);
        if (!ContainerIdMatcher.IsUsable(id) || id.Length > 64) return null;
        var matches = _containers.Where(c => ContainerIdMatcher.Matches(id, c.Id)).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private ContainerInfo? FindContainerLocked(string? reference)
    {
        var value = (reference ?? "").Trim();
        if (value.Length == 0) return null;
        var byName = _containers.FirstOrDefault(c => string.Equals(c.Name, value, StringComparison.OrdinalIgnoreCase));
        if (byName is not null) return byName;
        if (value.Length >= 12)
        {
            var byId = _containers.Where(c =>
                c.Id.StartsWith(value, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            if (byId.Count == 1) return byId[0];
        }
        return null;
    }

    private string ResolveContainerName(string reference) => FindContainerLocked(reference)?.Name ?? reference;

    public Task<bool> IsReadyAsync(CancellationToken ct = default) => Task.FromResult(true);

    public async Task<IReadOnlyList<ContainerInfo>> ListContainersAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref _listContainersCalls);
        ct.ThrowIfCancellationRequested();
        if (ListContainersHandler is { } handler)
            return await handler(ct).ConfigureAwait(false);
        if (ListContainersGate is { } gate)
            await gate.Task.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        lock (_gate) return _containers.ToList();
    }

    public Task<IReadOnlyList<ImageInfo>> ListImagesAsync(CancellationToken ct = default) =>
        ListImagesDetailedAsync(ct).ContinueWith(t => t.Result.Images, ct,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    public Task<ImageListResult> ListImagesDetailedAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(new ImageListResult
            {
                Images = _images.ToList(),
                Warnings = ImageSourceWarnings.ToList(),
            });
        }
    }

    public async Task PullImageAsync(
        string reference,
        IProgress<(string Status, long Current, long Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reference)) throw new ArgumentException("镜像引用不能为空。", nameof(reference));
        ct.ThrowIfCancellationRequested();
        progress?.Report(("正在拉取", 0, 0));
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        var referenceTrim = reference.Trim();
        lock (_gate)
        {
            if (!_images.Any(i => i.SourceKind == ImageSourceKind.CliDefaultSession &&
                                  string.Equals(i.Reference, referenceTrim, StringComparison.OrdinalIgnoreCase)))
            {
                _images.Add(CreateImageLocked(referenceTrim, ImageSourceKind.CliDefaultSession, "default"));
            }
        }
        progress?.Report(("拉取完成", 1, 1));
    }

    private static ImageInfo CreateImageLocked(string reference, ImageSourceKind source, string session)
    {
        var (repo, tag) = ImageIdentity.SplitReference(reference);
        var hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{source}|{session}|{repo}:{tag}"))).ToLowerInvariant();
        return new ImageInfo
        {
            Repository = repo,
            Tag = tag,
            Id = hex,
            Digest = "sha256:" + Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"digest|{source}|{repo}:{tag}"))).ToLowerInvariant(),
            Size = "12 MB",
            SourceKind = source,
            Session = session,
        };
    }

    public Task<string> RunAndCaptureAsync(string image, string[] command, CancellationToken ct = default) =>
        Task.FromResult($"fake output from {image}: {string.Join(' ', command)}");

    public Task StartAsync(string name, CancellationToken ct = default) => MutateContainerAsync(name, c =>
    {
        c.Status = "Running";
        c.Ports = _containerHostPorts.TryGetValue(c.Id, out var ports) && ports.Count > 0
            ? string.Join(", ", ports.Select(p => $"127.0.0.1:{p}->80/tcp"))
            : "—";
    }, ct);

    public Task StopAsync(string name, CancellationToken ct = default) => MutateContainerAsync(name, c =>
    {
        c.Status = "Exited (0) just now";
        c.Ports = "—";
    }, ct);

    public Task RestartAsync(string name, CancellationToken ct = default) => MutateContainerAsync(name, c =>
    {
        c.Status = "Running";
    }, ct);

    private Task MutateContainerAsync(string reference, Action<ContainerInfo> mutate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var target = FindContainerLocked(reference);
            if (target is not null) mutate(target);
        }
        return Task.CompletedTask;
    }

    public Task DeleteContainerAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var target = FindContainerLocked(name);
            if (target is null) return Task.CompletedTask;
            FinishFollowerLocked(target.Id, 1, "容器已删除，日志跟踪结束。");
            _containers.Remove(target);
            _mounts.Remove(target.Name);
            _logs.Remove(target.Name);
            _logLines.Remove(target.Id);
            _stats.RemoveAll(s => string.Equals(s.ContainerId, target.Id, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(s.Container, target.Name, StringComparison.Ordinal));
            _containerHostPorts.Remove(target.Id);
        }
        return Task.CompletedTask;
    }

    public Task DeleteImageAsync(string reference, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var target = _images.FirstOrDefault(i =>
                string.Equals(i.Reference, reference, StringComparison.Ordinal));
            if (target is not null) _images.Remove(target);
        }
        return Task.CompletedTask;
    }

    public Task DeleteImageAsync(ImageInfo image, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var target = _images.FirstOrDefault(i =>
                i.SourceKind == image.SourceKind &&
                i.Identity.MatchesStrict(image));
            if (target is null)
                throw new InvalidOperationException("镜像身份已变化或不存在，已拒绝删除。");
            _images.Remove(target);
        }
        return Task.CompletedTask;
    }

    public Task BuildImageAsync(
        string contextDir, string tag, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        progress?.Report($"[fake] 从 {contextDir} 构建镜像 {tag} …");
        progress?.Report("[fake] STEP 1/5 : 解析 Dockerfile");
        progress?.Report("[fake] STEP 3/5 : 拉取基础镜像");
        progress?.Report($"[fake] STEP 5/5 : 成功标记 {tag}");
        var trimmed = tag?.Trim() ?? "";
        if (trimmed.Length > 0)
        {
            lock (_gate)
            {
                if (!_images.Any(i => i.SourceKind == ImageSourceKind.CliDefaultSession &&
                                      string.Equals(i.Reference, trimmed, StringComparison.OrdinalIgnoreCase)))
                    _images.Add(CreateImageLocked(trimmed, ImageSourceKind.CliDefaultSession, "default"));
            }
        }
        return Task.CompletedTask;
    }

    public Task<string> GetLogsAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var target = FindContainerLocked(name);
            if (target is not null)
                return Task.FromResult(_logs.TryGetValue(target.Name, out var log)
                    ? log
                    : $"[fake logs] container {target.Name} is {target.Status.ToLowerInvariant()}…");
            return Task.FromResult($"[fake logs] container {ResolveContainerName(name)} is running…");
        }
    }

    // ---------------- v1.8.0 container logs (in-memory only; never starts wslc) ----------------

    public async Task<ContainerLogReadResult> GetContainerLogsAsync(
        ContainerLogQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            LogHistoryQueries.Add(query);
            LogHistoryCalls++;
        }
        if (LogHistoryGate is { } gate)
            await gate.Task.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (NextLogHistoryError is { } error)
        {
            NextLogHistoryError = null;
            throw error;
        }
        if (FailNextLogHistory)
        {
            FailNextLogHistory = false;
            throw new InvalidOperationException("模拟读取历史日志失败（Fake）。");
        }
        lock (_gate)
        {
            var target = FindContainerByIdLocked(query.ContainerId)
                ?? throw new InvalidOperationException("找不到目标容器，无法读取日志。");
            EnsureSeedLogsLocked(target);
            if (EmptyLogs)
                return new ContainerLogReadResult(Array.Empty<LogLine>(), "", 0, 0, 0);
            var tail = Math.Clamp(query.TailLines, ContainerLogLimits.MinTailLines,
                ContainerLogLimits.MaxTailLines);
            var lines = _logLines[target.Id];
            var buffer = new LogBuffer(tail, ContainerLogLimits.MaxBufferChars,
                ContainerLogLimits.MaxLineChars);
            buffer.AddRange(lines.TakeLast(tail).Select(line => new LogLine(line)));
            return new ContainerLogReadResult(buffer.Snapshot(), "", buffer.DroppedLines,
                buffer.DroppedChars, buffer.TruncatedLines);
        }
    }

    public async IAsyncEnumerable<ContainerLogStreamEvent> FollowContainerLogsAsync(
        ContainerLogQuery query, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            LogFollowQueries.Add(query);
            LogFollowCalls++;
        }
        if (LogFollowStartGate is { } gate)
            await gate.Task.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (NextLogFollowStartError is { } error)
        {
            NextLogFollowStartError = null;
            throw error;
        }
        if (FailNextLogFollowStart)
        {
            FailNextLogFollowStart = false;
            throw new InvalidOperationException("模拟启动实时跟踪失败（Fake）。");
        }

        ContainerInfo target;
        FakeLogFollower follower;
        List<string> initial;
        lock (_gate)
        {
            target = FindContainerByIdLocked(query.ContainerId)
                ?? throw new InvalidOperationException("找不到目标容器，无法开始实时跟踪。");
            if (_followers.ContainsKey(target.Id))
                throw new InvalidOperationException("该容器已有实时日志跟踪在运行。");
            EnsureSeedLogsLocked(target);
            var tail = Math.Clamp(query.TailLines, ContainerLogLimits.MinTailLines,
                ContainerLogLimits.MaxTailLines);
            initial = EmptyLogs ? new List<string>() : _logLines[target.Id].TakeLast(tail).ToList();
            follower = new FakeLogFollower();
            _followers[target.Id] = follower;
            if (_logFollowerStarted.Task.IsCompleted)
                _logFollowerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _logFollowerStarted.TrySetResult(true);
        }

        using var autoPlayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_autoPlayLogs || _failFollowFromEnv)
            _ = RunAutoPlayAsync(target.Id, autoPlayCts.Token);
        try
        {
            foreach (var line in initial)
            {
                ct.ThrowIfCancellationRequested();
                yield return ContainerLogStreamEvent.FromLine(new LogLine(line));
            }

            while (await follower.Lines.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (follower.Lines.Reader.TryRead(out var line))
                {
                    ct.ThrowIfCancellationRequested();
                    yield return ContainerLogStreamEvent.FromLine(new LogLine(line));
                }
            }

            var result = await follower.Completion.Task.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result.Error))
                yield return ContainerLogStreamEvent.FromDiagnostic(result.Error!);
            yield return ContainerLogStreamEvent.FromExit(result.ExitCode);
        }
        finally
        {
            autoPlayCts.Cancel();
            lock (_gate)
            {
                if (_followers.TryGetValue(target.Id, out var current) && ReferenceEquals(current, follower))
                    _followers.Remove(target.Id);
                follower.Lines.Writer.TryComplete();
                if (_followers.Count == 0)
                    _logFollowerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private async Task RunAutoPlayAsync(string containerId, CancellationToken ct)
    {
        var index = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_autoPlayIntervalMs, ct).ConfigureAwait(false);
                index++;
                if (_failFollowFromEnv && index == 1)
                {
                    FailFakeLogStream(containerId, 7, "模拟实时日志失败（Fake 验收，exit 7）。");
                    return;
                }
                AppendFakeLog(containerId,
                    $"[fake] 合成实时日志 #{index:D2} · 中文 UTF-8 追加 · 非真实用户日志");
                if (_autoPlayMaxLines > 0 && index >= _autoPlayMaxLines)
                {
                    CompleteFakeLogStream(containerId, 0);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public bool AppendFakeLog(string reference, string text)
    {
        lock (_gate)
        {
            var target = FindContainerLocked(reference);
            if (target is null) return false;
            EnsureSeedLogsLocked(target);
            _logLines[target.Id].Add(text ?? "");
            if (_followers.TryGetValue(target.Id, out var follower))
                follower.Lines.Writer.TryWrite(text ?? "");
            return true;
        }
    }

    public bool CompleteFakeLogStream(string reference, int exitCode = 0)
    {
        lock (_gate)
        {
            var target = FindContainerLocked(reference);
            return target is not null && FinishFollowerLocked(target.Id, exitCode, null);
        }
    }

    public bool FailFakeLogStream(string reference, int exitCode = 7,
        string message = "模拟实时日志异常退出（Fake）。")
    {
        lock (_gate)
        {
            var target = FindContainerLocked(reference);
            return target is not null && FinishFollowerLocked(target.Id, exitCode, message);
        }
    }

    private bool FinishFollowerLocked(string containerId, int exitCode, string? error)
    {
        if (!_followers.TryGetValue(containerId, out var follower)) return false;
        follower.Completion.TrySetResult((exitCode, error));
        follower.Lines.Writer.TryComplete();
        return true;
    }

    public Task WaitForLogFollowerAsync(CancellationToken ct = default)
    {
        Task<bool> started;
        lock (_gate)
        {
            if (_followers.Count > 0) return Task.CompletedTask;
            started = _logFollowerStarted.Task;
        }
        return started.WaitAsync(ct);
    }

    /// <summary>Test helper: append a container row without going through create validation.</summary>
    public void AddContainerForTests(ContainerInfo container)
    {
        ArgumentNullException.ThrowIfNull(container);
        lock (_gate)
        {
            _containers.Add(container);
            _mounts[container.Name] = new List<ContainerMount>();
            EnsureSeedLogsLocked(container);
            AddOrUpdateStatLocked(container);
        }
    }

    /// <summary>Test helper: remove the matched row and end its active follower.</summary>
    public bool RemoveContainerForTests(string reference)
    {
        lock (_gate)
        {
            var target = FindContainerLocked(reference);
            if (target is null) return false;
            FinishFollowerLocked(target.Id, 1, "容器已删除，日志跟踪结束。");
            _containers.Remove(target);
            _mounts.Remove(target.Name);
            _logs.Remove(target.Name);
            _logLines.Remove(target.Id);
            _stats.RemoveAll(s => string.Equals(s.ContainerId, target.Id, StringComparison.OrdinalIgnoreCase));
            _containerHostPorts.Remove(target.Id);
            return true;
        }
    }

    /// <summary>Test helper: replace a same-name container with a new identity (new ID).</summary>
    public void ReplaceContainerSameNameForTests(ContainerInfo replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        lock (_gate)
        {
            ReplaceContainerSameNameLocked(replacement);
        }
    }

    private void ReplaceContainerSameNameLocked(ContainerInfo replacement)
    {
        foreach (var old in _containers.Where(c =>
                     string.Equals(c.Name, replacement.Name, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            FinishFollowerLocked(old.Id, 1, "目标容器已被同名容器替换，日志跟踪结束。");
            _containers.Remove(old);
            _mounts.Remove(old.Name);
            _logs.Remove(old.Name);
            _logLines.Remove(old.Id);
            _stats.RemoveAll(s => string.Equals(s.ContainerId, old.Id, StringComparison.OrdinalIgnoreCase));
            _containerHostPorts.Remove(old.Id);
        }
        _containers.Add(replacement);
        _mounts[replacement.Name] = new List<ContainerMount>();
        EnsureSeedLogsLocked(replacement);
        AddOrUpdateStatLocked(replacement);
    }

    public Task<IReadOnlyList<StatInfo>> GetStatsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate) return Task.FromResult<IReadOnlyList<StatInfo>>(_stats.Select(CloneStat).ToList());
    }

    public Task<IReadOnlyList<StatInfo>> GetStatsSnapshotAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<StatInfo>>(_stats.Select(s =>
            {
                var copy = CloneStat(s);
                copy.CpuPercent = 0.12;
                copy.MemUsedBytes = 12 * 1024 * 1024;
                copy.HasNumbers = true;
                return copy;
            }).ToList());
        }
    }

    private static StatInfo CloneStat(StatInfo s) => new()
    {
        ContainerId = s.ContainerId, Container = s.Container, Cpu = s.Cpu, Mem = s.Mem,
        MemPercent = s.MemPercent, NetIo = s.NetIo, BlockIo = s.BlockIo, Pids = s.Pids,
        CpuPercent = s.CpuPercent, MemUsedBytes = s.MemUsedBytes, HasNumbers = s.HasNumbers,
    };

    public Task<IReadOnlyList<NetworkInfo>> ListNetworksAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate) return Task.FromResult<IReadOnlyList<NetworkInfo>>(_networks.Select(n =>
            new NetworkInfo { Name = n.Name, Driver = n.Driver, Scope = n.Scope }).ToList());
    }

    public Task CreateNetworkAsync(string name, IEnumerable<string>? labels = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_networks.Any(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase)))
                _networks.Add(new NetworkInfo { Name = name, Driver = "bridge", Scope = "local" });
        }
        return Task.CompletedTask;
    }

    public Task RemoveNetworkAsync(string name, CancellationToken ct = default)
    {
        lock (_gate) _networks.RemoveAll(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<VolumeInfo>> ListVolumesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate) return Task.FromResult<IReadOnlyList<VolumeInfo>>(_volumes.Select(v =>
            new VolumeInfo { Name = v.Name, Driver = v.Driver, Mountpoint = v.Mountpoint }).ToList());
    }

    public Task CreateVolumeAsync(string name, IEnumerable<string>? labels = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_volumes.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
                _volumes.Add(new VolumeInfo { Name = name, Driver = "guest" });
        }
        return Task.CompletedTask;
    }

    public Task RemoveVolumeAsync(string name, CancellationToken ct = default)
    {
        lock (_gate) _volumes.RemoveAll(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ContainerMount>> InspectContainerAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var target = FindContainerLocked(name);
            if (target is not null && _mounts.TryGetValue(target.Name, out var mounts))
                return Task.FromResult<IReadOnlyList<ContainerMount>>(mounts.ToList());
            return Task.FromResult<IReadOnlyList<ContainerMount>>(Array.Empty<ContainerMount>());
        }
    }

    // ---------------- v1.9.0 diagnostics (synthetic, in-memory only) ----------------

    public async Task<ContainerInspectSnapshot> InspectContainerDetailsAsync(
        string containerId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _diagnosticCalls++;
            DiagnosticQueries.Add(containerId);
        }
        if (DiagnosticGate is { } gate)
            await gate.Task.WaitAsync(ct).ConfigureAwait(false);
        var delay = DiagnosticDelay > TimeSpan.Zero ? DiagnosticDelay : _diagnosticDelayFromEnv;
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (NextDiagnosticError is { } error)
        {
            NextDiagnosticError = null;
            throw error;
        }
        if (FailNextDiagnostic)
        {
            FailNextDiagnostic = false;
            throw new InvalidOperationException("模拟读取容器诊断失败（Fake）。");
        }
        if (_diagnosticFailOnceFromEnv && !_diagnosticFailOnceConsumed)
        {
            _diagnosticFailOnceConsumed = true;
            throw new InvalidOperationException("模拟首次读取容器诊断失败（Fake）。");
        }
        if (_diagnosticUnsupportedFromEnv)
            throw new NotSupportedException("Fake 模拟当前后端不支持容器诊断。");

        lock (_gate)
        {
            var target = FindContainerByIdLocked(containerId)
                ?? throw new InvalidOperationException("找不到目标容器，无法读取诊断。");
            var scenario = _diagnosticScenarios.TryGetValue(target.Id, out var configured)
                ? configured
                : target.IsRunning ? FakeDiagnosticScenario.HealthyRunning : FakeDiagnosticScenario.StoppedClean;
            if (scenario == FakeDiagnosticScenario.Unsupported)
                throw new NotSupportedException("Fake 模拟当前后端不支持容器诊断。");
            if (scenario == FakeDiagnosticScenario.QueryFailed)
                throw new InvalidOperationException("模拟读取容器诊断失败（Fake）。");

            var mounts = scenario == FakeDiagnosticScenario.MissingFields
                ? new List<ContainerMount>()
                : _mounts.TryGetValue(target.Name, out var stored) ? stored.ToList() : new List<ContainerMount>();
            var snapshot = BuildDiagnosticsSnapshot(target, scenario, mounts);

            var replace = ReplaceOnNextDiagnostic || (_diagnosticReplaceFromEnv && !_diagnosticReplaceConsumed);
            if (replace && string.Equals(target.Name, "web", StringComparison.OrdinalIgnoreCase))
            {
                if (_diagnosticReplaceFromEnv) _diagnosticReplaceConsumed = true;
                else ReplaceOnNextDiagnostic = false;
                ReplaceContainerSameNameLocked(new ContainerInfo
                {
                    Id = WebReplacementId,
                    Name = target.Name,
                    Image = target.Image,
                    Status = target.Status,
                    Ports = target.Ports,
                    CreatedAt = target.CreatedAt,
                });
            }
            return snapshot;
        }
    }

    private static ContainerInspectSnapshot BuildDiagnosticsSnapshot(
        ContainerInfo target, FakeDiagnosticScenario scenario, List<ContainerMount> mounts)
    {
        var started = SyntheticBaseTime.AddHours(-2);
        var finished = SyntheticBaseTime.AddHours(-1);
        var checkedAt = SyntheticBaseTime.AddMinutes(2);
        var mountSummaries = ContainerInspectParser.BuildMountSummaries(mounts);
        var baseSnapshot = new ContainerDiagnosticsSnapshot
        {
            TargetId = target.Id,
            TargetName = target.Name,
            InspectId = target.Id,
            InspectName = target.Name,
            Image = string.IsNullOrWhiteSpace(target.Image) ? "synthetic:latest" : target.Image,
            NetworksAvailable = true,
            Networks = new[]
            {
                new ContainerNetworkSummary { Name = "bridge", IpAddress = "172.18.0.2", Gateway = "172.18.0.1" },
            },
            NetworkMode = "bridge",
            PortsAvailable = true,
            Ports = new[]
            {
                new ContainerPortSummary { ContainerPort = "80/tcp", HostIp = "127.0.0.1", HostPort = "8080" },
            },
            MountsAvailable = true,
            Mounts = mounts,
            MountSummaries = mountSummaries,
            ResourceConfigAvailable = true,
            ResourceLimitLines = new[]
            {
                "内存限制：512 MiB",
                "CPU 限制：1.5 核",
                "共享内存：64 MiB",
                "PID 上限：256",
                "重启策略：失败时重启（最多 3 次）",
            },
            HasRecognizedFields = true,
        };

        ContainerDiagnosticsSnapshot diagnostics = scenario switch
        {
            FakeDiagnosticScenario.HealthyRunning => baseSnapshot with
            {
                IsRunning = true,
                StateStatus = "running",
                ExitCodeAvailability = DiagnosticFieldAvailability.Available,
                ExitCode = 0,
                StartedAtAvailability = DiagnosticFieldAvailability.Available,
                StartedAt = started,
                FinishedAtAvailability = DiagnosticFieldAvailability.Unavailable,
                RestartCountAvailability = DiagnosticFieldAvailability.Available,
                RestartCount = 0,
                HealthStatus = ContainerHealthStatus.Healthy,
                LastHealthExitCode = 0,
                LastHealthCheckedAt = checkedAt,
                HealthFailingStreak = 0,
                ParsedState = ContainerDiagnosticsState.Success,
            },
            FakeDiagnosticScenario.UnhealthyRunning => baseSnapshot with
            {
                IsRunning = true,
                StateStatus = "running",
                ExitCodeAvailability = DiagnosticFieldAvailability.Available,
                ExitCode = 0,
                StartedAtAvailability = DiagnosticFieldAvailability.Available,
                StartedAt = started,
                FinishedAtAvailability = DiagnosticFieldAvailability.Unavailable,
                RestartCountAvailability = DiagnosticFieldAvailability.Available,
                RestartCount = 1,
                HealthStatus = ContainerHealthStatus.Unhealthy,
                LastHealthExitCode = 1,
                LastHealthCheckedAt = checkedAt,
                HealthFailingStreak = 2,
                ParsedState = ContainerDiagnosticsState.Success,
            },
            FakeDiagnosticScenario.Starting => baseSnapshot with
            {
                IsRunning = true,
                StateStatus = "running",
                ExitCodeAvailability = DiagnosticFieldAvailability.Available,
                ExitCode = 0,
                StartedAtAvailability = DiagnosticFieldAvailability.Available,
                StartedAt = started,
                FinishedAtAvailability = DiagnosticFieldAvailability.Unavailable,
                RestartCountAvailability = DiagnosticFieldAvailability.Available,
                RestartCount = 0,
                HealthStatus = ContainerHealthStatus.Starting,
                ParsedState = ContainerDiagnosticsState.Success,
            },
            FakeDiagnosticScenario.NoHealthCheck => baseSnapshot with
            {
                IsRunning = true,
                StateStatus = "running",
                ExitCodeAvailability = DiagnosticFieldAvailability.Available,
                ExitCode = 0,
                StartedAtAvailability = DiagnosticFieldAvailability.Available,
                StartedAt = started,
                FinishedAtAvailability = DiagnosticFieldAvailability.Unavailable,
                RestartCountAvailability = DiagnosticFieldAvailability.Available,
                RestartCount = 0,
                HealthStatus = ContainerHealthStatus.NotConfigured,
                ParsedState = ContainerDiagnosticsState.NotConfigured,
            },
            FakeDiagnosticScenario.StoppedClean => baseSnapshot with
            {
                IsRunning = false,
                StateStatus = "exited",
                ExitCodeAvailability = DiagnosticFieldAvailability.Available,
                ExitCode = 0,
                StartedAtAvailability = DiagnosticFieldAvailability.Available,
                StartedAt = started,
                FinishedAtAvailability = DiagnosticFieldAvailability.Available,
                FinishedAt = finished,
                RestartCountAvailability = DiagnosticFieldAvailability.Available,
                RestartCount = 0,
                HealthStatus = ContainerHealthStatus.NotConfigured,
                ParsedState = ContainerDiagnosticsState.NotConfigured,
            },
            FakeDiagnosticScenario.AbnormalExit => baseSnapshot with
            {
                IsRunning = false,
                StateStatus = "exited",
                ExitCodeAvailability = DiagnosticFieldAvailability.Available,
                ExitCode = 137,
                StartedAtAvailability = DiagnosticFieldAvailability.Available,
                StartedAt = started,
                FinishedAtAvailability = DiagnosticFieldAvailability.Available,
                FinishedAt = finished,
                RestartCountAvailability = DiagnosticFieldAvailability.Available,
                RestartCount = 2,
                HealthStatus = ContainerHealthStatus.Unhealthy,
                LastHealthExitCode = 1,
                LastHealthCheckedAt = checkedAt,
                HealthFailingStreak = 3,
                ParsedState = ContainerDiagnosticsState.Success,
            },
            FakeDiagnosticScenario.MissingFields => baseSnapshot with
            {
                IsRunning = true,
                StateStatus = "running",
                ExitCodeAvailability = DiagnosticFieldAvailability.Unavailable,
                ExitCode = null,
                StartedAtAvailability = DiagnosticFieldAvailability.Unavailable,
                StartedAt = null,
                FinishedAtAvailability = DiagnosticFieldAvailability.Unavailable,
                RestartCountAvailability = DiagnosticFieldAvailability.Unavailable,
                RestartCount = null,
                HealthStatus = ContainerHealthStatus.Unavailable,
                LastHealthExitCode = null,
                LastHealthCheckedAt = null,
                HealthFailingStreak = null,
                Image = null,
                NetworksAvailable = false,
                Networks = Array.Empty<ContainerNetworkSummary>(),
                NetworkMode = "",
                PortsAvailable = false,
                Ports = Array.Empty<ContainerPortSummary>(),
                MountsAvailable = false,
                Mounts = Array.Empty<ContainerMount>(),
                MountSummaries = Array.Empty<string>(),
                ResourceConfigAvailable = false,
                ResourceLimitLines = Array.Empty<string>(),
                MissingFields = new[]
                {
                    "ExitCode", "StartedAt", "RestartCount", "Health", "Image",
                    "Networks", "Ports", "Mounts", "HostConfig",
                },
                InvalidFields = Array.Empty<string>(),
                Notes = new[] { "inspect 输出缺少可识别的诊断字段，可能来自未验证的后端版本。" },
                ParsedState = ContainerDiagnosticsState.Partial,
            },
            FakeDiagnosticScenario.PartialFailure => baseSnapshot with
            {
                IsRunning = false,
                StateStatus = "exited",
                ExitCodeAvailability = DiagnosticFieldAvailability.Available,
                ExitCode = 137,
                StartedAtAvailability = DiagnosticFieldAvailability.Available,
                StartedAt = started,
                FinishedAtAvailability = DiagnosticFieldAvailability.Invalid,
                FinishedAt = null,
                RestartCountAvailability = DiagnosticFieldAvailability.Invalid,
                RestartCount = null,
                HealthStatus = ContainerHealthStatus.Unavailable,
                LastHealthExitCode = null,
                LastHealthCheckedAt = null,
                HealthFailingStreak = null,
                PortsAvailable = false,
                Ports = Array.Empty<ContainerPortSummary>(),
                ResourceLimitLines = new[]
                {
                    "内存限制：不可用", "CPU 限制：1.5 核", "共享内存：64 MiB",
                    "PID 上限：未设置", "重启策略：不自动重启",
                },
                MissingFields = new[] { "FinishedAt", "RestartCount", "Health", "Ports", "HostConfig.Memory" },
                InvalidFields = new[] { "FinishedAt", "RestartCount" },
                Notes = new[] { "部分字段类型或取值无效，已忽略，未据此猜测状态。" },
                ParsedState = ContainerDiagnosticsState.Partial,
            },
            _ => baseSnapshot with { ParsedState = ContainerDiagnosticsState.Partial },
        };
        return new ContainerInspectSnapshot { Diagnostics = diagnostics };
    }

    public Task<string> PruneContainersAsync(CancellationToken ct = default)
    {
        lock (_gate) _containers.RemoveAll(c => !c.IsRunning);
        return Task.FromResult("Deleted Containers:\n0f1e2d3c4b5a\n\nTotal reclaimed space: 0B\n");
    }

    public Task<string> PruneImagesAsync(bool all, CancellationToken ct = default) =>
        Task.FromResult(all
            ? "Deleted Images:\nuntagged: nginx:latest\n\nTotal reclaimed space: 187MB\n"
            : "Total reclaimed space: 0B\n");

    public Task<string> PruneNetworksAsync(CancellationToken ct = default) =>
        Task.FromResult("Deleted Networks:\nwslcUI-net\n");

    public Task<string> PruneVolumesAsync(CancellationToken ct = default) =>
        Task.FromResult("Deleted Volumes:\ncache-vol\n");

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

    public Task PushImageAsync(
        string reference,
        bool allTags = false,
        bool quiet = false,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report($"[fake] 正在推送 {reference}{(allTags ? "（含全部标签）" : "")} …");
        progress?.Report("[fake] 推送完成");
        return Task.CompletedTask;
    }

    public Task PushImageAsync(
        ImageInfo image, bool allTags = false, bool quiet = false,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.SourceKind == ImageSourceKind.SdkSession)
            throw new InvalidOperationException("SDK 会话镜像不能直接推送。");
        lock (_gate)
        {
            if (!_images.Any(i => i.SourceKind == ImageSourceKind.CliDefaultSession && i.Identity.MatchesStrict(image)))
                throw new InvalidOperationException("镜像身份已变化或不存在，已拒绝推送。");
        }
        return PushImageAsync(image.Reference, allTags, quiet, progress, ct);
    }

    public Task TagImageAsync(string source, string target, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var origin = _images.FirstOrDefault(i => i.SourceKind == ImageSourceKind.CliDefaultSession &&
                string.Equals(i.Reference, source, StringComparison.Ordinal));
            if (origin is not null)
            {
                var (repo, tag) = ImageIdentity.SplitReference(target);
                _images.Add(new ImageInfo
                {
                    Repository = repo, Tag = tag, Id = origin.Id, Digest = origin.Digest,
                    Size = origin.Size, SourceKind = ImageSourceKind.CliDefaultSession, Session = "default",
                });
            }
        }
        return Task.CompletedTask;
    }

    public Task TagImageAsync(ImageInfo source, string target, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.SourceKind == ImageSourceKind.SdkSession)
            throw new InvalidOperationException("SDK 会话镜像不能直接打标签。");
        lock (_gate)
        {
            var origin = _images.FirstOrDefault(i => i.SourceKind == ImageSourceKind.CliDefaultSession &&
                i.Identity.MatchesStrict(source));
            if (origin is null) throw new InvalidOperationException("镜像身份已变化或不存在，已拒绝打标签。");
            var (repo, tag) = ImageIdentity.SplitReference(target);
            _images.Add(new ImageInfo
            {
                Repository = repo, Tag = tag, Id = origin.Id, Digest = origin.Digest,
                Size = origin.Size, SourceKind = ImageSourceKind.CliDefaultSession, Session = "default",
            });
        }
        return Task.CompletedTask;
    }

    public Task<string> SaveImagesAsync(
        IReadOnlyList<string> references, string outputPath, CancellationToken ct = default) =>
        Task.FromResult($"[fake] 已导出 {references.Count} 个镜像到 {outputPath}");

    public Task<string> LoadImagesAsync(
        string inputPath, bool quiet = false, CancellationToken ct = default) =>
        Task.FromResult("已加载映像: nginx:latest\n已加载映像: alpine:latest");

    public Task<string> ImportImageAsync(
        string filePath, string? reference = null, CancellationToken ct = default) =>
        Task.FromResult("5444d31e953a");

    public Task RegistryLoginAsync(
        string? server, string? username, string password, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task RegistryLogoutAsync(string? server = null, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task ExportContainerAsync(
        string container, string outputPath, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task KillContainerAsync(
        string container, string? signal = null, CancellationToken ct = default) =>
        MutateContainerAsync(container, c => { c.Status = "Exited (137) just now"; c.Ports = "—"; }, ct);

    public Task ConnectNetworkAsync(
        string network, string container, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task DisconnectNetworkAsync(
        string network, string container, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<SystemInfo> GetSystemInfoAsync(CancellationToken ct = default) =>
        Task.FromResult(new SystemInfo
        {
            WslVersion = "3.1.0.0",
            KernelVersion = "6.18.40.1-1",
            Direct3DVersion = "1.611.1-81528511",
            DxCoreVersion = "10.0.26100.1-240331-1435.ge-release",
            WindowsVersion = "10.0.26300.9550",
            SettingsFile = @"C:\Users\demo\AppData\Local\wslc\settings.yaml",
            SessionManagerVersion = "3.1.0",
            SessionCount = 1,
            Sessions = new List<WslcSessionInfo>
            {
                new() { Id = "1", CreatorPid = 36352, DisplayName = "wslcui-fake-Administrator" },
            },
        });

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

    // ---------------- persistent container create/run ----------------

    public Task<ContainerCreateResult> CreateContainerAsync(
        ContainerCreateOptions options, CancellationToken ct = default) =>
        ExecuteCreateAsync(options, run: false, progress: null, ct);

    public Task<ContainerCreateResult> RunContainerAsync(
        ContainerCreateOptions options, IProgress<string>? progress = null, CancellationToken ct = default) =>
        ExecuteCreateAsync(options, run: true, progress, ct);

    private async Task<ContainerCreateResult> ExecuteCreateAsync(
        ContainerCreateOptions options, bool run, IProgress<string>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        var imageRef = options.ImageReference?.Trim() ?? "";
        var preview = imageRef.Length == 0 ? "" : ContainerCommandBuilder.BuildPreview(options, run).PreviewText;
        Interlocked.Increment(ref _createCalls);
        if (options.Image?.SourceKind == ImageSourceKind.SdkSession ||
            options.ImageIdentity?.SourceKind == ImageSourceKind.SdkSession)
        {
            return new ContainerCreateResult
            {
                Outcome = ContainerCreateOutcome.ValidationFailed,
                ImageReference = imageRef,
                Message = "SDK 会话镜像不能直接创建持久化容器；请先在默认会话重新拉取。",
                CommandPreview = preview,
            };
        }
        if (ct.IsCancellationRequested)
        {
            return new ContainerCreateResult
            {
                Outcome = ContainerCreateOutcome.Canceled,
                ImageReference = imageRef,
                Message = "操作在执行前已取消，未创建容器。",
                CommandPreview = preview,
            };
        }

        ContainerCreateResult? precreated = null;
        if (CreateGate is { } gate)
        {
            if (CreateSurvivesCancellation)
                precreated = TryCreateLocked(options, run, preview, progress);
            try
            {
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (precreated is { Created: true })
                {
                    return new ContainerCreateResult
                    {
                        Outcome = ContainerCreateOutcome.Canceled,
                        Created = true,
                        Started = precreated.Started,
                        ExitedImmediately = precreated.ExitedImmediately,
                        ContainerId = precreated.ContainerId,
                        ContainerName = precreated.ContainerName,
                        ImageReference = imageRef,
                        Message = $"已请求取消；检测到容器已创建（{precreated.ContainerName}），不会自动删除，请核实后管理。",
                        CommandPreview = preview,
                    };
                }
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.Canceled,
                    ImageReference = imageRef,
                    Message = "已请求取消，未创建容器。",
                    CommandPreview = preview,
                };
            }
            if (precreated is not null) return precreated;
        }

        if (CreateDelay > TimeSpan.Zero)
        {
            try { await Task.Delay(CreateDelay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (CreateSurvivesCancellation)
                {
                    var precreatedOnDelay = TryCreateLocked(options, run, preview, progress);
                    if (precreatedOnDelay.Created)
                    {
                        return new ContainerCreateResult
                        {
                            Outcome = ContainerCreateOutcome.Canceled,
                            Created = true,
                            Started = precreatedOnDelay.Started,
                            ExitedImmediately = precreatedOnDelay.ExitedImmediately,
                            ContainerId = precreatedOnDelay.ContainerId,
                            ContainerName = precreatedOnDelay.ContainerName,
                            ImageReference = imageRef,
                            Message = $"已请求取消；检测到容器已创建（{precreatedOnDelay.ContainerName}），不会自动删除，请核实后管理。",
                            CommandPreview = preview,
                        };
                    }
                }
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.Canceled,
                    ImageReference = imageRef,
                    Message = "已请求取消，未创建容器。",
                    CommandPreview = preview,
                };
            }
        }
        if (NextCreateError is { } failure)
        {
            NextCreateError = null;
            return new ContainerCreateResult
            {
                Outcome = ContainerCreateOutcome.Failed,
                ImageReference = imageRef,
                Message = "创建容器失败。",
                Error = failure.Message,
                CommandPreview = preview,
            };
        }
        progress?.Report(run ? "正在创建并启动容器…" : "正在创建容器…");
        return TryCreateLocked(options, run, preview, progress);
    }

    private ContainerCreateResult TryCreateLocked(
        ContainerCreateOptions options, bool run, string preview, IProgress<string>? progress)
    {
        var imageRef = options.ImageReference?.Trim() ?? "";
        if (imageRef.Length == 0)
        {
            return new ContainerCreateResult
            {
                Outcome = ContainerCreateOutcome.ValidationFailed,
                Message = "请先选择镜像。",
                CommandPreview = preview,
            };
        }
        lock (_gate)
        {
            var image = options.Image;
            if (options.ImageIdentity is { } identity && options.Image is null)
            {
                var candidate = _images.FirstOrDefault(i => i.SourceKind == identity.SourceKind &&
                    string.Equals(i.Reference, imageRef, StringComparison.Ordinal) &&
                    (identity.NormalizedId.Length == 0 || i.Identity.MatchesStrict(identity)));
                if (candidate is not null)
                    image = candidate;
            }
            if (image is not null)
            {
                if (image.SourceKind != ImageSourceKind.CliDefaultSession)
                    return new ContainerCreateResult
                    {
                        Outcome = ContainerCreateOutcome.ValidationFailed,
                        ImageReference = imageRef,
                        Message = "SDK 会话镜像不能直接创建持久化容器；请先在默认会话重新拉取。",
                        CommandPreview = preview,
                    };
                if (!_images.Any(i => i.SourceKind == ImageSourceKind.CliDefaultSession && i.Identity.MatchesStrict(image)))
                    return new ContainerCreateResult
                    {
                        Outcome = ContainerCreateOutcome.Failed,
                        ImageReference = imageRef,
                        Message = "镜像身份已变化或不存在，已拒绝创建。",
                        CommandPreview = preview,
                    };
            }
            else if (!_images.Any(i => i.SourceKind == ImageSourceKind.CliDefaultSession &&
                                       string.Equals(i.Reference, imageRef, StringComparison.OrdinalIgnoreCase)))
            {
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.Failed,
                    ImageReference = imageRef,
                    Message = "镜像不存在，请先拉取到默认会话。",
                    CommandPreview = preview,
                };
            }

            var name = options.ContainerName?.Trim() ?? "";
            if (name.Length > 0 && _containers.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.Failed,
                    ImageReference = imageRef,
                    Message = $"已存在名为「{name}」的容器。",
                    CommandPreview = preview,
                };

            var network = options.Network?.Trim() ?? "";
            if (network.Length > 0 && !_networks.Any(n =>
                    string.Equals(n.Name, network, StringComparison.OrdinalIgnoreCase)))
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.Failed,
                    ImageReference = imageRef,
                    Message = $"网络「{network}」不存在，请刷新后重新选择。",
                    CommandPreview = preview,
                };

            var hostPorts = new HashSet<int>();
            foreach (var mapping in options.PortMappings ?? new List<ContainerPortMapping>())
            {
                if (mapping is null) continue;
                if (!int.TryParse(mapping.HostPort?.Trim(), out var hostPort)) continue;
                if (OccupiedHostPorts.Contains(hostPort) || hostPorts.Contains(hostPort))
                    return new ContainerCreateResult
                    {
                        Outcome = ContainerCreateOutcome.Failed,
                        ImageReference = imageRef,
                        Message = $"宿主机端口 {hostPort} 已被占用。",
                        CommandPreview = preview,
                    };
                hostPorts.Add(hostPort);
            }

            if (name.Length == 0)
            {
                var suffix = Guid.NewGuid().ToString("N")[..8];
                name = "wslcui-" + suffix;
                while (_containers.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
                    name = "wslcui-" + Guid.NewGuid().ToString("N")[..8];
            }
            var id = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"container|{Guid.NewGuid():N}|{name}"))).ToLowerInvariant();
            while (_containers.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)))
                id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N")))).ToLowerInvariant();

            var failStart = run && FailNextStart;
            if (run) FailNextStart = false;
            var exitImmediately = run && !failStart && ExitImmediatelyAfterStart;
            if (run && !failStart) ExitImmediatelyAfterStart = false;

            var container = new ContainerInfo
            {
                Id = id,
                Name = name,
                Image = imageRef,
                Status = !run || failStart ? "Created" : exitImmediately ? "Exited (0) just now" : "Running",
                CreatedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Ports = run && !failStart && !exitImmediately ? FormatPorts(options) : "—",
            };
            var mounts = (options.VolumeMappings ?? new List<ContainerVolumeMapping>())
                .Where(m => m is not null && (!string.IsNullOrWhiteSpace(m.Source) || !string.IsNullOrWhiteSpace(m.Target)))
                .Select(m =>
                {
                    var isBind = string.Equals(m.Kind, ContainerVolumeMapping.BindKind, StringComparison.OrdinalIgnoreCase);
                    return new ContainerMount
                    {
                        Name = isBind ? "" : m.Source,
                        Source = m.Source,
                        Destination = m.Target,
                        Type = isBind ? "bind" : "volume",
                        ReadWrite = !m.ReadOnly,
                    };
                }).ToList();
            foreach (var tmpfs in options.TmpfsMounts ?? new List<string>())
            {
                if (!string.IsNullOrWhiteSpace(tmpfs))
                    mounts.Add(new ContainerMount { Source = "", Destination = tmpfs.Trim(), Type = "tmpfs", ReadWrite = true });
            }
            container.Mounts = mounts;
            container.MountsLoaded = true;
            _containers.Add(container);
            _mounts[name] = mounts;
            _containerHostPorts[id] = hostPorts;
            _logs[name] = $"[fake logs] container {name} is {container.Status.ToLowerInvariant()}…";
            _logLines[id] = new List<string>
            {
                $"[fake] 容器 {name} 已创建（合成日志，非真实用户日志）",
            };
            AddOrUpdateStatLocked(container);
            progress?.Report($"容器 {name} 已创建。");

            if (!run)
            {
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.CreatedOnly,
                    Created = true,
                    ContainerId = id,
                    ContainerName = name,
                    ImageReference = imageRef,
                    Message = $"容器 {name} 已创建。",
                    CommandPreview = preview,
                };
            }
            if (failStart)
            {
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.CreatedButStartFailed,
                    Created = true,
                    ContainerId = id,
                    ContainerName = name,
                    ImageReference = imageRef,
                    Message = $"容器 {name} 已创建，但未能启动（Created）；可查看日志或重新启动。",
                    Error = "模拟：启动失败",
                    CommandPreview = preview,
                };
            }
            if (exitImmediately)
            {
                return new ContainerCreateResult
                {
                    Outcome = ContainerCreateOutcome.StartedButExited,
                    Created = true,
                    Started = true,
                    ExitedImmediately = true,
                    ContainerId = id,
                    ContainerName = name,
                    ImageReference = imageRef,
                    Message = $"容器 {name} 已启动，但当前已退出（Exited (0)）；可查看日志或重新启动。",
                    CommandPreview = preview,
                };
            }
            return new ContainerCreateResult
            {
                Outcome = ContainerCreateOutcome.Succeeded,
                Created = true,
                Started = true,
                ContainerId = id,
                ContainerName = name,
                ImageReference = imageRef,
                Message = $"容器 {name} 已创建并启动。",
                CommandPreview = preview,
            };
        }
    }

    private void AddOrUpdateStatLocked(ContainerInfo container)
    {
        var existing = _stats.FirstOrDefault(s =>
            string.Equals(s.ContainerId, container.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.Container, container.Name, StringComparison.Ordinal));
        if (existing is null)
        {
            existing = new StatInfo
            {
                ContainerId = container.Id, Container = container.Name, Cpu = "0.00%",
                Mem = "0B / 0B", MemPercent = "0.00%", NetIo = "0B / 0B", BlockIo = "0B / 0B", Pids = "0",
                CpuPercent = 0, MemUsedBytes = 0, HasNumbers = true,
            };
            _stats.Add(existing);
        }
        existing.Cpu = container.IsRunning ? "0.52%" : "0.00%";
        existing.Mem = container.IsRunning ? "14.2MiB / 2GiB" : "0B / 0B";
        existing.MemPercent = container.IsRunning ? "0.69%" : "0.00%";
        existing.NetIo = container.IsRunning ? "1.2kB / 0B" : "0B / 0B";
        existing.BlockIo = "0B / 0B";
        existing.Pids = container.IsRunning ? "12" : "0";
    }

    private static string FormatPorts(ContainerCreateOptions options)
    {
        var specs = (options.PortMappings ?? new List<ContainerPortMapping>())
            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.HostPort) && !string.IsNullOrWhiteSpace(p.ContainerPort))
            .Select(p =>
            {
                var host = string.IsNullOrWhiteSpace(p.HostAddress) ? "0.0.0.0" : p.HostAddress.Trim();
                var proto = string.IsNullOrWhiteSpace(p.Protocol) ? "tcp" : p.Protocol.Trim().ToLowerInvariant();
                return $"{host}:{p.HostPort.Trim()}->{p.ContainerPort.Trim()}/{proto}";
            }).ToList();
        return specs.Count > 0 ? string.Join(", ", specs) : "—";
    }
}
