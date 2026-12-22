using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using wslcUI.Services;
using wslcUI.Models;
using wslcUI.ViewModels;

namespace wslcUI.Views;

/// <summary>
/// 右侧详情面板：按当前页切换内容（容器 / 镜像 / 网络 / 卷 / 统计 / 构建）。
///
/// <para>
/// 从 MainWindow.xaml 抽出来的最大一块（原 525 行）。三个按钮动作都走
/// <see cref="ContainerActions"/>，与容器列表页共用同一套窗口打开逻辑。
/// </para>
/// </summary>
public sealed partial class DetailPaneView : UserControl
{
    public MainViewModel ViewModel { get; }

    public DetailPaneView()
    {
        // 必须在 InitializeComponent 之前赋值：x:Bind 首次求值在它内部发生。
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }

    /// <summary>
    /// 容器详情的分区切换。Tag 是五个固定字符串（Overview / Diagnostics / Stats / Mounts / Actions），
    /// 未知值由 VM 回落到「概览」。
    ///
    /// <para>
    /// 不用双向绑定：<c>SelectorBar.SelectedItem</c> 是 <see cref="SelectorBarItem"/>
    /// 对象而不是索引/字符串，绑到 VM 属性要么引入转换器要么让 VM 持有控件引用，
    /// 两条都比一个事件处理器更差。
    /// </para>
    /// </summary>
    private void ContainerDetailTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        ViewModel.SelectContainerDetailTab(sender.SelectedItem?.Tag as string);
    }

    private async void OpenTerminal_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanAttachContainer || ViewModel.SelectedContainer is not { } target) return;
        await ContainerActions.OpenTerminalAsync(ViewModel, target, XamlRoot);
    }

    private async void Attach_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanAttachContainer || ViewModel.SelectedContainer is not { } target) return;
        await ContainerActions.OpenAttachAsync(ViewModel, target, XamlRoot);
    }

    private void OpenFiles_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanAttachContainer || ViewModel.SelectedContainer is not { } target) return;
        ContainerActions.OpenFiles(ViewModel, target);
    }

    private void OpenMountsTab_Click(object sender, RoutedEventArgs e) =>
        SelectContainerDetailTab("Mounts");

    private void OpenOverviewTab_Click(object sender, RoutedEventArgs e) =>
        SelectContainerDetailTab("Overview");

    private void SelectContainerDetailTab(string tag)
    {
        var item = ContainerDetailTabs.Items
            .OfType<SelectorBarItem>()
            .FirstOrDefault(i => string.Equals(i.Tag as string, tag, StringComparison.Ordinal));
        if (item is not null) ContainerDetailTabs.SelectedItem = item;
    }

    private void NavigateToStatsContainer_Click(object sender, RoutedEventArgs e)
    {
        // 统计行与容器列表是两个不同时间的快照：只能用统计行自己的 ID，
        // 不能因名称相同就把一个已删除/重建的容器当作原对象。
        var stats = ViewModel.StatsPage.SelectedItem;
        var statsName = stats?.Container;
        var statsId = stats?.ContainerId;
        var result = StatsContainerNavigationResolver.Resolve(statsName, statsId, ViewModel.Containers);
        if (!result.IsSuccess || result.Target is null)
        {
            ClearContainerSelection();
            ShowNavigationMessage(result.Message, InfoBarSeverity.Warning);
            return;
        }

        // 同一 UI 线程同步完成解析与选择。先清旧选择并退出多选，避免切页和
        // 筛选同步时 ListView 的 TwoWay SelectedItem 把旧目标留给容器操作。
        ClearContainerSelection();
        ViewModel.SearchText = "";
        ViewModel.NavigateCommand.Execute("Containers");
        ViewModel.IsDetailFullPage = false; // 保证列表和详情都可见

        // 切页会同步触发若干属性通知；在真正选择前再次针对当前未过滤集合
        // 解析，不能假定这些通知期间列表一定未变。
        result = StatsContainerNavigationResolver.Resolve(statsName, statsId, ViewModel.Containers);
        if (!result.IsSuccess || result.Target is null)
        {
            ClearContainerSelection();
            ShowNavigationMessage(result.Message, InfoBarSeverity.Warning);
            return;
        }

        var target = result.Target;
        if (!ViewModel.FilteredContainers.Any(item => ReferenceEquals(item, target)))
        {
            ClearContainerSelection();
            ShowNavigationMessage("容器列表已变化，无法显示目标；请刷新容器列表和统计快照。", InfoBarSeverity.Warning);
            return;
        }

        ViewModel.SelectedContainer = target;
        var confirmed = StatsContainerNavigationResolver.Resolve(statsName, statsId, ViewModel.Containers);
        if (!ReferenceEquals(ViewModel.SelectedContainer, target) ||
            !confirmed.IsSuccess || !ReferenceEquals(confirmed.Target, target) ||
            !ViewModel.FilteredContainers.Any(item => ReferenceEquals(item, target)))
        {
            ClearContainerSelection();
            ShowNavigationMessage("容器列表或选中项已变化，无法安全定位；请刷新后重试。", InfoBarSeverity.Warning);
            return;
        }
        ViewModel.IsDetailOpen = true;
        ShowNavigationMessage(confirmed.Message, InfoBarSeverity.Informational);
    }

    private void ClearContainerSelection()
    {
        if (ViewModel.IsSelectMode)
            ViewModel.ToggleSelectModeCommand.Execute(null);
        ViewModel.SelectedContainer = null;
    }

    private void ShowNavigationMessage(string message, InfoBarSeverity severity)
    {
        ViewModel.Status = message;
        ViewModel.InfoMessage = message;
        ViewModel.InfoSeverity = severity;
        ViewModel.IsInfoBarOpen = true;
    }

    /// <summary>整页模式的「返回列表」：收起整页，详情回 380 侧栏。</summary>
    private void BackToList_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.IsDetailFullPage = false;
        ViewModel.DetailPaneWidth = 380;
    }

    private void RunSelectedImage_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.ImagesPage.CanRunSelected || ViewModel.ImagesPage.SelectedItem is not ImageInfo image) return;
        ContainerCreateWindow.Show(ViewModel, image);
    }
}
