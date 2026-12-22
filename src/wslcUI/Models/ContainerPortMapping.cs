using CommunityToolkit.Mvvm.ComponentModel;

namespace wslcUI.Models;

/// <summary>一条宿主机 → 容器端口映射。端口字段保留原始文本，由校验器给出字段级错误。</summary>
public partial class ContainerPortMapping : ObservableObject
{
    public IReadOnlyList<string> ProtocolOptions { get; } = new[] { "tcp", "udp" };

    [ObservableProperty] public partial string HostAddress { get; set; } = "127.0.0.1";
    /// <summary>空字符串表示随机宿主机端口（需后端支持；未验证时按标准语法传递）。</summary>
    [ObservableProperty] public partial string HostPort { get; set; } = "";
    [ObservableProperty] public partial string ContainerPort { get; set; } = "80";
    /// <summary>tcp / udp。</summary>
    [ObservableProperty] public partial string Protocol { get; set; } = "tcp";

    public string Summary
    {
        get
        {
            var host = string.IsNullOrWhiteSpace(HostAddress) ? "" : HostAddress.Trim();
            var hp = string.IsNullOrWhiteSpace(HostPort) ? "" : HostPort.Trim();
            var cp = string.IsNullOrWhiteSpace(ContainerPort) ? "?" : ContainerPort.Trim();
            var proto = string.IsNullOrWhiteSpace(Protocol) ? "tcp" : Protocol.Trim().ToLowerInvariant();
            var left = string.IsNullOrEmpty(hp)
                ? (string.IsNullOrEmpty(host) ? "" : host + ":")
                : (string.IsNullOrEmpty(host) ? hp : $"{host}:{hp}");
            return string.IsNullOrEmpty(left) ? $"{cp}/{proto}（随机宿主机端口）" : $"{left}:{cp}/{proto}";
        }
    }

    partial void OnHostAddressChanged(string value) => OnPropertyChanged(nameof(Summary));
    partial void OnHostPortChanged(string value) => OnPropertyChanged(nameof(Summary));
    partial void OnContainerPortChanged(string value) => OnPropertyChanged(nameof(Summary));
    partial void OnProtocolChanged(string value) => OnPropertyChanged(nameof(Summary));
}
