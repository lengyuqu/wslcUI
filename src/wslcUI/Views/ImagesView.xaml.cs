using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using wslcUI.Models;
using wslcUI.ViewModels;

namespace wslcUI.Views;

/// <summary>
/// 镜像页：列表 / 搜索 / 排序 / 拉取 / 出向闭环 / **多选批量删除**。
///
/// <para>
/// 多选交互与容器页（<see cref="ContainersView"/>）同一套路：
/// <c>IsSelectMode</c> 是 VM 状态，ListView.SelectionMode 跟着它切换；
/// 构造期先同步一次，避免用户的第一次勾选被吞。
/// </para>
/// <para>
/// <c>ViewModel</c> 必须在 <see cref="UserControl.InitializeComponent"/> **之前**赋值：
/// x:Bind 的首次求值发生在 InitializeComponent 内部，晚赋值会直接 NRE。
/// </para>
/// </summary>
public sealed partial class ImagesView : UserControl
{
    public MainViewModel ViewModel { get; }

    public ImagesView()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
        ViewModel.ImagesPage.PropertyChanged += OnImagesPagePropertyChanged;
        SyncSelectionMode();
    }

    private void OnImagesPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImagesViewModel.IsSelectMode))
            SyncSelectionMode();
    }

    private void SyncSelectionMode()
    {
        var want = ViewModel.ImagesPage.IsSelectMode
            ? ListViewSelectionMode.Multiple
            : ListViewSelectionMode.Single;
        if (ImagesList.SelectionMode != want)
            ImagesList.SelectionMode = want;

        if (ViewModel.ImagesPage.IsSelectMode)
            SyncSelectedReferences();
    }

    private void SyncSelectedReferences()
    {
        var references = ImagesList.SelectedItems
            .OfType<ImageInfo>()
            .Select(i => i.BusinessKey)
            .ToList();
        ViewModel.ImagesPage.SetSelection(references);
    }

    /// <summary>
    /// 选中变化。多选模式下把选中引用同步给 ViewModel（批量删除的唯一事实源），
    /// 顺带在这里切 SelectionMode —— 单选时行为与从前完全一致。
    /// </summary>
    private void ImagesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 单选模式由 TwoWay 的 SelectedItem 管；多选模式才需要同步给批量操作。
        if (!ViewModel.ImagesPage.IsSelectMode) return;
        SyncSelectedReferences();
    }

    /// <summary>进入/退出多选。走 VM 命令以保留「退出时清空勾选」的清理逻辑。</summary>
    private void ToggleSelectMode_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ImagesPage.ToggleSelectModeCommand.CanExecute(null))
            ViewModel.ImagesPage.ToggleSelectModeCommand.Execute(null);
    }

    private void SelectAllVisible_Click(object sender, RoutedEventArgs e)
    {
        // 必须操作 ListView 本身：只改 VM 的 SelectedReferences 不会让行上的勾选变化。
        if (!ViewModel.ImagesPage.IsSelectMode) return;
        ImagesList.SelectAll();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.ImagesPage.IsSelectMode) return;
        ImagesList.SelectedItems.Clear();
        ViewModel.ImagesPage.SetSelection(Array.Empty<string>());
    }

    private void RunSelectedImage_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.ImagesPage.CanRunSelected || ViewModel.ImagesPage.SelectedItem is not { } image) return;
        ContainerCreateWindow.Show(ViewModel, image);
    }
}
