using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using wslcUI.ViewModels;
using Windows.System;

namespace wslcUI.Views;

/// <summary>
/// 日志抽屉视图：只处理 ScrollViewer 与用户滚动/键盘交互，日志状态与缓冲全在
/// <see cref="LogsViewModel"/>。向上滚动只暂停界面自动滚动，不停止后台读取；
/// 视图不直接触碰日志内容或任何真实后端资源。
/// </summary>
public sealed partial class LogDrawerView : UserControl
{
    public MainViewModel ViewModel { get; }
    private ScrollViewer? _scrollViewer;
    private bool _isProgrammaticScroll;
    private bool _scrollPending;
    private bool _subscribed;

    public LogDrawerView()
    {
        // 必须在 InitializeComponent 之前赋值：x:Bind 首次求值在它内部发生。
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        LogList.Loaded += OnLogListLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            ViewModel.LogsPanel.AutoScrollRequested += OnAutoScrollRequested;
            _subscribed = true;
        }
        AttachScrollViewer();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            ViewModel.LogsPanel.AutoScrollRequested -= OnAutoScrollRequested;
            _subscribed = false;
        }
        DetachScrollViewer();
    }

    private void OnLogListLoaded(object sender, RoutedEventArgs e) => AttachScrollViewer();

    private void AttachScrollViewer()
    {
        if (_scrollViewer is not null) return;
        _scrollViewer = FindDescendant<ScrollViewer>(LogList);
        if (_scrollViewer is null) return;
        _scrollViewer.ViewChanged += OnLogScrollViewChanged;
        _scrollViewer.SizeChanged += OnLogScrollViewerSizeChanged;
    }

    private void DetachScrollViewer()
    {
        if (_scrollViewer is null) return;
        _scrollViewer.ViewChanged -= OnLogScrollViewChanged;
        _scrollViewer.SizeChanged -= OnLogScrollViewerSizeChanged;
        _scrollViewer = null;
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void OnAutoScrollRequested(object? sender, EventArgs e) => ScheduleScrollToBottom();

    private void OnLogScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ViewModel.LogsPanel.AutoScroll && !ViewModel.LogsPanel.IsUserReadingOldLogs)
            ScheduleScrollToBottom();
    }

    private void ScheduleScrollToBottom()
    {
        if (_scrollPending) return;
        if (!ViewModel.LogsPanel.AutoScroll || ViewModel.LogsPanel.IsUserReadingOldLogs) return;
        _scrollPending = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _scrollPending = false;
            AttachScrollViewer();
            if (_scrollViewer is null) return;
            if (!ViewModel.LogsPanel.AutoScroll || ViewModel.LogsPanel.IsUserReadingOldLogs) return;
            _isProgrammaticScroll = true;
            LogList.UpdateLayout();
            _scrollViewer.UpdateLayout();
            _scrollViewer.ChangeView(null, _scrollViewer.ScrollableHeight, null, disableAnimation: true);
            // 虚拟化列表的最终滚动范围在下一轮布局后才稳定，再补一次到底。
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_scrollViewer is not null && ViewModel.LogsPanel.AutoScroll &&
                    !ViewModel.LogsPanel.IsUserReadingOldLogs)
                {
                    _scrollViewer.UpdateLayout();
                    _scrollViewer.ChangeView(null, _scrollViewer.ScrollableHeight, null, disableAnimation: true);
                }
                _isProgrammaticScroll = false;
            });
        });
    }

    private void OnLogScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_isProgrammaticScroll || _scrollViewer is null) return;
        var atBottom = _scrollViewer.ScrollableHeight - _scrollViewer.VerticalOffset <= 8;
        // 用户向上阅读旧日志：只暂停界面自动滚动，后台跟踪仍继续读取/缓冲。
        ViewModel.LogsPanel.SetUserReadingOldLogs(!atBottom);
    }

    private void LogList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_scrollViewer is null) return;
        var page = Math.Max(48, _scrollViewer.ViewportHeight * 0.9);
        double? target = e.Key switch
        {
            VirtualKey.PageUp => Math.Max(0, _scrollViewer.VerticalOffset - page),
            VirtualKey.PageDown => Math.Min(_scrollViewer.ScrollableHeight, _scrollViewer.VerticalOffset + page),
            VirtualKey.Home => 0,
            VirtualKey.End => _scrollViewer.ScrollableHeight,
            _ => null,
        };
        if (target is null) return;
        e.Handled = true;
        _scrollViewer.ChangeView(null, target.Value, null, disableAnimation: true);
    }
}
