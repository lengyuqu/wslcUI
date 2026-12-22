namespace wslcUI.Models;

/// <summary>
/// 镜像所在的存储命名空间。SDK Session 与 CLI 默认会话互相不可见，
/// 因此来源是镜像身份的一部分，不能仅凭短 ID 或 repo:tag 合并。
/// </summary>
public enum ImageSourceKind
{
    /// <summary>旧测试/旧调用方构造的未标注镜像；仅保留兼容路径，不视为可运行来源。</summary>
    Unknown = 0,
    /// <summary><c>wslc</c> CLI 默认会话（WSL2 命名空间），可被 GUI 创建持久化容器。</summary>
    CliDefaultSession = 1,
    /// <summary><c>Microsoft.WSL.Containers</c> Session 自己的独立存储。</summary>
    SdkSession = 2,
}
