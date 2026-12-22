namespace wslcUI.Models;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>
/// 容器诊断视图状态。与具体 UI 控件解耦，由 <c>ContainerDiagnosticsViewModel</c> 和
/// <c>ContainerInspectParser</c> 共同产出；其中 <see cref="Idle"/> 只表示尚未选择目标。
/// </summary>
public enum ContainerDiagnosticsState
{
    Idle,
    Loading,
    Success,
    Partial,
    NotConfigured,
    Unsupported,
    TargetInvalid,
    QueryFailed,
}

/// <summary>健康检查状态。必须区分“未配置”与“拿不到/未知”，不能用未知冒充不健康。</summary>
public enum ContainerHealthStatus
{
    Unavailable,
    NotConfigured,
    Starting,
    Healthy,
    Unhealthy,
    Unknown,
}

/// <summary>单个白名单字段的可用性。</summary>
public enum DiagnosticFieldAvailability
{
    Available,
    Unavailable,
    Invalid,
}

/// <summary>容器网络摘要（只保留网络名与地址/网关等白名单字段）。</summary>
public sealed record ContainerNetworkSummary
{
    public string Name { get; init; } = "";
    public string IpAddress { get; init; } = "";
    public string Gateway { get; init; } = "";

    public string Display
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(Name) ? "（未命名网络）" : Name;
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(IpAddress)) parts.Add($"IP {IpAddress}");
            if (!string.IsNullOrWhiteSpace(Gateway)) parts.Add($"网关 {Gateway}");
            return parts.Count == 0 ? name : $"{name} · {string.Join(" · ", parts)}";
        }
    }
}

/// <summary>容器端口摘要（容器端口 + 可选宿主绑定）。</summary>
public sealed record ContainerPortSummary
{
    public string ContainerPort { get; init; } = "";
    public string HostIp { get; init; } = "";
    public string HostPort { get; init; } = "";

    public string Display
    {
        get
        {
            var container = string.IsNullOrWhiteSpace(ContainerPort) ? "未知端口" : ContainerPort;
            if (string.IsNullOrWhiteSpace(HostPort)) return $"{container}（未发布到宿主）";
            var host = string.IsNullOrWhiteSpace(HostIp) ? HostPort : $"{HostIp}:{HostPort}";
            return $"{host} → {container}";
        }
    }
}

/// <summary>
/// inspect 的安全诊断投影。**不包含**环境变量、命令参数、标签、健康检查输出原文、
/// State.Error 原文或原始 JSON；只包含白名单字段。新增属性前先确认不会把敏感原文带入 UI。
/// </summary>
public sealed record ContainerDiagnosticsSnapshot
{
    public string TargetId { get; init; } = "";
    public string TargetName { get; init; } = "";
    public string? InspectId { get; init; }
    public string? InspectName { get; init; }
    public bool? IsRunning { get; init; }
    public string StateStatus { get; init; } = "";

    public DiagnosticFieldAvailability ExitCodeAvailability { get; init; } = DiagnosticFieldAvailability.Unavailable;
    public int? ExitCode { get; init; }
    public DiagnosticFieldAvailability StartedAtAvailability { get; init; } = DiagnosticFieldAvailability.Unavailable;
    public DateTimeOffset? StartedAt { get; init; }
    public DiagnosticFieldAvailability FinishedAtAvailability { get; init; } = DiagnosticFieldAvailability.Unavailable;
    public DateTimeOffset? FinishedAt { get; init; }
    public DiagnosticFieldAvailability RestartCountAvailability { get; init; } = DiagnosticFieldAvailability.Unavailable;
    public int? RestartCount { get; init; }

    public ContainerHealthStatus HealthStatus { get; init; } = ContainerHealthStatus.Unavailable;
    public int? LastHealthExitCode { get; init; }
    public DateTimeOffset? LastHealthCheckedAt { get; init; }
    public int? HealthFailingStreak { get; init; }

    public string? Image { get; init; }
    public bool NetworksAvailable { get; init; }
    public IReadOnlyList<ContainerNetworkSummary> Networks { get; init; } = Array.Empty<ContainerNetworkSummary>();
    public string NetworkMode { get; init; } = "";
    public bool PortsAvailable { get; init; }
    public IReadOnlyList<ContainerPortSummary> Ports { get; init; } = Array.Empty<ContainerPortSummary>();
    public bool MountsAvailable { get; init; }
    public int MountsInvalidCount { get; init; }
    public IReadOnlyList<ContainerMount> Mounts { get; init; } = Array.Empty<ContainerMount>();
    /// <summary>诊断摘要用安全挂载描述：不包含 bind 宿主 Source 路径。</summary>
    public IReadOnlyList<string> MountSummaries { get; init; } = Array.Empty<string>();

    public bool ResourceConfigAvailable { get; init; }
    public IReadOnlyList<string> ResourceLimitLines { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> MissingFields { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> InvalidFields { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
    public bool HasRecognizedFields { get; init; }

    /// <summary>解析器根据字段完整度推导的状态；ViewModel 还会叠加列表身份/运行状态复核结果。</summary>
    public ContainerDiagnosticsState ParsedState { get; init; } = ContainerDiagnosticsState.Partial;

    public bool HasHealthResult => HealthStatus is ContainerHealthStatus.Healthy
        or ContainerHealthStatus.Unhealthy or ContainerHealthStatus.Starting;
}

/// <summary>一次 inspect 的共享结果：同时供旧 Mounts 关联和新诊断模型使用。</summary>
public sealed record ContainerInspectSnapshot
{
    public ContainerDiagnosticsSnapshot Diagnostics { get; init; } = new();
    public IReadOnlyList<ContainerMount> Mounts => Diagnostics.Mounts;
    public bool MountsAvailable => Diagnostics.MountsAvailable;
    public int MountsInvalidCount => Diagnostics.MountsInvalidCount;
}

/// <summary>诊断模型与 ViewModel 共用的安全格式化函数（不依赖任何 UI 类型）。</summary>
public static class ContainerDiagnosticsFormat
{
    public static string FormatTimestamp(DateTimeOffset? value)
    {
        if (value is null) return "不可用";
        var v = value.Value;
        if (v == DateTimeOffset.MinValue || v.Year <= 1) return "不可用";
        return v.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
    }

    public static string FormatBytes(long? bytes)
    {
        if (bytes is null) return "不可用";
        if (bytes.Value <= 0) return "未设置";
        var value = (double)bytes.Value;
        string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        var text = unit == 0
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString(value >= 100 ? "0.#" : "0.##", CultureInfo.InvariantCulture);
        return $"{text} {units[unit]}";
    }

    public static string FormatCpu(double? cores)
    {
        if (cores is null) return "不可用";
        if (cores.Value <= 0) return "未设置";
        return cores.Value.ToString("0.##", CultureInfo.InvariantCulture) + " 核";
    }

    public static string FormatCount(int? count, string suffix = "")
    {
        if (count is null) return "不可用";
        return count.Value.ToString(CultureInfo.InvariantCulture) + suffix;
    }

    public static string HealthLabel(ContainerHealthStatus status) => status switch
    {
        ContainerHealthStatus.NotConfigured => "未配置健康检查",
        ContainerHealthStatus.Starting => "检查中",
        ContainerHealthStatus.Healthy => "健康",
        ContainerHealthStatus.Unhealthy => "不健康",
        ContainerHealthStatus.Unknown => "未知",
        _ => "不可用",
    };

    public static string HealthSummary(ContainerDiagnosticsSnapshot? snapshot)
    {
        if (snapshot is null) return "";
        if (snapshot.HealthStatus == ContainerHealthStatus.NotConfigured)
            return "该容器未配置健康检查。";
        if (snapshot.HealthStatus == ContainerHealthStatus.Unavailable)
            return "后端未提供可识别的健康检查数据。";
        if (snapshot.HealthStatus == ContainerHealthStatus.Unknown)
            return "已配置或可能已配置健康检查，但当前没有可判定的检查结果。";

        var parts = new List<string>();
        if (snapshot.LastHealthExitCode is { } code)
            parts.Add($"最近检查退出码 {code}（{(code == 0 ? "通过" : "失败")}）");
        else
            parts.Add("暂无最近检查记录");
        if (snapshot.LastHealthCheckedAt is { } at && at != DateTimeOffset.MinValue && at.Year > 1)
            parts.Add($"检查时间 {FormatTimestamp(at)}");
        if (snapshot.HealthFailingStreak is { } streak && streak > 0)
            parts.Add($"连续失败 {streak} 次");
        parts.Add("检查输出原文已隐藏");
        return string.Join(" · ", parts);
    }

    public static string StateLabel(ContainerDiagnosticsState state) => state switch
    {
        ContainerDiagnosticsState.Loading => "加载中",
        ContainerDiagnosticsState.Success => "诊断可用",
        ContainerDiagnosticsState.Partial => "部分可用",
        ContainerDiagnosticsState.NotConfigured => "未配置健康检查",
        ContainerDiagnosticsState.Unsupported => "后端不支持",
        ContainerDiagnosticsState.TargetInvalid => "目标已失效",
        ContainerDiagnosticsState.QueryFailed => "查询失败",
        _ => "未加载",
    };

    public static string StateStatusText(ContainerDiagnosticsSnapshot? snapshot, bool? verifiedRunning)
    {
        if (snapshot is null) return "—";
        var running = snapshot.IsRunning ?? verifiedRunning;
        if (running == true) return "运行中";
        if (running == false)
        {
            if (snapshot.ExitCodeAvailability == DiagnosticFieldAvailability.Available &&
                snapshot.ExitCode is { } code && code != 0)
                return $"异常退出（退出码 {code}）";
            if (snapshot.ExitCodeAvailability == DiagnosticFieldAvailability.Available &&
                snapshot.ExitCode is 0)
                return "已停止（正常退出）";
            return "已停止";
        }
        return snapshot.StateStatus switch
        {
            "running" => "运行中",
            "exited" => "已退出",
            "dead" => "异常退出",
            "created" => "已创建",
            "paused" => "已暂停",
            "restarting" => "重启中",
            _ => "状态未知",
        };
    }

    public static string JoinOrFallback(IEnumerable<string>? lines, string fallback)
    {
        var materialized = lines?.Where(l => !string.IsNullOrWhiteSpace(l)).ToArray() ?? Array.Empty<string>();
        return materialized.Length == 0 ? fallback : string.Join("\n", materialized);
    }
}
