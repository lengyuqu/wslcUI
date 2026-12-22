using System.Text;
using System.Text.RegularExpressions;

namespace wslcUI.Services;

/// <summary>
/// 仅用于界面展示/复制的 PowerShell 风格命令字符串。它从不回流作为执行输入；
/// 实际执行只使用 <see cref="ContainerCommandPlan.Arguments"/> 配合 ProcessStartInfo.ArgumentList。
/// </summary>
public static class ContainerCommandPreview
{
    private static readonly Regex SafeToken = new(
        @"\A[A-Za-z0-9_@%+=:,./\\-]+\z", RegexOptions.CultureInvariant);

    public static string Format(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0) return "";
        var sb = new StringBuilder();
        for (var i = 0; i < arguments.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(QuotePowerShell(arguments[i]));
        }
        return sb.ToString();
    }

    /// <summary>PowerShell 单引号引用：安全 token 原样输出，其余用单引号并双写内部单引号。</summary>
    public static string QuotePowerShell(string? token)
    {
        var value = token ?? "";
        if (value.Length > 0 && SafeToken.IsMatch(value)) return value;
        var escaped = value.Replace("'", "''")
            .Replace("\r", "`r")
            .Replace("\n", "`n");
        return "'" + escaped + "'";
    }
}
