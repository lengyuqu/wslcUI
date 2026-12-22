using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using wslcUI.Models;

namespace wslcUI.Converters;

/// <summary>视图绑定求值时将纯坐标转换为点集；调用方须确保在 UI 线程上执行。</summary>
public static class SparklineConverters
{
    public static PointCollection ToPoints(SparklineData? data)
    {
        var result = new PointCollection();
        if (data is not null)
        {
            foreach (var (x, y) in data.Points)
                result.Add(new Point(x, y));
        }
        return result;
    }
}
