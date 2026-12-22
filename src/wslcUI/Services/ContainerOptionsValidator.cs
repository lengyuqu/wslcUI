using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using wslcUI.Models;

namespace wslcUI.Services;

public enum ContainerValidationSeverity
{
    Info,
    Warning,
    Error,
}

public sealed record ContainerValidationIssue(
    ContainerValidationSeverity Severity,
    string Field,
    string Message);

public sealed class ContainerValidationResult
{
    public IReadOnlyList<ContainerValidationIssue> Issues { get; init; } = Array.Empty<ContainerValidationIssue>();
    public bool IsValid => Issues.All(i => i.Severity != ContainerValidationSeverity.Error);
    public IReadOnlyList<ContainerValidationIssue> Errors =>
        Issues.Where(i => i.Severity == ContainerValidationSeverity.Error).ToList();
    public IReadOnlyList<ContainerValidationIssue> Warnings =>
        Issues.Where(i => i.Severity == ContainerValidationSeverity.Warning).ToList();
    public IReadOnlyList<ContainerValidationIssue> Infos =>
        Issues.Where(i => i.Severity == ContainerValidationSeverity.Info).ToList();

    public string ErrorsFor(string field) => string.Join("；",
        Issues.Where(i => i.Severity == ContainerValidationSeverity.Error &&
                          string.Equals(i.Field, field, StringComparison.Ordinal))
              .Select(i => i.Message));

    public string WarningsFor(string field) => string.Join("；",
        Issues.Where(i => i.Severity == ContainerValidationSeverity.Warning &&
                          string.Equals(i.Field, field, StringComparison.Ordinal))
              .Select(i => i.Message));
}

/// <summary>
/// 容器创建参数的纯逻辑校验器。不启动进程、不修改资源；错误定位到字段，
/// 区分必须修复的 Error、可继续的 Warning 和 Info。
/// </summary>
public static class ContainerOptionsValidator
{
    private static readonly Regex ContainerNamePattern = new(
        @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly Regex EnvKeyPattern = new(
        @"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex SizePattern = new(
        @"\A(?<num>\d+(?:\.\d+)?)\s*(?<unit>[kKmMgGtTpPeE]?[iI]?[bB]?)\z", RegexOptions.CultureInvariant);
    private static readonly Regex DurationPattern = new(
        @"\A(?:(?:\d+(?:\.\d+)?)(?:ns|us|µs|ms|s|m|h))+\z", RegexOptions.CultureInvariant);
    private static readonly Regex GpuPattern = new(
        @"\A(?:all|\d+(?:,\d+)*|[A-Za-z0-9_.-]+(?:=[A-Za-z0-9_.,-]+)?)\z", RegexOptions.CultureInvariant);

    public static ContainerValidationResult Validate(
        ContainerCreateOptions options,
        IReadOnlyCollection<string>? existingContainerNames = null,
        IReadOnlyCollection<string>? existingNetworks = null,
        IReadOnlyCollection<string>? existingVolumes = null,
        IReadOnlyCollection<int>? knownOccupiedHostPorts = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var issues = new List<ContainerValidationIssue>();
        void Error(string field, string message) =>
            issues.Add(new(ContainerValidationSeverity.Error, field, message));
        void Warn(string field, string message) =>
            issues.Add(new(ContainerValidationSeverity.Warning, field, message));
        void Info(string field, string message) =>
            issues.Add(new(ContainerValidationSeverity.Info, field, message));

        // ---------------- 镜像 ----------------
        var imageRef = options.ImageReference?.Trim() ?? "";
        if (imageRef.Length == 0)
            Error("Image", "请选择镜像或填写镜像完整引用。");
        else if (imageRef.Any(char.IsWhiteSpace))
            Error("Image", "镜像引用不能包含空白字符。");
        else if (imageRef.Contains("...", StringComparison.Ordinal) || imageRef.Contains('@'))
            Error("Image", "请使用明确的 repo:tag 镜像引用，不接受摘要引用或缩写。");

        if (options.ImageIdentity is { } identity)
        {
            if (identity.SourceKind == ImageSourceKind.SdkSession)
                Error("Image", "该镜像仅存在于 SDK 会话，不能直接创建持久化容器；请先在默认会话重新拉取。");
            else if (identity.SourceKind == ImageSourceKind.Unknown)
                Error("Image", "镜像来源未知，无法确认创建目标。");
            else if (identity.SourceKind == ImageSourceKind.CliDefaultSession)
            {
                if (!string.IsNullOrWhiteSpace(identity.Reference) &&
                    !string.Equals(identity.Reference, imageRef, StringComparison.Ordinal))
                    Error("Image", "镜像引用与所选镜像身份不一致，请重新选择。");
                if (string.IsNullOrWhiteSpace(identity.Id) && string.IsNullOrWhiteSpace(identity.Digest))
                    Warn("Image", "手动输入的镜像引用尚未与本地镜像列表核对内容身份；创建时将由引擎按引用/拉取策略解析。");
            }
        }
        else if (imageRef.Length > 0)
        {
            Warn("Image", "手动输入的镜像引用尚未与本地镜像列表核对内容身份；创建时将由引擎按引用/拉取策略解析。");
        }

        // ---------------- 容器名称 ----------------
        var name = options.ContainerName?.Trim() ?? "";
        if (name.Length > 0 && !ContainerNamePattern.IsMatch(name))
            Error("Name", "容器名称需以字母或数字开头，只能包含字母、数字、下划线、点和连字符（最长 128）。");
        if (name.Length > 0 && existingContainerNames is not null &&
            existingContainerNames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
            Error("Name", $"已存在名为「{name}」的容器，请更换名称。");
        if (name.Length == 0) Info("Name", "未填写容器名称时由引擎自动命名。");

        var hostname = options.Hostname?.Trim() ?? "";
        if (hostname.Length > 0 && (hostname.Any(char.IsWhiteSpace) || hostname.Length > 253))
            Error("Hostname", "主机名不能包含空白字符且长度不能超过 253。");

        var workdir = options.WorkingDirectory?.Trim() ?? "";
        if (workdir.Length > 0 && !workdir.StartsWith('/'))
            Error("WorkingDirectory", "容器内工作目录必须是 Linux 绝对路径（以 / 开头）。");

        var entrypoint = options.Entrypoint?.Trim() ?? "";
        if (entrypoint.Any(char.IsControl))
            Error("Entrypoint", "Entrypoint 不能包含控制字符。");

        // ---------------- 端口 ----------------
        ValidatePorts(options.PortMappings, knownOccupiedHostPorts, Error, Warn);
        if (options.PublishAllExposedPorts)
            Info("Ports", "将自动发布镜像声明的全部暴露端口；实际宿主机绑定由引擎决定，请留意暴露范围。");

        // ---------------- 网络 ----------------
        var network = options.Network?.Trim() ?? "";
        if (network.Length > 0 && existingNetworks is not null &&
            !existingNetworks.Contains(network, StringComparer.OrdinalIgnoreCase))
            Error("Network", $"网络「{network}」不存在，请刷新网络列表后重新选择。");
        foreach (var alias in options.NetworkAliases ?? new List<string>())
        {
            var a = alias?.Trim() ?? "";
            if (a.Length == 0) continue;
            if (a.Any(char.IsWhiteSpace)) Error("NetworkAliases", $"网络别名「{a}」不能包含空白字符。");
            if (a.Length > 0 && network.Length == 0)
                Warn("NetworkAliases", "设置了网络别名但未选择网络；别名可能不会生效。");
        }
        var ip = options.StaticIPv4?.Trim() ?? "";
        if (ip.Length > 0)
        {
            if (!IPAddress.TryParse(ip, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
                Error("StaticIPv4", "静态 IPv4 地址格式无效（例如 172.18.0.10）。");
            else if (network.Length == 0)
                Warn("StaticIPv4", "指定静态 IPv4 通常需要选择自定义网络；默认网络可能拒绝该配置。");
        }

        // ---------------- 存储 ----------------
        ValidateMounts(options, existingVolumes, Error, Warn, Info);

        // ---------------- 环境变量 / 标签 ----------------
        var envKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var env in options.EnvironmentVariables ?? new List<ContainerEnvironmentVariable>())
        {
            if (env is null) continue;
            var key = env.Key?.Trim() ?? "";
            var value = env.Value ?? "";
            if (key.Length == 0 && value.Length == 0) continue;
            if (key.Length == 0)
            {
                Error("Environment", "环境变量名称不能为空。");
                continue;
            }
            if (!EnvKeyPattern.IsMatch(key))
                Error("Environment", $"环境变量名称「{key}」无效：需以字母或下划线开头，仅含字母、数字、下划线。");
            if (!envKeys.Add(key))
                Error("Environment", $"环境变量「{key}」重复出现，请只保留一条。");
            if (value.Any(c => c is '\r' or '\n' or '\0'))
                Error("Environment", $"环境变量「{key}」的值包含换行或 NUL；请改用环境变量文件。");
        }
        var envFile = options.EnvironmentFile?.Trim() ?? "";
        if (envFile.Length > 0 && !File.Exists(envFile))
            Error("EnvironmentFile", $"环境变量文件不存在：{envFile}");
        if ((options.EnvironmentVariables ?? new List<ContainerEnvironmentVariable>())
            .Any(e => e is not null && (e.IsSensitive || !string.IsNullOrEmpty(e.Value))))
            Info("Environment", "环境变量通过 CLI 参数传递时可能出现在进程命令行中；请勿在共享机器上使用敏感值，必要时改用环境变量文件。");

        var labels = options.Labels ?? new List<string>();
        var (_, labelError) = LabelParser.Parse(string.Join("\n", labels));
        if (labelError is not null) Error("Labels", labelError);

        // ---------------- 资源限制 ----------------
        var cpu = options.CpuLimit?.Trim() ?? "";
        if (cpu.Length > 0)
        {
            if (!decimal.TryParse(cpu, NumberStyles.Float, CultureInfo.InvariantCulture, out var c) || c <= 0)
                Error("CpuLimit", "CPU 核数必须是大于 0 的数字（支持小数，如 0.5）。");
        }
        ValidateSize(options.MemoryLimit, "MemoryLimit", "内存限制", Error);
        ValidateSize(options.ShmSize, "ShmSize", "共享内存大小", Error);
        var gpu = options.GpuDevices?.Trim() ?? "";
        if (gpu.Length > 0 && !GpuPattern.IsMatch(gpu))
            Error("GpuDevices", "GPU 选项格式无效（当前后端帮助仅明确示例 all；其他设备选择需实测）。");
        if (gpu.Length > 0)
            Info("GpuDevices", "GPU 支持依赖宿主机与引擎兼容性，真实后端行为待隔离环境验证。");
        foreach (var dns in options.DnsServers ?? new List<string>())
        {
            var d = dns?.Trim() ?? "";
            if (d.Length == 0) continue;
            if (!IPAddress.TryParse(d, out _)) Error("Dns", $"DNS 地址「{d}」格式无效。");
        }

        // ---------------- 生命周期 ----------------
        var retries = options.RestartMaxRetries?.Trim() ?? "";
        if (retries.Length > 0)
        {
            if (options.RestartPolicy != ContainerRestartPolicy.OnFailure)
                Error("RestartPolicy", "失败重试次数只适用于 on-failure 重启策略。");
            else if (!int.TryParse(retries, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 0)
                Error("RestartPolicy", "失败重试次数必须是非负整数。");
        }
        var stopTimeout = options.StopTimeout?.Trim() ?? "";
        if (stopTimeout.Length > 0 &&
            (!int.TryParse(stopTimeout, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var t) || t < -1))
            Error("StopTimeout", "停止超时必须是大于等于 -1 的整数秒（-1 表示无超时）。");
        if (options.AutoRemove && options.RestartPolicy != ContainerRestartPolicy.No)
            Error("AutoRemove", "自动删除（--rm）与重启策略不能同时启用。");
        if (options.AutoRemove)
            Warn("AutoRemove", "启用自动删除后，容器退出会被引擎移除，可能无法再查看其日志或重新启动。");

        // ---------------- 健康检查 ----------------
        var healthFields = new[]
        {
            options.HealthCheckCommand, options.HealthInterval, options.HealthTimeout,
            options.HealthRetries, options.HealthStartPeriod,
        };
        var hasHealth = healthFields.Any(v => !string.IsNullOrWhiteSpace(v));
        if (options.DisableHealthCheck && hasHealth)
            Error("Health", "禁用镜像自带健康检查与自定义健康检查参数不能同时设置。");
        if (!options.DisableHealthCheck)
        {
            if (hasHealth && string.IsNullOrWhiteSpace(options.HealthCheckCommand))
                Error("Health", "填写健康检查间隔/超时/重试等参数前，请先填写健康检查命令。");
            if (!string.IsNullOrWhiteSpace(options.HealthInterval) && !IsPositiveDuration(options.HealthInterval))
                Error("Health", "健康检查间隔格式无效（例如 30s 或 1m30s）。");
            if (!string.IsNullOrWhiteSpace(options.HealthTimeout) && !IsPositiveDuration(options.HealthTimeout))
                Error("Health", "健康检查超时格式无效（例如 30s 或 1m30s）。");
            if (!string.IsNullOrWhiteSpace(options.HealthStartPeriod) && !IsPositiveDuration(options.HealthStartPeriod))
                Error("Health", "启动宽限时间格式无效（例如 30s 或 1m30s）。");
            if (!string.IsNullOrWhiteSpace(options.HealthRetries) &&
                (!int.TryParse(options.HealthRetries.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var hr) || hr <= 0))
                Error("Health", "健康检查重试次数必须是正整数。");
        }

        // ---------------- 拉取策略 ----------------
        if (!Enum.IsDefined(options.PullPolicy))
            Error("PullPolicy", "镜像拉取策略无效。");

        return new ContainerValidationResult { Issues = issues };
    }

    private static void ValidatePorts(
        List<ContainerPortMapping>? ports, IReadOnlyCollection<int>? occupied,
        Action<string, string> error, Action<string, string> warn)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hostBindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var containerBindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var port in ports ?? new List<ContainerPortMapping>())
        {
            if (port is null) continue;
            var host = port.HostAddress?.Trim() ?? "";
            var hp = port.HostPort?.Trim() ?? "";
            var cp = port.ContainerPort?.Trim() ?? "";
            var proto = (port.Protocol?.Trim() ?? "tcp").ToLowerInvariant();
            if (host.Length == 0 && hp.Length == 0 && cp.Length == 0) continue;

            if (proto is not ("tcp" or "udp"))
                error("Ports", $"端口协议「{port.Protocol}」无效，只支持 TCP 或 UDP。");
            if (!int.TryParse(cp, NumberStyles.None, CultureInfo.InvariantCulture, out var cpn) || cpn is < 1 or > 65535)
                error("Ports", $"容器端口「{cp}」无效，必须在 1～65535 之间。");
            var hasHostPort = hp.Length > 0;
            var hpn = 0;
            if (hasHostPort && (!int.TryParse(hp, NumberStyles.None, CultureInfo.InvariantCulture, out hpn) || hpn is < 1 or > 65535))
                error("Ports", $"宿主机端口「{hp}」无效，必须在 1～65535 之间。");
            if (host.Length > 0)
            {
                if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                {
                    // localhost 是常见绑定写法；保留给后端解析。
                }
                else if (!IPAddress.TryParse(host.Trim('[', ']'), out _))
                    error("Ports", $"宿主机地址「{host}」不是有效的 IP 地址。");
                if (host is "0.0.0.0" or "::" || host == "[::]")
                    warn("Ports", $"绑定 {host} 会监听所有网卡，可能允许其他设备访问该端口；如无必要请改用 127.0.0.1。");
            }
            if (proto is not ("tcp" or "udp")) continue;
            var spec = ContainerCommandBuilder.BuildPortSpec(port);
            if (!seen.Add(spec))
                error("Ports", $"端口映射 {spec} 重复。");
            if (cpn is >= 1 and <= 65535)
            {
                if (hasHostPort && hpn is >= 1 and <= 65535)
                {
                    var hostKey = $"{host}|{hpn}/{proto}";
                    if (!hostBindings.Add(hostKey))
                        error("Ports", $"宿主机端口 {host}:{hpn}/{proto} 被多个映射重复使用。");
                    if (occupied is not null && occupied.Contains(hpn) &&
                        !string.Equals(host, "127.0.0.1", StringComparison.Ordinal) &&
                        !string.Equals(host, "::1", StringComparison.Ordinal))
                        warn("Ports", $"宿主机端口 {hpn} 已知可能被占用；仅作提示，实际可用性以创建时引擎检查为准。");
                }
                var containerKey = $"{cpn}/{proto}";
                if (!containerBindings.Add(containerKey))
                    error("Ports", $"容器端口 {cpn}/{proto} 被多个映射重复使用。");
            }
        }
    }

    private static void ValidateMounts(
        ContainerCreateOptions options, IReadOnlyCollection<string>? existingVolumes,
        Action<string, string> error, Action<string, string> warn, Action<string, string> info)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mount in options.VolumeMappings ?? new List<ContainerVolumeMapping>())
        {
            if (mount is null) continue;
            var source = mount.Source?.Trim() ?? "";
            var target = mount.Target?.Trim() ?? "";
            if (source.Length == 0 && target.Length == 0) continue;
            var isBind = string.Equals(mount.Kind, ContainerVolumeMapping.BindKind, StringComparison.OrdinalIgnoreCase);
            if (source.Length == 0)
                error("Mounts", "挂载来源不能为空。");
            if (target.Length == 0 || !target.StartsWith('/'))
                error("Mounts", $"容器挂载目标「{target}」无效：必须是 Linux 绝对路径（以 / 开头）。");
            else if (target.Contains('\0') || target.Any(char.IsWhiteSpace))
                error("Mounts", $"容器挂载目标「{target}」不能包含空白或 NUL 字符。");
            else if (!targets.Add(target))
                error("Mounts", $"容器挂载目标「{target}」重复，请只保留一条。");
            if (isBind && source.Length > 0)
            {
                if (!Path.IsPathFullyQualified(source))
                    error("Mounts", $"本地目录「{source}」必须是绝对路径（例如 D:\\projects\\web）。");
                else if (!Directory.Exists(source))
                    error("Mounts", $"本地目录不存在：{source}");
            }
            else if (source.Length > 0)
            {
                if (source.Any(char.IsWhiteSpace) || source.Contains('/') || source.Contains('\\'))
                    error("Mounts", $"命名卷名称「{source}」无效。");
                else if (existingVolumes is not null && !existingVolumes.Contains(source, StringComparer.Ordinal))
                    warn("Mounts", $"命名卷「{source}」不在当前已知卷列表中；本操作不会自动创建卷，创建容器可能失败。");
            }
        }
        foreach (var tmpfs in options.TmpfsMounts ?? new List<string>())
        {
            var t = tmpfs?.Trim() ?? "";
            if (t.Length == 0) continue;
            if (!t.StartsWith('/'))
                error("Mounts", $"tmpfs 挂载目标「{t}」必须是 Linux 绝对路径。");
            else if (!targets.Add(t))
                error("Mounts", $"挂载目标「{t}」重复。");
        }
        if ((options.VolumeMappings?.Count ?? 0) > 0)
            info("Mounts", "命名卷必须已存在；本操作不会创建、修改或删除任何卷或宿主机目录。");
    }

    private static void ValidateSize(string? value, string field, string label, Action<string, string> error)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0) return;
        var m = SizePattern.Match(text);
        if (!m.Success)
        {
            error(field, $"{label}格式无效（例如 512M、1G、256MiB）。");
            return;
        }
        if (!double.TryParse(m.Groups["num"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n <= 0)
            error(field, $"{label}必须大于 0。");
    }

    private static bool IsPositiveDuration(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0 || !DurationPattern.IsMatch(text)) return false;
        // 只要含任意非零数字段即视为正值；0s/0m 被拒绝。
        return Regex.IsMatch(text, @"[1-9]");
    }
}
