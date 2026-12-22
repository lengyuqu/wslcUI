using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace wslcUI.Models;

/// <summary>一条环境变量。敏感值默认遮罩；内容仅存在当前窗口内存中，不写入设置/日志。</summary>
public partial class ContainerEnvironmentVariable : ObservableObject
{
    [ObservableProperty] public partial string Key { get; set; } = "";
    [ObservableProperty] public partial string Value { get; set; } = "";
    [ObservableProperty] public partial bool IsSensitive { get; set; }
    [ObservableProperty] public partial bool IsRevealed { get; set; }

    public bool IsMasked => IsSensitive && !IsRevealed;
    public bool CanReveal => IsSensitive;
    public string RevealLabel => IsRevealed ? "隐藏" : "显示";
    public string MaskedValue => IsMasked ? "••••••••" : Value;

    [RelayCommand]
    private void ToggleReveal()
    {
        if (!IsSensitive) return;
        IsRevealed = !IsRevealed;
    }

    partial void OnValueChanged(string value) => OnPropertyChanged(nameof(MaskedValue));

    partial void OnIsSensitiveChanged(bool value)
    {
        if (!value) IsRevealed = false;
        OnPropertyChanged(nameof(IsMasked));
        OnPropertyChanged(nameof(CanReveal));
        OnPropertyChanged(nameof(RevealLabel));
        OnPropertyChanged(nameof(MaskedValue));
    }

    partial void OnIsRevealedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMasked));
        OnPropertyChanged(nameof(RevealLabel));
        OnPropertyChanged(nameof(MaskedValue));
    }
}
