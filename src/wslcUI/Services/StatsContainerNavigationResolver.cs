using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// 容器列表和统计表均可能只有短 ID；仅接受 12 至 64 位十六进制 ID。
/// 允许短 ID 与完整 ID 的前缀匹配，但调用方必须检查整个当前快照中的歧义。
/// 即使匹配唯一，短 ID 也无法排除历史容器的前缀碰撞。
/// </summary>
internal static class ContainerIdMatcher
{
    internal static bool IsUsable(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length is < 12 or > 64) return false;
        foreach (var character in id)
            if (!Uri.IsHexDigit(character)) return false;
        return true;
    }

    internal static bool Matches(string? left, string? right)
    {
        if (!IsUsable(left) || !IsUsable(right)) return false;
        // IsUsable 已保证两边都非 null，两个方向都允许短 ID。
        var leftId = left!;
        var rightId = right!;
        var shorter = leftId.Length <= rightId.Length ? leftId : rightId;
        var longer = leftId.Length <= rightId.Length ? rightId : leftId;
        return longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase);
    }
}

internal enum StatsContainerNavigationStatus
{
    Found,
    MissingStatsId,
    MissingContainerId,
    NotFound,
    AmbiguousId,
    MissingContainerName,
    AmbiguousName,
}

/// <summary>解析结果中的目标是传入列表里的原对象；失败时目标始终为 null。</summary>
internal sealed record StatsContainerNavigationResult(
    StatsContainerNavigationStatus Status,
    ContainerInfo? Target,
    string Message)
{
    internal bool IsSuccess => Status == StatsContainerNavigationStatus.Found;
}

/// <summary>
/// 把统计快照中的容器 ID 映射到当前容器列表。名称不是身份：快照没有可靠 ID 时
/// 不能凭同名容器推定它是原实例。匹配基于提供的列表，不访问后端、不修改 UI。
/// </summary>
internal static class StatsContainerNavigationResolver
{
    /// <param name="statsName">统计快照的名称，仅用于区分缺失当前容器 ID 的失败原因。</param>
    /// <param name="statsId">统计快照的原始容器 ID；不能从当前列表按名称反推。</param>
    /// <param name="containers">最新的、未过滤的容器列表。</param>
    /// <remarks>
    /// 调用方应在 UI 线程上、无异步间隔地解析并选择结果；若刷新或等待后列表发生变化，
    /// 应重新解析。该方法不能阻止解析之后后端删除/重建容器，不能替代操作前的身份校验。
    /// </remarks>
    internal static StatsContainerNavigationResult Resolve(
        string? statsName, string? statsId, IReadOnlyCollection<ContainerInfo> containers)
    {
        ArgumentNullException.ThrowIfNull(containers);

        if (!IsUsableNavigationId(statsId))
            return Fail(StatsContainerNavigationStatus.MissingStatsId,
                "统计快照缺少可靠的容器 ID，无法确认目标身份；请刷新统计快照。");

        ContainerInfo? target = null;
        var sameNameWithoutId = false;
        var hasUnusableContainerId = false;
        foreach (var container in containers)
        {
            if (!IsUsableNavigationId(container.Id))
            {
                hasUnusableContainerId = true;
                if (!string.IsNullOrWhiteSpace(statsName) &&
                    string.Equals(container.Name, statsName, StringComparison.OrdinalIgnoreCase))
                    sameNameWithoutId = true;
                continue;
            }

            if (!ContainerIdMatcher.Matches(statsId, container.Id)) continue;
            if (target is not null)
                return Fail(StatsContainerNavigationStatus.AmbiguousId,
                    "多个容器匹配此统计快照的 ID，无法安全定位；请刷新容器列表和统计快照。");
            target = container;
        }

        // 无法比较的行也可能与短 ID 命中同一前缀；不能忽略它来制造「唯一」匹配。
        if (hasUnusableContainerId)
            return Fail(StatsContainerNavigationStatus.MissingContainerId,
                sameNameWithoutId
                    ? "同名容器缺少可靠的 ID，无法确认是否为统计快照中的容器；请刷新容器列表。"
                    : "容器列表存在无法验证的 ID，无法安全定位；请刷新容器列表。");

        if (target is null)
            return Fail(StatsContainerNavigationStatus.NotFound,
                "未找到统计快照对应的容器；它可能已删除或重建，请刷新容器列表和统计快照。");

        if (string.IsNullOrWhiteSpace(target.Name))
            return Fail(StatsContainerNavigationStatus.MissingContainerName,
                "目标容器没有有效名称，无法安全定位；请刷新容器列表。");

        // 列表里若有重复名称，即使 ID 命中唯一也不能安全选中或关联统计。
        var names = 0;
        foreach (var container in containers)
            if (string.Equals(container.Name, target.Name, StringComparison.OrdinalIgnoreCase) && ++names > 1)
                return Fail(StatsContainerNavigationStatus.AmbiguousName,
                    "容器列表中存在重复名称，无法安全定位；请刷新容器列表。");

        var message = statsId!.Length < 64 || target.Id.Length < 64
            ? "已按容器短 ID 定位；短 ID 无法排除历史前缀碰撞。"
            : "已按容器 ID 定位。";
        return new(StatsContainerNavigationStatus.Found, target, message);
    }

    // wslc 的已观察容器 ID 是 12 位短十六进制或最多 64 位完整十六进制。
    // 导航是跨快照选择，拒绝不符合该形态的值；通用匹配器仍保留给其它列表合并调用。
    private static bool IsUsableNavigationId(string? id)
    {
        if (!ContainerIdMatcher.IsUsable(id)) return false;
        var value = id!;
        if (value.Length > 64) return false;
        foreach (var character in value)
            if (!(character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
                return false;
        return true;
    }

    private static StatsContainerNavigationResult Fail(StatsContainerNavigationStatus status, string message) =>
        new(status, null, message);
}
