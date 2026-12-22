using System.Xml.Linq;
using Xunit;

namespace wslcUI.Tests.Views;

/// <summary>
/// v1.9.0 详情面板 XAML 的静态回归：诊断分区存在、键值列都显式分列、空态与已选内容互斥，
/// 长字段换行/截断且不依赖固定宽度。实际像素与窄窗口交互由 Fake GUI 验收脚本覆盖。
/// </summary>
public class DetailPaneDiagnosticsXamlTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "wslcUI", "Views", "DetailPaneView.xaml")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录（DetailPaneView.xaml）");
    }

    private static XDocument LoadDetailPane() =>
        XDocument.Load(Path.Combine(RepoRoot(), "src", "wslcUI", "Views", "DetailPaneView.xaml"));

    private static string? AutomationId(XElement e) =>
        e.Attribute("AutomationProperties.AutomationId")?.Value;

    private static bool HasAncestorWithVisibility(XElement e, string visibilityNeedle)
    {
        for (var p = e.Parent; p is not null; p = p.Parent)
        {
            var v = p.Attribute("Visibility")?.Value;
            if (v is not null && v.Contains(visibilityNeedle, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    [Fact]
    public void DiagnosticsTabAndRequiredElements_ArePresent()
    {
        var doc = LoadDetailPane();
        var tabs = doc.Descendants(Xaml + "SelectorBar").Single(e =>
            e.Attribute(XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + "Name")?.Value == "ContainerDetailTabs");
        var items = tabs.Elements(Xaml + "SelectorBarItem").ToList();
        Assert.Contains(items, i => i.Attribute("Tag")?.Value == "Overview");
        Assert.Contains(items, i => i.Attribute("Tag")?.Value == "Diagnostics" && i.Attribute("Text")?.Value == "诊断");
        Assert.Contains(items, i => i.Attribute("Tag")?.Value == "Stats");
        Assert.Contains(items, i => i.Attribute("Tag")?.Value == "Mounts");
        Assert.Contains(items, i => i.Attribute("Tag")?.Value == "Actions");

        var ids = doc.Descendants().Select(AutomationId).Where(v => !string.IsNullOrEmpty(v)).ToHashSet();
        string[] required =
        {
            "DiagTargetDisplay", "DiagRefreshButton", "DiagStateTitle", "DiagStateMessage",
            "DiagCollectedAt", "DiagIdentity", "DiagSummaryStatus", "DiagExitCode",
            "DiagStartedAt", "DiagFinishedAt", "DiagRestartCount", "DiagHealthStatus",
            "DiagHealthSummary", "DiagImage", "DiagNetworks", "DiagPorts", "DiagMounts",
            "DiagResourceLimits", "DiagPartialNotice", "DiagSuggestions",
            "DiagViewLogsButton", "DiagBrowseFilesButton", "DiagMountsButton", "DiagOverviewButton",
            "DiagPrivacyNotice", "DiagUnverifiedNotice",
        };
        foreach (var id in required) Assert.Contains(id, ids);

        var diagTitle = doc.Descendants().Single(e => AutomationId(e) == "DiagStateTitle");
        Assert.True(HasAncestorWithVisibility(diagTitle, "IsDetailDiagnosticsTab"));
        Assert.True(HasAncestorWithVisibility(diagTitle, "ToVisibility(ViewModel.HasSelectedContainer)"));
        Assert.False(HasAncestorWithVisibility(diagTitle, "InvertToVisibility(ViewModel.HasSelectedContainer)"));
    }

    [Fact]
    public void EmptySelectionState_IsMutuallyExclusiveWithSelectedContainerContent()
    {
        var doc = LoadDetailPane();
        var containersPage = doc.Descendants(Xaml + "StackPanel").First(e =>
            (e.Attribute("Visibility")?.Value ?? "").Contains("ToVisibility(ViewModel.IsContainersPage)", StringComparison.Ordinal));
        var emptyText = containersPage.Descendants(Xaml + "TextBlock").Single(e => e.Attribute("Text")?.Value == "未选择容器");
        var empty = emptyText.Ancestors(Xaml + "StackPanel").First(e =>
            (e.Attribute("Visibility")?.Value ?? "").Contains("InvertToVisibility(ViewModel.HasSelectedContainer)", StringComparison.Ordinal));
        var diagTitle = doc.Descendants().Single(e => AutomationId(e) == "DiagStateTitle");
        var selected = diagTitle.Ancestors(Xaml + "StackPanel").First(e =>
            (e.Attribute("Visibility")?.Value ?? "").Contains("ToVisibility(ViewModel.HasSelectedContainer)", StringComparison.Ordinal));
        Assert.NotEqual(empty, selected);
        Assert.DoesNotContain(empty.Descendants(), e => AutomationId(e) is "DiagStateTitle" or "DiagRefreshButton");
        Assert.Contains(selected.Descendants(), e => AutomationId(e) == "DiagStateTitle");
    }

    [Fact]
    public void EveryKvRow_HasTwoColumnsAndExplicitValueColumn()
    {
        var doc = LoadDetailPane();
        var rows = doc.Descendants(Xaml + "Grid")
            .Where(g => (g.Attribute("Style")?.Value ?? "").Contains("KvRowStyle", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(rows);
        foreach (var row in rows)
        {
            var columns = row.Elements(Xaml + "Grid.ColumnDefinitions").SingleOrDefault();
            Assert.NotNull(columns);
            Assert.Equal(2, columns!.Elements(Xaml + "ColumnDefinition").Count());

            var textBlocks = row.Elements(Xaml + "TextBlock").ToList();
            Assert.NotEmpty(textBlocks);
            Assert.All(textBlocks, tb =>
            {
                var col = tb.Attribute("Grid.Column")?.Value;
                Assert.True(col is "0" or "1", $"KvRow 缺少/非法 Grid.Column: {tb}");
            });
            Assert.Contains(textBlocks, tb => tb.Attribute("Grid.Column")?.Value == "1");
            if (textBlocks.Count >= 2)
                Assert.Contains(textBlocks, tb => tb.Attribute("Grid.Column")?.Value == "0");
        }
    }

    [Fact]
    public void DiagnosticsValuesWrapOrTrim_WithoutFixedWideColumns()
    {
        var doc = LoadDetailPane();
        string[] multiLineIds =
        {
            "DiagIdentity", "DiagSummaryStatus", "DiagHealthSummary",
            "DiagNetworks", "DiagPorts", "DiagMounts", "DiagResourceLimits",
            "DiagPartialNotice", "DiagSuggestions", "DiagPrivacyNotice", "DiagUnverifiedNotice",
        };
        foreach (var id in multiLineIds)
        {
            var el = doc.Descendants().Single(e => AutomationId(e) == id);
            Assert.Equal("Wrap", el.Attribute("TextWrapping")?.Value);
        }

        var diagSection = doc.Descendants().Single(e => AutomationId(e) == "DiagStateTitle")
            .Ancestors(Xaml + "StackPanel")
            .First(e => (e.Attribute("Visibility")?.Value ?? "").Contains("IsDetailDiagnosticsTab", StringComparison.Ordinal));
        Assert.All(diagSection.Descendants(), e =>
        {
            var width = e.Attribute("Width")?.Value;
            if (width is not null && double.TryParse(width, out var w))
                Assert.True(w <= 32,
                    $"诊断区不应有固定宽列（会挤坏 380px 窄侧栏）: Width={width} on {e.Name.LocalName}");
            Assert.Null(e.Attribute("MinWidth"));
        });
    }
}
