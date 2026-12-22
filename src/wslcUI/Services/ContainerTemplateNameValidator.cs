using System.Globalization;

namespace wslcUI.Services;

/// <summary>模板名称纯逻辑校验：非空、长度、非法字符与重名校验（不区分大小写）。</summary>
public static class ContainerTemplateNameValidator
{
    public const int MaxLength = 64;
    private const string IllegalCharacters = "<>:\"/\\|?*";

    public static string Normalize(string? name) => (name ?? "").Trim();

    public static string ValidateBasic(string? rawName, out string normalized)
    {
        normalized = Normalize(rawName);
        if (normalized.Length == 0)
            return "请输入模板名称。";
        if (normalized.Length > MaxLength)
            return $"模板名称不能超过 {MaxLength} 个字符。";
        if (normalized is "." or "..")
            return "模板名称不能是 . 或 ..。";
        foreach (var ch in normalized)
        {
            if (char.IsControl(ch) || IllegalCharacters.Contains(ch))
                return "模板名称不能包含控制字符或 < > : \" / \\ | ? * 等非法字符。";
        }
        return "";
    }

    public static string Validate(string? rawName, out string normalized,
        IEnumerable<Models.ContainerTemplate>? existing = null, string? excludingId = null)
    {
        var error = ValidateBasic(rawName, out normalized);
        if (error.Length > 0) return error;
        if (existing is null) return "";
        foreach (var template in existing)
        {
            if (!string.IsNullOrWhiteSpace(excludingId) &&
                string.Equals(template.Id, excludingId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(template.Name.Trim(), normalized, StringComparison.OrdinalIgnoreCase))
                return $"已存在名为「{normalized}」的模板，请使用其他名称。";
        }
        return "";
    }
}
