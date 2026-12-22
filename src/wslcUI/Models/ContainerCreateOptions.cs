using wslcUI.Services;

namespace wslcUI.Models;

/// <summary>重启策略。默认 No 不传 --restart，保留引擎默认行为。</summary>
public enum ContainerRestartPolicy
{
    No = 0,
    OnFailure = 1,
    Always = 2,
    UnlessStopped = 3,
}

/// <summary>镜像拉取策略；Missing 为 wslc 默认值，不强制传递 --pull。</summary>
public enum ContainerPullPolicy
{
    Missing = 0,
    Always = 1,
    Never = 2,
}

/// <summary>持久化容器创建/运行的完整参数集合。未设置的可选字段保持默认，不传给 CLI。</summary>
public sealed class ContainerCreateOptions
{
    // ---- 镜像与基本配置 ----
    public ImageInfo? Image { get; set; }
    public ImageIdentity? ImageIdentity { get; set; }
    public string ImageReference { get; set; } = "";
    public string ContainerName { get; set; } = "";
    public string Command { get; set; } = "";
    /// <summary>逐项参数；每项作为独立 argv 传递，绝不做空格拆分。</summary>
    public List<string> CommandArguments { get; set; } = new();
    public string Entrypoint { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public string User { get; set; } = "";
    public string Hostname { get; set; } = "";

    // ---- 网络 ----
    public string Network { get; set; } = "";
    public List<string> NetworkAliases { get; set; } = new();
    public string StaticIPv4 { get; set; } = "";
    public List<ContainerPortMapping> PortMappings { get; set; } = new();
    public bool PublishAllExposedPorts { get; set; }

    // ---- 存储 ----
    public List<ContainerVolumeMapping> VolumeMappings { get; set; } = new();
    public List<string> TmpfsMounts { get; set; } = new();

    // ---- 环境与元数据 ----
    public List<ContainerEnvironmentVariable> EnvironmentVariables { get; set; } = new();
    public string EnvironmentFile { get; set; } = "";
    public List<string> Labels { get; set; } = new();

    // ---- 资源限制 ----
    public string CpuLimit { get; set; } = "";
    public string MemoryLimit { get; set; } = "";
    public string ShmSize { get; set; } = "";
    public string GpuDevices { get; set; } = "";
    public List<string> DnsServers { get; set; } = new();

    // ---- 生命周期 ----
    public ContainerRestartPolicy RestartPolicy { get; set; } = ContainerRestartPolicy.No;
    public string RestartMaxRetries { get; set; } = "";
    public string StopTimeout { get; set; } = "";
    public bool AutoRemove { get; set; }
    public ContainerPullPolicy PullPolicy { get; set; } = ContainerPullPolicy.Missing;

    // ---- 健康检查 ----
    public string HealthCheckCommand { get; set; } = "";
    public string HealthInterval { get; set; } = "";
    public string HealthTimeout { get; set; } = "";
    public string HealthRetries { get; set; } = "";
    public string HealthStartPeriod { get; set; } = "";
    public bool DisableHealthCheck { get; set; }
}
