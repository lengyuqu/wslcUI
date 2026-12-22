using System.Text.Json;
using System.Text.Json.Serialization;
using wslcUI.Services;

namespace wslcUI.Models;

/// <summary>
/// 容器创建配置模板（v1）。模板独立于主题等普通设置，存于用户应用数据目录下的
/// templates 目录；单个模板一个 JSON 文件。环境变量只保存键名与敏感标记，绝不保存值；
/// 命令/参数/Entrypoint/标签/健康检查等自由文本默认不保存，需保存时由用户逐次显式选择。
/// </summary>
public sealed class ContainerTemplate
{
    public int SchemaVersion { get; set; } = ContainerTemplateSchemaMigrator.CurrentVersion;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public ContainerTemplateImageSnapshot? Image { get; set; }

    // ---- 基本配置 ----
    public string ContainerName { get; set; } = "";
    public string Hostname { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public string User { get; set; } = "";
    public string Command { get; set; } = "";
    public List<string> CommandArguments { get; set; } = new();
    public string Entrypoint { get; set; } = "";

    // ---- 端口与网络 ----
    public string Network { get; set; } = "";
    public List<string> NetworkAliases { get; set; } = new();
    public string StaticIPv4 { get; set; } = "";
    public List<ContainerTemplatePortMapping> PortMappings { get; set; } = new();
    public bool PublishAllExposedPorts { get; set; }

    // ---- 存储 ----
    public List<ContainerTemplateVolumeMapping> VolumeMappings { get; set; } = new();
    public List<string> TmpfsMounts { get; set; } = new();

    // ---- 环境与元数据 ----
    /// <summary>只保存环境变量键名与敏感标记；值永不写入模板文件。</summary>
    public List<ContainerTemplateEnvironmentKey> EnvironmentKeys { get; set; } = new();
    public string EnvironmentFile { get; set; } = "";
    public List<string> Labels { get; set; } = new();

    // ---- 资源限制 ----
    public string CpuLimit { get; set; } = "";
    public string MemoryAmount { get; set; } = "";
    public string MemoryUnit { get; set; } = "M";
    public string ShmAmount { get; set; } = "";
    public string ShmUnit { get; set; } = "M";
    public string GpuDevices { get; set; } = "";
    public List<string> DnsServers { get; set; } = new();

    // ---- 生命周期 ----
    public string RestartPolicy { get; set; } = "no";
    public string RestartMaxRetries { get; set; } = "";
    public string StopTimeout { get; set; } = "";
    public bool AutoRemove { get; set; }
    public string PullPolicy { get; set; } = "missing";

    // ---- 健康检查（命令与时间参数仅在显式选择保存自由文本时写入） ----
    public string HealthCheckCommand { get; set; } = "";
    public string HealthInterval { get; set; } = "";
    public string HealthTimeout { get; set; } = "";
    public string HealthRetries { get; set; } = "";
    public string HealthStartPeriod { get; set; } = "";
    public bool DisableHealthCheck { get; set; }

    /// <summary>保存时是否明确选择包含命令/参数/Entrypoint/标签/健康检查配置。</summary>
    public bool IncludeFreeText { get; set; }

    /// <summary>保留未知字段（例如更新版本写入的扩展），重命名等重写时不静默丢弃。</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    [JsonIgnore]
    public string UpdatedAtDisplay => UpdatedAt == default
        ? "—"
        : UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    [JsonIgnore]
    public string CreatedAtDisplay => CreatedAt == default
        ? "—"
        : CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    [JsonIgnore]
    public string ImageDisplay => Image is null || string.IsNullOrWhiteSpace(Image.Reference)
        ? "（未保存镜像引用）"
        : $"{Image.Reference} · {Image.SourceLabel}";

    [JsonIgnore]
    public string Summary =>
        $"端口 {PortMappings?.Count ?? 0} · 挂载 {VolumeMappings?.Count ?? 0} · " +
        $"环境变量 {EnvironmentKeys?.Count ?? 0} · 标签 {Labels?.Count ?? 0}";

    [JsonIgnore]
    public string PolicySummary => IncludeFreeText
        ? "环境变量仅保存键名（值需重新输入）；命令/参数/Entrypoint/标签/健康检查配置已按保存时选择包含。"
        : "环境变量仅保存键名（值需重新输入）；命令/参数/Entrypoint/标签/健康检查配置未保存，需重新填写。";
}

/// <summary>
/// 模板中保存的镜像展示/历史快照。它只用于加载后的来源与内容复验，绝不作为当前可信镜像身份
/// 直接交给创建命令；创建前仍由现有后端链路重新查询并严格复验。
/// </summary>
public sealed class ContainerTemplateImageSnapshot
{
    public string Reference { get; set; } = "";
    public string Repository { get; set; } = "";
    public string Tag { get; set; } = "";
    public ImageSourceKind SourceKind { get; set; } = ImageSourceKind.CliDefaultSession;
    public string Session { get; set; } = "default";
    public string Id { get; set; } = "";
    public string Digest { get; set; } = "";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    [JsonIgnore]
    public string SourceLabel => SourceKind switch
    {
        ImageSourceKind.CliDefaultSession => "CLI 默认会话",
        ImageSourceKind.SdkSession => "SDK 会话",
        _ => "来源未知",
    };

    public static ContainerTemplateImageSnapshot FromImage(ImageInfo image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new ContainerTemplateImageSnapshot
        {
            Reference = image.Reference,
            Repository = image.Repository,
            Tag = image.Tag,
            SourceKind = image.SourceKind,
            Session = image.Session,
            Id = image.Id,
            Digest = image.Digest,
        };
    }

    public ImageIdentity ToIdentity() => new(SourceKind, Session, Id, Digest, Repository, Tag, Reference);
}

public sealed class ContainerTemplatePortMapping
{
    public string HostAddress { get; set; } = "127.0.0.1";
    public string HostPort { get; set; } = "";
    public string ContainerPort { get; set; } = "80";
    public string Protocol { get; set; } = "tcp";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class ContainerTemplateVolumeMapping
{
    public string Kind { get; set; } = ContainerVolumeMapping.NamedVolumeKind;
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public bool ReadOnly { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class ContainerTemplateEnvironmentKey
{
    public string Key { get; set; } = "";
    public bool IsSensitive { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}
