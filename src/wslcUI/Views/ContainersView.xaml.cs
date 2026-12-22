using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using wslcUI.Models;
using wslcUI.ViewModels;

namespace wslcUI.Views;

/// <summary>
/// 容器页：列表 / 搜索 / 排序 / 多选批量 / 行内动作。
///
/// <para>
/// 从 MainWindow.xaml 拆出来的第一页。显隐仍由 <c>ViewModel.IsContainersPage</c>
/// 控制（P1 阶段只拆分文件，不改导航机制），因此 MainWindow 只需摆一个标签。
/// </para>
/// <para>
/// <c>ViewModel</c> 必须在 <see cref="UserControl.InitializeComponent"/> **之前**赋值：
/// x:Bind 的首次求值发生在 InitializeComponent 内部，晚赋值会直接 NRE。
/// </para>
/// </summary>
public sealed partial class ContainersView : UserControl
{
    public MainViewModel ViewModel { get; }
    private ResourcePage _previousPage;
    private int _pageChangeGeneration;
    private bool _awaitingStatsNavigationSelection;
    private ContainerInfo? _pendingScrollTarget;

    public ContainersView()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
        _previousPage = ViewModel.CurrentPage;
        // 多选模式是 VM 状态，ListView.SelectionMode 必须跟着它走 ——
        // 等到下一次 SelectionChanged 再切会吞掉用户的第一次勾选。
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.ContainerRevealRequested += OnContainerRevealRequested;
        SyncSelectionMode();
    }

    private void OnContainerRevealRequested(object? sender, ContainerInfo target)
    {
        if (ViewModel.IsSelectMode) return;
        QueueScrollToContainer(target);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsSelectMode))
        {
            SyncSelectionMode();
            if (ViewModel.IsSelectMode)
            {
                _awaitingStatsNavigationSelection = false;
                CancelPendingScroll();
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentPage))
        {
            _awaitingStatsNavigationSelection = _previousPage == ResourcePage.Stats &&
                ViewModel.CurrentPage == ResourcePage.Containers;
            _previousPage = ViewModel.CurrentPage;
            var generation = ++_pageChangeGeneration;
            // 统计跳转在同一个 UI 回合内选中目标；普通切页或解析失败不应把
            // 等待状态留到用户下一次手动选中容器。
            if (_awaitingStatsNavigationSelection && !DispatcherQueue.TryEnqueue(() =>
                {
                    if (_pageChangeGeneration == generation)
                        _awaitingStatsNavigationSelection = false;
                }))
                _awaitingStatsNavigationSelection = false;
            if (!ViewModel.IsContainersPage) CancelPendingScroll();
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedContainer))
        {
            if (ViewModel.SelectedContainer is not { } selected)
                CancelPendingScroll();
            else
            {
                if (_pendingScrollTarget is { } pending && !ReferenceEquals(selected, pending))
                    CancelPendingScroll();
                if (_awaitingStatsNavigationSelection && !ViewModel.IsSelectMode)
                {
                    _awaitingStatsNavigationSelection = false;
                    QueueScrollToContainer(selected);
                }
            }
        }
    }

    private void QueueScrollToContainer(ContainerInfo target)
    {
        CancelPendingScroll();
        _pendingScrollTarget = target;
        // 切页和退出整页详情都要重新布局，等布局后再排队滚动，
        // 不在布局回调里直接改变滚动位置。
        ContainersList.LayoutUpdated += ContainersList_LayoutUpdated;
    }

    private void ContainersList_LayoutUpdated(object? sender, object e)
    {
        if (_pendingScrollTarget is not null && ContainersList.IsLoaded && ContainersList.ActualHeight > 0 &&
            !DispatcherQueue.TryEnqueue(ScrollToPendingContainer))
            CancelPendingScroll();
    }

    private void ScrollToPendingContainer()
    {
        var target = _pendingScrollTarget;
        if (target is null) return;
        if (!ViewModel.IsContainersPage || ViewModel.IsSelectMode ||
            !ReferenceEquals(ViewModel.SelectedContainer, target) ||
            !ViewModel.FilteredContainers.Any(item => ReferenceEquals(item, target)))
        {
            CancelPendingScroll();
            return;
        }

        if (!ContainersList.IsLoaded || ContainersList.ActualHeight <= 0 ||
            !ContainersList.Items.Contains(target)) return;

        CancelPendingScroll();
        ContainersList.ScrollIntoView(target);
    }

    private void CancelPendingScroll()
    {
        _pendingScrollTarget = null;
        ContainersList.LayoutUpdated -= ContainersList_LayoutUpdated;
    }

    private void SyncSelectionMode()
    {
        var want = ViewModel.IsSelectMode
            ? ListViewSelectionMode.Multiple
            : ListViewSelectionMode.Single;
        if (ContainersList.SelectionMode != want)
            ContainersList.SelectionMode = want;

        if (ViewModel.IsSelectMode)
            SyncSelectedNames();
    }

    private void SyncSelectedNames()
    {
        var names = ContainersList.SelectedItems
            .OfType<ContainerInfo>()
            .Select(c => c.Name)
            .ToList();
        ViewModel.SetBulkSelection(names);
    }

    /// <summary>行内「终端」：exec 一个交互式 shell。选中项由列表 TwoWay 绑定保证。</summary>
    private async void OpenTerminal_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanAttachContainer || ViewModel.SelectedContainer is not { } target) return;
        await ContainerActions.OpenTerminalAsync(ViewModel, target, XamlRoot);
    }

    /// <summary>双击行直接开终端（与 Docker Desktop 一致）。</summary>
    private async void ContainersList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ViewModel.IsSelectMode || !ViewModel.CanAttachContainer ||
            ViewModel.SelectedContainer is not { } target ||
            e.OriginalSource is not FrameworkElement { DataContext: ContainerInfo tapped } ||
            !ReferenceEquals(tapped, target)) return;
        await ContainerActions.OpenTerminalAsync(ViewModel, target, XamlRoot);
    }

    /// <summary>行内「文件」：浏览容器内文件系统。仅 Running 可用（按钮由 CanAttachContainer 守门）。</summary>
    private void OpenFiles_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanAttachContainer || ViewModel.SelectedContainer is not { } target) return;
        ContainerActions.OpenFiles(ViewModel, target);
    }

    /// <summary>
    /// 选中变化。多选模式下把选中项名字同步给 ViewModel（批量操作的唯一事实源），
    /// 顺带在这里切 SelectionMode —— 单选时行为与从前完全一致。
    /// </summary>
    private void ContainersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 单选模式由 TwoWay 的 SelectedItem 管；多选模式才需要把勾选同步给批量操作。
        if (!ViewModel.IsSelectMode) return;
        SyncSelectedNames();
    }

    /// <summary>进入/退出多选。走 VM 命令而非直接改 IsSelectMode，以保留「退出时清空勾选」的清理逻辑。</summary>
    private void ToggleSelectMode_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ToggleSelectModeCommand.CanExecute(null))
            ViewModel.ToggleSelectModeCommand.Execute(null);
    }

    private void OpenCreate_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsBusy) return;
        ContainerCreateWindow.Show(ViewModel);
    }

    private void SelectAllVisible_Click(object sender, RoutedEventArgs e)
    {
        // 必须操作 ListView 本身：只改 VM 的 SelectedNames 不会让行上的勾选状态变化，
        // 勾选集合与界面就会各说各话。
        if (!ViewModel.IsSelectMode) return;
        ContainersList.SelectAll();
    }
}
