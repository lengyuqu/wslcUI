using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Text;
using Windows.System;
using wslcUI.Services;
using wslcUI.Terminal;

namespace wslcUI;

/// <summary>
/// Interactive container terminal（R3：XTerm.NET 集成）。
/// Launches `wslc exec -it &lt;id&gt; /bin/sh` inside a Windows Pseudoconsole
/// (see Services/ConPty.cs); the byte stream feeds an <see cref="XTerm.Terminal"/>,
/// rendered cell-by-cell by <see cref="TerminalView"/>.
/// 架构与选型见 docs/TERMINAL-RENDER-DECISION.md；R1 的 VtStripper+RichTextBlock
/// 路径已被此实现替代（保留在仓库作回退种子）。
/// </summary>
public sealed partial class TerminalWindow : Window
{
    /// <summary>
    /// 终端打开模式：
    /// - <see cref="Exec"/>：在容器内启动新进程（`wslc exec -it &lt;id&gt; /bin/sh`）。
    ///   适用于任何可启动容器；与 docker desktop 的「exec」一致。
    /// - <see cref="Attach"/>：附加到容器内**当前**前台进程（`wslc attach &lt;id&gt;`）。
    ///   仅 Running 容器有意义（容器内必须有前台 stdin/stdout），UI 在按钮处守门。
    /// </summary>
    public enum Mode { Exec, Attach }

    /// <summary>
    /// 构造 ConPTY 命令行。抽出来便于单测覆盖两条分支
    /// （容器标识加引号防 CreateProcessW 拆分参数是稳定不变的事实，
    /// 但命令拼接本身是会被未来的 wslc flag 改动影响的部分）。
    /// </summary>
    internal static string BuildCommand(string exePath, string container, Mode mode) => mode switch
    {
        Mode.Attach => $"\"{exePath}\" attach \"{container}\"",
        _ => $"\"{exePath}\" exec -it \"{container}\" /bin/sh",
    };

    private readonly PseudoConsole? _pty;
    private readonly XTerm.Terminal? _terminal;

    // 等宽字符单元尺寸（一次测量缓存），用于 窗口px → 终端cols/rows 换算。
    private double _cellWidth, _cellHeight;

    /// <summary>
    /// PTY 输出的跨块 UTF-8 解码器。字节流按块到达（读缓冲 4 KB），一个 CJK 字符的
    /// 3 个字节可能被切断在两块边界上，无状态的 <c>Encoding.UTF8.GetString</c> 会把
    /// 残缺前缀解成 U+FFFD（中文日志/vim 一滚动就花屏）。必须在 UI 线程上使用，
    /// 且每个终端窗口各自持有（有状态，共享会互相啃掉半截字符）。
    /// </summary>
    private readonly Utf8StreamDecoder _utf8 = new();

    // 关窗标记：PTY 读线程是后台线程，窗口关闭后输出回调仍可能到达。
    private volatile bool _closed;

    public TerminalWindow(string containerName, string containerId, Mode mode = Mode.Exec)
    {
        if (!ContainerIdMatcher.IsUsable(containerId))
            throw new ArgumentException("缺少可信的容器 ID。", nameof(containerId));
        this.InitializeComponent();
        Title = mode switch
        {
            Mode.Attach => $"附加 — {containerName}",
            _ => $"终端 — {containerName}",
        };
        this.AppWindow.Resize(new Windows.Graphics.SizeInt32(900, 560));
        this.Closed += TerminalWindow_Closed;

        try
        {
            var exe = WslcCli.ExePath;
            // 名称仅用于展示；进程目标必须是等待预检前捕获的 ID。
            var cmd = BuildCommand(exe, containerId, mode);
            _pty = new PseudoConsole(cmd, 100, 30);

            _terminal = new XTerm.Terminal(new XTerm.Options.TerminalOptions
            {
                Cols = 100,
                Rows = 30,
                Scrollback = 1000,
            });
            View.Setup(_terminal);

            // 真键盘输入 → PTY stdin（R4）：TerminalView 汇聚 KeyDown/字符/
            // 粘贴为文本段，这里统一编码为 UTF-8 写入。Terminal 侧不参与
            // 输入回显（echo 由 PTY 对端经 OutputReceived 回流）。
            View.InputData += data =>
            {
                if (_closed || _pty is null) return;
                _pty.Write(Encoding.UTF8.GetBytes(data));
            };
            // 终端主动应答（如应用查询 DA/DSR，Terminal 生成响应）→ PTY
            _terminal.DataReceived += (_, e) =>
            {
                if (_closed || _pty is null || string.IsNullOrEmpty(e.Data)) return;
                _pty.Write(Encoding.UTF8.GetBytes(e.Data));
            };

            // PTY 输出 → Terminal（UI 线程：Terminal 非线程安全，渲染事件也在 UI 线程）
            _pty.OutputReceived += data =>
            {
                if (_closed) return;
                var terminal = _terminal;
                DispatcherQueue.TryEnqueue(() =>
                {
                    // 窗口关闭后仍可能有已入队的输出回调：Terminal 已 Dispose。
                    if (_closed || terminal is null) return;
                    var text = _utf8.Decode(data);
                    if (text.Length == 0) return;   // 整块都落在未完成的前缀里，不是失败
                    try { terminal.Write(text); }
                    catch (ObjectDisposedException) { /* 关窗竞态，忽略 */ }
                });
            };

            // 视口尺寸 → Terminal.Resize → PTY.Resize（真终端跟随窗口）。
            // 必须监听 ScrollViewer 而不是 TerminalView：后者的高度由内容
            // （rows × cellHeight）决定，窗口变高时它不会跟着变，rows 会永远停在初始值。
            OutputScroller.SizeChanged += OnViewportSizeChanged;
        }
        catch (Exception ex)
        {
            _terminal = null;
            // 启动失败：InputBox 降级为错误横幅（PTY 正常时会收起它）。
            // attach 失败原因不同（容器内无前台进程 / PID 1 已退出），
            // 给一条更有针对性的建议；exec 仍提示 start。
            InputBox.Visibility = Visibility.Visible;
            InputBox.PlaceholderText = mode == Mode.Attach
                ? $"无法附加到容器: {ex.Message} — 容器内可能有前台 stdin/stdout 进程才能 attach。"
                : $"无法启动终端: {ex.Message} — 请确认容器 {containerName} 正在运行。";
        }

        // 判据是「Terminal 装配完成」而不是「PTY 建好了」：异常若发生在 _pty 创建之后
        // （Terminal/View.Setup/事件订阅任一环节），用 _pty 判存活会刚把错误横幅显示出来
        // 又收起，用户只拿到一个无提示的黑屏。catch 里已把 _terminal 置 null，
        // 因此它非 null 等价于「整条启动链路都成功」。
        if (_terminal is not null)
        {
            // PTY 正常：真键盘直打，行输入框收起（失败时保留为错误横幅）
            InputBox.Visibility = Visibility.Collapsed;
        }
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_terminal is null || _pty is null) return;
        if (!EnsureCellMetrics()) return;

        // ScrollViewer 的 1px 边框不属于可视内容。
        var width = Math.Max(0, e.NewSize.Width - 2);
        var height = Math.Max(0, e.NewSize.Height - 2);
        var cols = Math.Max(20, (int)(width / _cellWidth));
        var rows = Math.Max(5, (int)(height / _cellHeight));
        if (cols == _terminal.Cols && rows == _terminal.Rows) return;

        _terminal.Resize(cols, rows);
        _pty.Resize(cols, rows);
    }

    /// <summary>
    /// 测量等宽字符单元尺寸（一次，缓存）。用 10 个 'M' 的探针 TextBlock
    /// 离屏 Measure：比「首行 TextBlock 期望宽 / Cols」可靠——首行为空或
    /// 不满宽时旧法会得到偏小的 cell 宽，resize 换算系统性偏差。
    /// </summary>
    private bool EnsureCellMetrics()
    {
        if (_cellWidth > 0 && _cellHeight > 0) return true;

        var probe = new TextBlock
        {
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            FontSize = TerminalView.FontSize,
            Text = new string('M', 10),
        };
        probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        if (probe.DesiredSize.Width <= 0 || probe.DesiredSize.Height <= 0) return false;

        _cellWidth = probe.DesiredSize.Width / 10;
        _cellHeight = probe.DesiredSize.Height;
        return true;
    }

    private void InputBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || _pty is null) return;
        var line = InputBox.Text;
        InputBox.Text = "";
        // PTY 行规范下按 Enter 应发 \r（icrnl 会转成 \n）。
        _pty.Write(Encoding.UTF8.GetBytes(line + "\r"));
    }

    private void TerminalWindow_Closed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _pty?.Dispose();
        (_terminal as IDisposable)?.Dispose();
    }
}
