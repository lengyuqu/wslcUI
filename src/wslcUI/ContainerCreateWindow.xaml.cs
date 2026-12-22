using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;

namespace wslcUI;

/// <summary>独立「创建容器」窗口：完整参数表单 + 实时校验/命令预览 + 创建/启动/取消。</summary>
public sealed partial class ContainerCreateWindow : Window
{
    private static readonly List<ContainerCreateWindow> OpenWindows = new();
    public ContainerCreateViewModel ViewModel { get; }
    private bool _allowClose;
    private bool _closeRequested;
    private bool _closed;

    public ContainerCreateWindow(MainViewModel shell, ImageInfo? prefillImage = null, string? prefillReference = null)
    {
        ViewModel = new ContainerCreateViewModel(
            App.Services.GetRequiredService<IWslcClient>(), shell, prefillImage, prefillReference,
            App.Services.GetRequiredService<ContainerTemplateStore>());
        this.InitializeComponent();
        this.Title = "创建容器 — wslcUI";
        this.AppWindow.Resize(new Windows.Graphics.SizeInt32(1000, 860));
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "wslcUI.ico");
        if (File.Exists(iconPath)) this.AppWindow.SetIcon(iconPath);
        Root.RequestedTheme = shell.Theme;
        ViewModel.OwnerHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ViewModel.CloseRequested += OnViewModelCloseRequested;
        ViewModel.OperationFinished += OnViewModelOperationFinished;
        this.AppWindow.Closing += OnAppWindowClosing;
        this.Closed += OnClosed;
    }

    public static ContainerCreateWindow Show(
        MainViewModel shell, ImageInfo? prefillImage = null, string? prefillReference = null)
    {
        var window = new ContainerCreateWindow(shell, prefillImage, prefillReference);
        OpenWindows.Add(window);
        window.Activate();
        return window;
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e)
    {
        _allowClose = true;
        Close();
    }

    private void OnViewModelOperationFinished(object? sender, EventArgs e)
    {
        if (_closeRequested && !_closed && !ViewModel.IsSubmitting)
        {
            _allowClose = true;
            Close();
        }
    }

    private void OnAppWindowClosing(Microsoft.UI.Windowing.AppWindow sender,
        Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_allowClose || !ViewModel.IsSubmitting) return;
        args.Cancel = true;
        _closeRequested = true;
        if (ViewModel.CanCancel && ViewModel.CancelCommand.CanExecute(null))
            ViewModel.CancelCommand.Execute(null);
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        if (_closed) return;
        _closed = true;
        OpenWindows.Remove(this);
        ViewModel.CloseRequested -= OnViewModelCloseRequested;
        ViewModel.OperationFinished -= OnViewModelOperationFinished;
        ViewModel.Dispose();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsSubmitting)
        {
            _closeRequested = true;
            if (ViewModel.CanCancel && ViewModel.CancelCommand.CanExecute(null))
                ViewModel.CancelCommand.Execute(null);
            return;
        }
        Close();
    }

    private void CancelOperation_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CancelCommand.CanExecute(null)) ViewModel.CancelCommand.Execute(null);
    }

    private void CopyPreview_Click(object sender, RoutedEventArgs e)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(ViewModel.PreviewText ?? "");
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        ViewModel.OperationStatus = "已复制命令预览（仅用于展示/复制，敏感值已脱敏时不可直接执行）。";
    }

    private void ImageSearch_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is ImageInfo image)
            ViewModel.SelectImage(image);
    }

    private void ImageSearch_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is ImageInfo image)
            ViewModel.SelectImage(image);
        else if (!string.IsNullOrWhiteSpace(args.QueryText))
            ViewModel.ImageSearchText = args.QueryText.Trim();
    }

    private void RemovePort_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ContainerPortMapping port)
            ViewModel.RemovePort(port);
    }

    private void RemoveVolumeMount_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ContainerVolumeMapping mount)
            ViewModel.RemoveVolumeMount(mount);
    }

    private void RemoveEnvironmentVariable_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ContainerEnvironmentVariable variable)
            ViewModel.RemoveEnvironmentVariable(variable);
    }

    private async void PickEnvironmentFile_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.PickEnvironmentFileCommand.CanExecute(null))
            await ViewModel.PickEnvironmentFileCommand.ExecuteAsync(null);
    }

    private async void LoadTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ContainerTemplate template)
            await ViewModel.RequestLoadTemplateAsync(template);
    }

    private void RenameTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ContainerTemplate template)
            ViewModel.BeginRename(template);
    }

    private void DeleteTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ContainerTemplate template)
            ViewModel.RequestDelete(template);
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || !ViewModel.IsTemplatePanelOpen) return;
        if (ViewModel.IsLoadReplaceConfirmOpen)
            ViewModel.CancelReplaceAndLoadCommand.Execute(null);
        else if (ViewModel.IsDeleteConfirmOpen)
            ViewModel.CancelDeleteCommand.Execute(null);
        else if (ViewModel.IsRenameOpen)
            ViewModel.CancelRenameCommand.Execute(null);
        else
            ViewModel.CloseTemplatePanelCommand.Execute(null);
        e.Handled = true;
    }
}
