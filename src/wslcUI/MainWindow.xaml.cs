using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using WinRT.Interop;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using wslcUI.Views;
using Microsoft.Extensions.DependencyInjection;

namespace wslcUI;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }

    public MainWindow()
    {
        this.InitializeComponent();
        // TitleBar 控件要求内容延伸到标题栏区域：不设这个标志，窗口顶部会同时
        // 出现系统标题栏和我们的 TitleBar（高度翻倍、按钮点不到）。
        this.ExtendsContentIntoTitleBar = true;
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        // Hand the owner HWND to the VM so its FolderPicker can parent correctly.
        ViewModel.OwnerHandle = WindowNative.GetWindowHandle(this);
        // Set window size (WinUI 3 Window has no Height/Width XAML attributes)
        // 1280x900：够放下 220px 导航 + 340px 详情栏后主列表仍有两列可用宽度；
        // 1100x860 在 1440p 上显得局促，概览页四张卡会被压扁。
        this.AppWindow.Resize(new Windows.Graphics.SizeInt32(1280, 900));
        // 任务栏 / Alt-Tab / 任务管理器里的图标。
        // unpackaged 应用没有包标识，ms-appx:/// 之外的相对路径也不认，必须给绝对路径；
        // 文件由 csproj 的 Content 项复制到输出目录（ApplicationIcon 只嵌进 PE，不落盘）。
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "wslcUI.ico");
        if (File.Exists(iconPath))
        {
            this.AppWindow.SetIcon(iconPath);
            // 标题栏左侧的小图标：TitleBar 是自绘的，系统不会替你画，得显式给 IconSource。
            // 用 file URI 而不是 ms-appx:/// —— unpackaged 下前者不依赖包身份解析。
            var pngPath = Path.Combine(AppContext.BaseDirectory, "Assets", "wslcUI-256.png");
            if (File.Exists(pngPath))
            {
                AppTitleBar.IconSource = new ImageIconSource
                {
                    ImageSource = new BitmapImage(new Uri(pngPath)),
                };
            }
        }
        // NavigationView 的 pane 在窗口初始化阶段会被算成收起（compact），
        // 显式展开一次，避免首次启动只有一条图标带。
        NavView.IsPaneOpen = true;
        // Auto-load data once the window is activated (Window has no Loaded event).
        this.Activated += MainWindow_Activated;
        // 关窗即释放 DI 容器：WslcSdkClient.Dispose 会 Terminate SDK Session，
        // 否则进程退出时 session storage（%LOCALAPPDATA%\wslcUI\session 下的
        // VM / 镜像资源）不会被清理，一直残留。
        this.Closed += MainWindow_Closed;

        // 恢复上次保存的主题（用户偏好），无保存值时保持 VM 默认 = ElementTheme.Default
        var saved = UserSettings.LoadTheme();
        if (saved is not null)
        {
            // ApplicationTheme(Light=0,Dark=1) 与 ElementTheme(Default=0,Light=1,Dark=2)
            // 枚举值不一致，不能直接强转；按语义映射。
            ViewModel.Theme = saved.Value == ApplicationTheme.Dark
                ? ElementTheme.Dark
                : ElementTheme.Light;
        }

        // 主题跟随 VM：用户在顶栏点「主题」翻转 VM.Theme，RootRequestedTheme 同步生效。
        // Grid.RequestedTheme 是 FrameworkElement 上的合法属性（WinUI 3）。
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Root.RequestedTheme = ViewModel.Theme;

        // 仓库登录的密码输入：PasswordBox 没有可绑定的 Password 属性，
        // 只能代码建一个小对话框。返回值直接交给 ViewModel 转进 --password-stdin，
        // 不落盘、不进日志、不留在 ViewModel 状态里。
        ViewModel.PromptPassword = PromptPasswordDialog;

        // 端点面板的平台动作注入：ViewModel 不直接引用 Clipboard / Launcher，
        // 否则它就绑死了 WinRT、无法单测。这里做回调中转。
        ViewModel.CopyText = text =>
        {
            var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
            pkg.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
        };
        ViewModel.OpenUrl = url =>
        {
            // 打开外部程序走shell 执行而不是 WinRT Launcher：
            // 本项目是 **unpackaged**（WindowsPackageType=None），没有包身份时
            // Launcher.LaunchUri 的默认处理器解析并不可靠，而 UseShellExecute
            // 交给Shell 直接命中关联程序，行为与在资源管理器里双击一致。
            try
            {
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true,
                });
                if (proc is null) throw new InvalidOperationException("Shell 未返回进程。");
            }
            catch (System.Exception ex)
            {
                ViewModel.InfoMessage = $"无法打开 {url}：{ex.Message}";
                ViewModel.InfoSeverity = InfoBarSeverity.Warning;
                ViewModel.IsInfoBarOpen = true;
            }
        };

        // 事件合并从 UI 线程启动一次性计时器：第一个事件后 1.2s 刷新，连续
        // 事件不会让刷新无限延期；忙碌、刷新过程中收到的事件会留到后续处理。
        _eventRefreshTimer = App.DispatcherQueue.CreateTimer();
        _eventRefreshTimer.Interval = TimeSpan.FromMilliseconds(EventRefreshDebounceMs);
        _eventRefreshTimer.IsRepeating = false;
        _eventRefreshTimer.Tick += OnEventRefreshTick;
        _eventRefreshCoordinator = new EventRefreshCoordinator(
            () => ViewModel.IsBusy,
            () => _eventRefreshTimer.Start(),
            RefreshEventTargetAsync,
            (target, ex) => AppLog.Warn($"事件自动刷新 {target} 多次失败，等待新事件重试", ex));
        ViewModel.Activity.EngineEventSeen += OnEngineEventSeen;
    }

    /// <summary>事件驱动刷新的去抖窗口（毫秒）。合并引擎事件风暴。</summary>
    private const int EventRefreshDebounceMs = 1200;

    private Microsoft.UI.Dispatching.DispatcherQueueTimer _eventRefreshTimer = null!;
    private EventRefreshCoordinator _eventRefreshCoordinator = null!;
    private readonly CancellationTokenSource _eventRefreshCancellation = new();
    private readonly object _eventDispatchGate = new();
    private EventRefreshTargets _incomingEventTargets;
    private bool _eventDispatchPending;
    private bool _closed;

    // 流回调在后台线程：先按资源类型合并，再最多排入一个 UI 工作项，不能在此线程启动计时器。
    private void OnEngineEventSeen(object? sender, ContainerEvent e)
    {
        lock (_eventDispatchGate)
        {
            if (_closed) return;
            _incomingEventTargets |= EventRefreshCoordinator.Classify(e.Category);
            if (_eventDispatchPending) return;
            _eventDispatchPending = true;
            if (!App.DispatcherQueue.TryEnqueue(DrainEngineEvents)) _eventDispatchPending = false;
        }
    }

    private void DrainEngineEvents()
    {
        EventRefreshTargets targets;
        lock (_eventDispatchGate)
        {
            if (_closed) return;
            targets = _incomingEventTargets;
            _incomingEventTargets = EventRefreshTargets.None;
            _eventDispatchPending = false;
        }
        _eventRefreshCoordinator.Enqueue(targets);
    }

    private async void OnEventRefreshTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        try { await _eventRefreshCoordinator.TimerFiredAsync(); }
        catch (Exception ex)
        {
            // async void 不能让调度异常逃到应用未处理异常路径。
            AppLog.Warn("事件自动刷新调度失败", ex);
        }
    }

    private async Task RefreshEventTargetAsync(EventRefreshTargets target)
    {
        if (!ViewModel.TryBeginEventRefresh())
            throw new InvalidOperationException("无法占用事件刷新锁");
        try
        {
            var ct = _eventRefreshCancellation.Token;
            switch (target)
            {
                case EventRefreshTargets.Containers: await ViewModel.RefreshContainersAsync(ct); break;
                case EventRefreshTargets.Images: await ViewModel.RefreshImagesAsync(ct); break;
                case EventRefreshTargets.Networks: await ViewModel.RefreshNetworksAsync(ct); break;
                case EventRefreshTargets.Volumes: await ViewModel.RefreshVolumesAsync(ct); break;
            }
            if (!_closed) ViewModel.UpdateDashboardSummary();
        }
        finally { ViewModel.EndEventRefresh(); }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        lock (_eventDispatchGate)
        {
            _closed = true;
            _incomingEventTargets = EventRefreshTargets.None;
        }
        this.Activated -= MainWindow_Activated;
        ViewModel.Activity.EngineEventSeen -= OnEngineEventSeen;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _eventRefreshTimer.Stop();
        _eventRefreshTimer.Tick -= OnEventRefreshTick;
        _eventRefreshCoordinator.Dispose();
        _eventRefreshCancellation.Cancel();
        _eventRefreshCancellation.Dispose();
        ViewModel.Activity.Stop();
        AppLog.Info("主窗口关闭，释放资源");
        App.Services.Dispose();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsBusy))
        {
            _eventRefreshCoordinator?.BusyChanged();
        }
        else if (e.PropertyName == nameof(MainViewModel.Theme))
        {
            Root.RequestedTheme = ViewModel.Theme;
            // ElementTheme.Default 含义是「跟系统」，无对应 ApplicationTheme 值，不持久化。
            if (ViewModel.Theme == ElementTheme.Default) return;
            // ElementTheme(Default=0,Light=1,Dark=2) 与 ApplicationTheme(Light=0,Dark=1)
            // 枚举值不一致，不能强转（强转会把 Light 存成 Dark、Dark 存成非法值 2）；
            // 按语义映射。走到这里只可能是 Light/Dark。
            UserSettings.SaveTheme(ViewModel.Theme == ElementTheme.Light
                ? ApplicationTheme.Light
                : ApplicationTheme.Dark);
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentPage))
        {
            // 页面也可由非导航入口切换（如容器空态的「去拉取镜像」按钮），
            // 此时 NavigationView 高亮要跟上，否则侧栏停留在旧页。
            SyncNavSelection();
        }
    }

    /// <summary>把 VM.CurrentPage 反向同步到 NavigationView 选中项。</summary>
    private void SyncNavSelection()
    {
        var tag = ViewModel.CurrentPage.ToString();
        if (NavView.SelectedItem is NavigationViewItem current &&
            string.Equals(current.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            return; // 已是目标项，避免无谓的 SelectionChanged 回环

        foreach (var mi in NavView.MenuItems)
        {
            if (mi is NavigationViewItem nvi &&
                string.Equals(nvi.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                // 触发 SelectionChanged → NavigateCommand，但 CurrentPage 已是同一值，
                // VM 的 setter 不重复通知，无死循环。
                NavView.SelectedItem = nvi;
                return;
            }
        }
    }

    private async void MainWindow_Activated(object sender, WindowActivatedEventArgs e)
    {
        this.Activated -= MainWindow_Activated;
        if (!App.UseFakeBackend) ViewModel.Activity.Start();
        await ViewModel.RefreshCommand.ExecuteAsync(null);
        // 无条件跑一次：首屏是概览页，且状态栏的 wslc 版本号也来自这里
        // （system info 是唯一的引擎版本来源）。
        if (!_closed) await ViewModel.RefreshDashboardCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// 弹出密码输入框并返回用户输入的明文；取消返回 null。
    /// 刻意用 ContentDialog 而非 PasswordBox 绑定：密码只在栈上存在，
    /// 不进任何绑定目标、不进 ViewModel 属性、不可能被 x:Bind 缓存。
    /// </summary>
    private async Task<string?> PromptPasswordDialog()
    {
        var box = new PasswordBox
        {
            PlaceholderText = "密码或 PAT（只经 stdin 传给 wslc，不保存）",
            MinWidth = 320,
        };

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "登录镜像仓库",
            Content = box,
            PrimaryButtonText = "登录",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };

        // 必须 await：对话框的完成需要 UI 线程 pumping，同步等待会自锁整个窗口。
        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary ? box.Password : null;
    }

    /// <summary>
    /// 把 NavigationView 的选中项映射成 VM.CurrentPage。
    /// 用 Tag("Containers" / "Images" / ...) → ViewModel.NavigateCommand 解析。
    /// 不要直接写 VM.CurrentPage —— 走命令保留 OnCurrentPageChanged 的副作用（清搜索、刷新过滤）。
    /// </summary>
    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item) return;
        var tag = item.Tag as string;
        if (string.IsNullOrEmpty(tag)) return;
        if (System.Enum.TryParse<ResourcePage>(tag, ignoreCase: true, out _))
            ViewModel.NavigateCommand.Execute(tag);
    }
}
