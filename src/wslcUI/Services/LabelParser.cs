namespace wslcUI.Services;

/// <summary>
/// 「KEY=VALUE」标签输入的解析与校验（卷 / 网络创建共用，对应
/// <c>wslc volume create -l</c> / <c>wslc network create -l</c>）。
///
/// <para>
/// 输入形态：每行一条 <c>KEY=VALUE</c>（多行输入框）。规则对齐 docker 语义并收紧：
/// </para>
/// <list type="bullet">
/// <item>键不能为空、不能含空白（wslc 会在参数层面直接拒绝，不如提前拦截并给出中文提示）；</item>
/// <item>值允许为空（docker 允许 <c>key=</c>，此时只传 <c>key</c> —— 与 docker CLI 行为一致）；</item>
/// <item>键重复视为错误（不是覆盖）：重复多半是手滑，静默覆盖会掩盖真实意图；</item>
/// <item>空行跳过；没有 <c>=</c> 的行视为格式错误整体拒绝 —— 不做「整行当键」的猜测。</item>
/// </list>
/// 返回 <c>(labels, error)</c> 二元组而不是抛异常：调用方（ViewModel）要把错误
/// 显示成提示条而不是让它变成未处理异常。
/// </summary>
public static class LabelParser
{
    /// <summary>
    /// 解析多行标签输入。<paramref name="input"/> 为空时返回空列表（无标签是合法状态）。
    /// 校验失败时 <paramref name="error"/> 给出中文原因，此时 labels 为空 —— 调用方不应半途采用。
    /// </summary>
    public static (IReadOnlyList<string> Labels, string? Error) Parse(string? input)
    {
        var labels = new List<string>();
        if (string.IsNullOrWhiteSpace(input)) return (labels, null);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in input.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            var eq = line.IndexOf('=');
            if (eq <= 0)
                return (new List<string>(), $"标签「{line}」不是 KEY=VALUE 形式。");

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (key.Length == 0)
                return (new List<string>(), "标签键不能为空。");
            if (key.Contains(' ') || key.Contains('\t'))
                return (new List<string>(), $"标签键「{key}」不能包含空白字符。");
            if (!seen.Add(key))
                return (new List<string>(), $"标签键「{key}」重复出现。");

            // 值为空时只传键本身（docker/wslc 的 -l key 与 -l key= 等价）。
            labels.Add(value.Length == 0 ? key : $"{key}={value}");
        }

        return (labels, null);
    }
}
