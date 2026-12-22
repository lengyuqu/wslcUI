using CommunityToolkit.Mvvm.ComponentModel;

namespace wslcUI.Models;

/// <summary>一条容器挂载：命名卷或宿主机目录绑定。</summary>
public partial class ContainerVolumeMapping : ObservableObject
{
    public const string NamedVolumeKind = "volume";
    public const string BindKind = "bind";

    /// <summary>volume = 已有命名卷；bind = Windows 本地目录绑定。</summary>
    [ObservableProperty] public partial string Kind { get; set; } = NamedVolumeKind;
    [ObservableProperty] public partial string Source { get; set; } = "";
    [ObservableProperty] public partial string Target { get; set; } = "";
    [ObservableProperty] public partial bool ReadOnly { get; set; }

    public bool IsNamedVolume => string.Equals(Kind, NamedVolumeKind, StringComparison.OrdinalIgnoreCase);
    public bool IsBind => !IsNamedVolume;
    public string KindLabel => IsNamedVolume ? "命名卷" : "本地目录";
    public string PermissionLabel => ReadOnly ? "只读" : "读写";
    public string Summary => $"{KindLabel} · {Source} → {Target}（{PermissionLabel}）";

    partial void OnKindChanged(string value)
    {
        OnPropertyChanged(nameof(IsNamedVolume));
        OnPropertyChanged(nameof(IsBind));
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(Summary));
    }

    partial void OnSourceChanged(string value) => OnPropertyChanged(nameof(Summary));
    partial void OnTargetChanged(string value) => OnPropertyChanged(nameof(Summary));
    partial void OnReadOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(PermissionLabel));
        OnPropertyChanged(nameof(Summary));
    }
}
