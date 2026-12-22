using System.Threading;
using System.Threading.Tasks;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// v1.9.0 独立容器诊断能力接口。不修改既有 <see cref="IWslcClient"/> 成员，
/// 让旧测试/Fake 仍可通过 <c>InspectContainerAsync</c> 兼容路径工作；真实 CLI 与
/// Fake 实现本接口后，选中容器只发起一次 inspect，共享给 Mounts 关联和诊断摘要。
/// </summary>
public interface IContainerDiagnosticsClient
{
    /// <summary>
    /// 对已捕获的可信容器 ID 执行一次只读 inspect，返回白名单诊断投影与挂载列表。
    /// 实现不得把原始 JSON、环境变量、命令参数、标签或健康检查输出写入异常/日志。
    /// </summary>
    Task<ContainerInspectSnapshot> InspectContainerDetailsAsync(
        string containerId, CancellationToken ct = default);
}
