using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// v1.8.0 的独立日志能力接口。单独拆出是为了不破坏既有 <see cref="IWslcClient"/>
/// 实现与一次性 <c>GetLogsAsync</c> 调用；Fake 与真实 CLI 适配器实现本接口。
/// 调用方仍必须自行复验可信容器 ID，并在目标切换/关闭时取消并等待流结束。
/// </summary>
public interface IContainerLogsClient
{
    /// <summary>读取最近 <see cref="ContainerLogQuery.TailLines"/> 行（受容量上限约束）。</summary>
    Task<ContainerLogReadResult> GetContainerLogsAsync(
        ContainerLogQuery query, CancellationToken ct = default);

    /// <summary>
    /// 跟踪日志：先回放最近 <see cref="ContainerLogQuery.TailLines"/> 行，再持续输出新增行。
    /// 取消令牌触发时必须终止子进程并等待回收后才结束迭代。
    /// </summary>
    IAsyncEnumerable<ContainerLogStreamEvent> FollowContainerLogsAsync(
        ContainerLogQuery query, CancellationToken ct = default);
}
