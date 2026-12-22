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
    /// <summary>该行来自模板：模板不保存值，加载后必须重新输入或显式确认空值。</summary>
    [ObservableProperty] public partial bool RequiresValueEntry { get; set; }
    [ObservableProperty] public partial bool ValueEntryConfirmed { get; set; } = true;

    public bool IsMasked => IsSensitive && !IsRevealed;
    public bool CanReveal => IsSensitive;
    public string RevealLabel => IsRevealed ? "隐藏" : "显示";
    public string MaskedValue => IsMasked ? "••••••••" : Value;
    public bool NeedsValueAttention => RequiresValueEntry && !ValueEntryConfirmed;
    public bool CanConfirmEmptyValue => NeedsValueAttention && string.IsNullOrEmpty(Value);
    public string ValuePlaceholder => NeedsValueAttention
        ? "模板未保存值，请重新输入；留空请点“使用空值”"
        : "值（支持空值与等号）";

    [RelayCommand]
    private void ToggleReveal()
    {
        if (!IsSensitive) return;
        IsRevealed = !IsRevealed;
    }

    [RelayCommand]
    private void ConfirmEmptyValue() => ValueEntryConfirmed = true;

    partial void OnValueChanged(string value)
    {
        if (RequiresValueEntry && !string.IsNullOrEmpty(value))
            ValueEntryConfirmed = true;
        OnPropertyChanged(nameof(MaskedValue));
        OnPropertyChanged(nameof(CanConfirmEmptyValue));
        OnPropertyChanged(nameof(ValuePlaceholder));
    }

    partial void OnRequiresValueEntryChanged(bool value)
    {
        if (!value) ValueEntryConfirmed = true;
        OnPropertyChanged(nameof(NeedsValueAttention));
        OnPropertyChanged(nameof(CanConfirmEmptyValue));
        OnPropertyChanged(nameof(ValuePlaceholder));
    }

    partial void OnValueEntryConfirmedChanged(bool value)
    {
        OnPropertyChanged(nameof(NeedsValueAttention));
        OnPropertyChanged(nameof(CanConfirmEmptyValue));
        OnPropertyChanged(nameof(ValuePlaceholder));
    }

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
