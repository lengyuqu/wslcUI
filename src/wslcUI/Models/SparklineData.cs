namespace wslcUI.Models;

/// <summary>
/// 一次曲线重建的纯坐标快照，不持有任何与 UI 线程关联的对象。
/// 包装成非泛型类型也让 x:Bind 只需解析这个类型，而不是解析元组泛型。
/// </summary>
public sealed class SparklineData
{
    internal SparklineData(IReadOnlyList<(double X, double Y)> points) => Points = points;

    internal IReadOnlyList<(double X, double Y)> Points { get; }

    // 每次重建都产生新快照，保留原有的替换式属性通知行为。
    internal static SparklineData Empty() => new(Array.Empty<(double X, double Y)>());
}
