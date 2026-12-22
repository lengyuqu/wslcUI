using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using wslcUI.Services;
using wslcUI.ViewModels;

namespace wslcUI;

public partial class App : Application
{
    // 声明为 ServiceProvider（而非 IServiceProvider）：关窗时 MainWindow 要
    // 调用 Dispose 触发 WslcSdkClient.Dispose → Session.Terminate()。
    public static ServiceProvider Services { get; private set; } = null!;
    public static DispatcherQueue DispatcherQueue { get; private set; } = null!;
    public static Window? MainWindow { get; private set; }
    /// <summary>设置 WSLCUI_BACKEND=fake 时用于隔离 GUI 验收：主数据全部走内存 Fake，且不启动真实事件/终端入口。</summary>
    public static bool UseFakeBackend { get; private set; }

    public App()
    {
        this.InitializeComponent();

        // 系统日志（移植自 wslstack）：进程内的第一件事就是把它立起来，
        // 之后的启动流程、未处理异常才有处可落。日志失败不影响主流程。
        AppLog.Initialize("gui");
        AppLog.Info("应用启动");

        // 未处理异常落盘：InfoBar 能接住的错误走 MainViewModel.ShowError；
        // 接不住的（XAML 绑定崩溃、后台线程异常）只能靠这两个钩子留痕。
        this.UnhandledException += (_, e) =>
            AppLog.Error("UI 未处理异常", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error("进程级未处理异常", e.ExceptionObject as System.Exception);

        // 在 Application 创建阶段读取并应用主题。App 继承自 Application（DependencyObject）
        // 且自带 RequestedTheme 属性（Window 没有 RequestedTheme），App-level 的 RequestedTheme
        // 会被 Window.Content 及所有子元素正确继承并触发 ThemeResource 重解析。
        // 在 MainWindow 构造之前调用，XAML 树构建期间就拿到正确的 theme。
        var saved = UserSettings.LoadTheme();
        if (saved is not null) this.RequestedTheme = saved.Value;

        DispatcherQueue = DispatcherQueue.GetForCurrentThread();

        var services = new ServiceCollection();

        // Real backend: drives wslc via the Microsoft.WSL.Containers SDK.
        UseFakeBackend = string.Equals(
            Environment.GetEnvironmentVariable("WSLCUI_BACKEND"), "fake", StringComparison.OrdinalIgnoreCase);
        if (UseFakeBackend)
            services.AddSingleton<IWslcClient, FakeWslcClient>();
        else
            services.AddSingleton<IWslcClient, WslcSdkClient>();
        //
        // To run the UI without WSL installed (pure XAML/VM development), swap the
        // line above for the fake implementation:
        //     services.AddSingleton<IWslcClient, FakeWslcClient>();

        // Confirmation dialogs for destructive operations (delete container/image/…).
        services.AddSingleton<IDialogService, DialogService>();
        // v1.7.0 容器配置模板：独立于 settings.json 的用户应用数据目录（可用 WSLCUI_TEMPLATES_DIR 隔离）。
        services.AddSingleton(_ => ContainerTemplateStore.CreateDefault());

        services.AddSingleton<MainViewModel>();

        Services = services.BuildServiceProvider();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindow = new MainWindow();
        MainWindow.Activate();
    }
}
