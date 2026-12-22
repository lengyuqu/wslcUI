using System.Globalization;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// 构建 <c>wslc create</c> / <c>wslc run -d</c> 的结构化 argv。
/// 所有选项名均按本机 wslc 3.1.0.0 的 <c>--help</c> 核实；未设置的可选项不传递。
/// 执行层只消费 <see cref="ContainerCommandPlan.Arguments"/>，预览字符串只供展示/复制。
/// </summary>
public static class ContainerCommandBuilder
{
    public const string CidFilePreviewPlaceholder = "<临时文件>";

    public static ContainerCommandPlan Build(
        ContainerCreateOptions options, bool run, string? cidFilePath = null,
        bool includeFreeTextInPreview = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        var image = options.ImageReference?.Trim() ?? "";
        if (image.Length == 0)
            throw new ArgumentException("镜像引用不能为空。", nameof(options));

        var args = new List<string> { run ? "run" : "create" };
        if (run) args.Add("-d");

        AddOption(args, "--name", options.ContainerName);
        AddOption(args, "--hostname", options.Hostname);
        AddOption(args, "-w", options.WorkingDirectory);
        AddOption(args, "-u", options.User);
        var freeTextIndexes = new List<int>();
        if (!string.IsNullOrWhiteSpace(options.Entrypoint))
        {
            args.Add("--entrypoint");
            args.Add(options.Entrypoint.Trim());
            freeTextIndexes.Add(args.Count - 1);
        }

        AddOption(args, "--network", options.Network);
        foreach (var alias in NonEmpty(options.NetworkAliases))
        {
            args.Add("--network-alias");
            args.Add(alias);
        }
        AddOption(args, "--ip", options.StaticIPv4);

        foreach (var port in options.PortMappings ?? new List<ContainerPortMapping>())
        {
            if (port is null) continue;
            var spec = BuildPortSpec(port);
            if (spec.Length == 0) continue;
            args.Add("-p");
            args.Add(spec);
        }
        if (options.PublishAllExposedPorts) args.Add("-P");

        foreach (var mount in options.VolumeMappings ?? new List<ContainerVolumeMapping>())
        {
            if (mount is null) continue;
            var spec = BuildMountSpec(mount);
            if (spec.Length == 0) continue;
            args.Add("--mount");
            args.Add(spec);
        }
        foreach (var tmpfs in NonEmpty(options.TmpfsMounts))
        {
            args.Add("--tmpfs");
            args.Add(tmpfs);
        }

        var redactedEnv = new List<(int Index, string Key)>();
        foreach (var env in options.EnvironmentVariables ?? new List<ContainerEnvironmentVariable>())
        {
            if (env is null) continue;
            var key = env.Key?.Trim() ?? "";
            var value = env.Value ?? "";
            if (key.Length == 0 && value.Length == 0) continue;
            args.Add("-e");
            var token = key + "=" + value;
            // 预览不显示任何环境变量值：变量名不足以判断值是否敏感，且值可能来自批量粘贴或模板重填。
            redactedEnv.Add((args.Count, key));
            args.Add(token);
        }
        AddOption(args, "--env-file", options.EnvironmentFile);

        foreach (var label in NonEmpty(options.Labels))
        {
            args.Add("-l");
            args.Add(label);
            freeTextIndexes.Add(args.Count - 1);
        }

        AddOption(args, "--cpus", options.CpuLimit);
        AddOption(args, "--memory", options.MemoryLimit);
        AddOption(args, "--shm-size", options.ShmSize);
        AddOption(args, "--gpus", options.GpuDevices);

        if (options.RestartPolicy != ContainerRestartPolicy.No)
        {
            var policy = options.RestartPolicy switch
            {
                ContainerRestartPolicy.OnFailure => "on-failure",
                ContainerRestartPolicy.Always => "always",
                ContainerRestartPolicy.UnlessStopped => "unless-stopped",
                _ => "",
            };
            if (policy.Length > 0)
            {
                var retries = options.RestartMaxRetries?.Trim() ?? "";
                args.Add("--restart");
                args.Add(options.RestartPolicy == ContainerRestartPolicy.OnFailure && retries.Length > 0
                    ? $"{policy}:{retries}"
                    : policy);
            }
        }
        AddOption(args, "--stop-timeout", options.StopTimeout);
        if (options.AutoRemove) args.Add("--rm");

        switch (options.PullPolicy)
        {
            case ContainerPullPolicy.Always:
                args.Add("--pull"); args.Add("always"); break;
            case ContainerPullPolicy.Never:
                args.Add("--pull"); args.Add("never"); break;
            // Missing 是引擎默认值，不强制传递。
        }

        foreach (var dns in NonEmpty(options.DnsServers))
        {
            args.Add("--dns");
            args.Add(dns);
        }

        if (options.DisableHealthCheck)
        {
            args.Add("--no-healthcheck");
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(options.HealthCheckCommand))
            {
                args.Add("--health-cmd");
                args.Add(options.HealthCheckCommand.Trim());
                freeTextIndexes.Add(args.Count - 1);
            }
            AddOption(args, "--health-interval", options.HealthInterval);
            AddOption(args, "--health-timeout", options.HealthTimeout);
            AddOption(args, "--health-retries", options.HealthRetries);
            AddOption(args, "--health-start-period", options.HealthStartPeriod);
        }

        if (cidFilePath is not null)
        {
            args.Add("--cidfile");
            args.Add(cidFilePath);
        }

        args.Add(image);
        var positionalStart = args.Count;
        AddOption(args, "", options.Command, positional: true);
        foreach (var arg in options.CommandArguments ?? new List<string>())
        {
            // 每一项参数独立传递；即使为空字符串也是用户明确给出的一个 argv。
            if (arg is not null) args.Add(arg);
        }
        for (var i = positionalStart; i < args.Count; i++) freeTextIndexes.Add(i);

        var redactedKeys = new List<string>();
        var previewArgs = new List<string>(args);
        foreach (var (index, key) in redactedEnv)
        {
            previewArgs[index] = key + "=••••••";
            redactedKeys.Add(key);
        }
        var redactedFreeText = !includeFreeTextInPreview && freeTextIndexes.Count > 0;
        if (redactedFreeText)
        {
            foreach (var index in freeTextIndexes) previewArgs[index] = "••••••";
        }
        var preview = "wslc " + ContainerCommandPreview.Format(previewArgs);
        if (redactedKeys.Count > 0 && redactedFreeText)
            preview += "   # 已脱敏：环境变量值与命令/参数等自由文本已隐藏；执行前需补充隐藏值；预览不可直接执行";
        else if (redactedKeys.Count > 0)
            preview += "   # 已脱敏：环境变量值已隐藏；执行前需补充隐藏值；预览不可直接执行";
        else if (redactedFreeText)
            preview += "   # 已脱敏：命令/参数/标签/健康检查命令已隐藏；可在预览区勾选显示自由文本；预览不可直接执行";

        return new ContainerCommandPlan(args, preview, redactedKeys.Count > 0 || redactedFreeText,
            redactedKeys, redactedFreeText);
    }

    public static ContainerCommandPlan BuildPreview(
        ContainerCreateOptions options, bool run, bool includeFreeTextInPreview = false) =>
        Build(options, run, CidFilePreviewPlaceholder, includeFreeTextInPreview);

    public static string BuildPortSpec(ContainerPortMapping port)
    {
        var host = port.HostAddress?.Trim() ?? "";
        var hostPort = port.HostPort?.Trim() ?? "";
        var containerPort = port.ContainerPort?.Trim() ?? "";
        if (host.Length == 0 && hostPort.Length == 0 && containerPort.Length == 0) return "";
        var protocol = port.Protocol?.Trim().ToLowerInvariant() ?? "";
        string spec;
        if (hostPort.Length > 0)
            spec = (host.Length > 0 ? host + ":" : "") + hostPort + ":" + containerPort;
        else if (host.Length > 0)
            spec = host + "::" + containerPort; // 指定宿主地址 + 随机宿主机端口
        else
            spec = containerPort;
        if (protocol.Length > 0) spec += "/" + protocol;
        return spec;
    }

    public static string BuildMountSpec(ContainerVolumeMapping mount)
    {
        var source = mount.Source?.Trim() ?? "";
        var target = mount.Target?.Trim() ?? "";
        if (source.Length == 0 && target.Length == 0) return "";
        var type = string.Equals(mount.Kind, ContainerVolumeMapping.BindKind, StringComparison.OrdinalIgnoreCase)
            ? "bind" : "volume";
        var spec = $"type={type},source={source},target={target}";
        if (mount.ReadOnly) spec += ",readonly";
        return spec;
    }

    private static IEnumerable<string> NonEmpty(IEnumerable<string>? values) =>
        (values ?? Enumerable.Empty<string>())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim());

    private static void AddOption(List<string> args, string option, string? value, bool positional = false)
    {
        var v = value?.Trim() ?? "";
        if (v.Length == 0) return;
        if (!positional) args.Add(option);
        args.Add(v);
    }
}

/// <summary>一次命令构建的完整结果：执行用 Arguments；PreviewText 仅展示/复制。</summary>
public sealed record ContainerCommandPlan(
    IReadOnlyList<string> Arguments,
    string PreviewText,
    bool IsRedacted,
    IReadOnlyList<string> RedactedEnvironmentKeys,
    bool RedactedFreeText = false);
