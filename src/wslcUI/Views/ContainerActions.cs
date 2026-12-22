using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.Terminal;
using wslcUI.ViewModels;

namespace wslcUI.Views;

/// <summary>
/// 容器级窗口动作（终端 / attach / 文件浏览）的共用入口。
///
/// <para>
/// 这三件事原本写在 <c>MainWindow.xaml.cs</c> 里 —— 那时按钮只存在于容器列表。
/// 容器列表拆成独立 <see cref="ContainersView"/> 后，详情面板（仍在 MainWindow）
/// 和列表页都要调同一套逻辑；复制一份必然漂移，所以提到这里。
/// </para>
/// <para>
/// 不做成实例服务：它不持有任何状态，且必须在 code-behind 里同步调用。
/// </para>
/// </summary>
internal static class ContainerActions
{
    /// <summary>
    /// 打开交互式终端（<c>wslc exec -it</c>，经 ConPTY 真 TTY）。
    /// 开窗前先做健康预检：机器级 attach 故障时（子进程 0xC0000142 启动即死）
    /// 弹诊断，而不是开一个永远黑屏的死窗口。
    /// </summary>
    public static Task OpenTerminalAsync(MainViewModel viewModel, ContainerInfo target, XamlRoot? xamlRoot)
    {
        return OpenInteractiveAsync(viewModel, target, xamlRoot, TerminalWindow.Mode.Exec);
    }

    /// <summary>
    /// 附加到运行中容器的前台进程（<c>wslc attach</c>），
    /// 区别于 exec 的「启动一个新进程」。调用方负责确认容器 Running。
    /// </summary>
    public static Task OpenAttachAsync(MainViewModel viewModel, ContainerInfo target, XamlRoot? xamlRoot)
    {
        return OpenInteractiveAsync(viewModel, target, xamlRoot, TerminalWindow.Mode.Attach);
    }

    /// <summary>
    /// 打开容器内文件浏览窗口。与 exec 同源限制：<c>wslc exec</c> 需要容器
    /// **正在运行**，所以调用方必须先用 <c>CanAttachContainer</c> 守门。
    /// </summary>
    public static void OpenFiles(MainViewModel viewModel, ContainerInfo target)
    {
        if (App.UseFakeBackend)
        {
            ShowFakeIsolationMessage(viewModel);
            return;
        }
        var identity = CaptureIdentity(target, () => viewModel.Containers);
        if (!IsSelected(viewModel, target) || !identity.IsCurrent())
        {
            ShowIdentityError(viewModel);
            return;
        }
        new ContainerFilesWindow(identity).Activate();
    }

    private static async Task OpenInteractiveAsync(
        MainViewModel viewModel, ContainerInfo target, XamlRoot? xamlRoot, TerminalWindow.Mode mode)
    {
        if (App.UseFakeBackend)
        {
            ShowFakeIsolationMessage(viewModel);
            return;
        }
        var identity = CaptureIdentity(target, () => viewModel.Containers);
        if (!IsSelected(viewModel, target) || !identity.IsCurrent())
        {
            ShowIdentityError(viewModel);
            return;
        }

        var launched = await LaunchAfterPreflightAsync(identity,
            () => IsSelected(viewModel, target),
            () => EnsureConPtyHealthyAsync(xamlRoot),
            id => new TerminalWindow(identity.Name, id, mode).Activate());
        if (!launched && (!identity.IsCurrent() || !IsSelected(viewModel, target)))
            ShowIdentityError(viewModel);
    }

    // 保持不依赖窗口/真实 ConPTY 的接缝，便于确定性测试等待中的身份变化。
    internal static async Task<bool> LaunchAfterPreflightAsync(ContainerIdentityLease identity,
        Func<bool> stillSelected, Func<Task<bool>> preflight, Action<string> launch)
    {
        if (!identity.IsCurrent() || !stillSelected()) return false;
        if (!await preflight()) return false;
        if (!identity.IsCurrent() || !stillSelected()) return false;
        launch(identity.Id);
        return true;
    }

    private static bool IsSelected(MainViewModel viewModel, ContainerInfo target) =>
        viewModel.CanAttachContainer && ReferenceEquals(viewModel.SelectedContainer, target);

    internal static ContainerIdentityLease CaptureIdentity(
        ContainerInfo target, Func<IReadOnlyCollection<ContainerInfo>> getContainers)
    {
        var name = target.Name;
        var id = target.Id;
        return new ContainerIdentityLease(name, id, () =>
        {
            var result = StatsContainerNavigationResolver.Resolve(name, id, getContainers());
            return target.IsRunning && string.Equals(target.Name, name, StringComparison.Ordinal) &&
                result.IsSuccess && ReferenceEquals(result.Target, target);
        });
    }

    private static void ShowIdentityError(MainViewModel viewModel)
    {
        const string message = "容器身份已变化或无法确认；请刷新列表后重新选择。";
        viewModel.Status = message;
        viewModel.InfoMessage = message;
        viewModel.InfoSeverity = InfoBarSeverity.Warning;
        viewModel.IsInfoBarOpen = true;
    }

    private static void ShowFakeIsolationMessage(MainViewModel viewModel)
    {
        const string message = "当前为 Fake 隔离验收模式：终端/附加/文件浏览会连接真实后端，已禁用这些入口。";
        viewModel.Status = message;
        viewModel.InfoMessage = message;
        viewModel.InfoSeverity = InfoBarSeverity.Informational;
        viewModel.IsInfoBarOpen = true;
    }

    /// <summary>
    /// ConPTY 健康预检（内部带 5 分钟缓存）。探测要起一次 conhost 并等子进程退出
    /// （最长 5s），放在线程池执行，不阻塞 UI 线程；await 续体经
    /// DispatcherQueueSynchronizationContext 回到 UI 线程，弹对话框安全。
    /// </summary>
    public static async Task<bool> EnsureConPtyHealthyAsync(XamlRoot? xamlRoot)
    {
        var (healthy, exitCode) = await Task.Run(PseudoConsole.ProbeHealth);
        if (healthy) return true;

        // 0xFFFFFFFF = 探针自身失败（非子进程退出码），文案区分开避免误导。
        var reason = exitCode == unchecked((int)0xFFFFFFFF)
            ? "ConPTY 探测过程自身失败（无法创建伪控制台或启动测试进程）"
            : $"测试子进程退出码 0x{unchecked((uint)exitCode):X8}";
        var dialog = new ContentDialog
        {
            Title = "终端功能暂不可用",
            Content = $"此机器的 ConPTY 组件存在系统故障（{reason}），" +
                      "打开的终端窗口将无法显示任何输出。\n\n" +
                      "建议：安装 Windows 更新后重试；也可把此退出码反馈给系统管理员。",
            CloseButtonText = "知道了",
            XamlRoot = xamlRoot,
        };
        _ = dialog.ShowAsync();
        return false;
    }
}
