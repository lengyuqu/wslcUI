using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using XTerm;
using XTerm.Buffer;

namespace wslcUI.Terminal;

/// <summary>
/// R3：XTerm.NET 终端视图（cell 渲染层）。
///
/// 职责：订阅 <see cref="XTerm.Terminal"/> 的 <see cref="XTerm.Terminal.BufferChanged"/>，
/// 把 <c>Buffer.Lines[y][x]</c> 的 cell 矩阵渲染为行级 <see cref="TextBlock"/> +
/// run 着色（连续同属性 cell 合并为一个 run）。选型与架构见
/// docs/TERMINAL-RENDER-DECISION.md。
///
/// 渲染策略（v1）：整屏重绘 + 视口外行回收。全屏程序（vi/top）每次 BufferChanged
/// 都是整屏或大区域更新，diff 优化收益有限；滚动场景靠行池复用控制分配。
/// 若后续性能不足，替换为 Win2D CanvasControl 自绘（接口不变）。
/// </summary>
public sealed class TerminalView : Panel
{
    private readonly List<TextBlock> _rowBlocks = new();
    private bool _dirty = true;
    private XTerm.Terminal? _terminal;

    private const string FontName = "Consolas";
    internal const double FontSize = 13.5; // TerminalWindow 的 cell 测量探针复用同一字号

    /// <summary>绑定终端实例（XAML 构造无参，运行时注入）。只能调用一次。</summary>
    public void Setup(XTerm.Terminal terminal)
    {
        if (_terminal is not null)
            throw new InvalidOperationException("TerminalView 已绑定终端实例。");
        _terminal = terminal;
        RebuildRowPool();
        // 订阅与 Loaded/Unloaded 成对：控件可能被卸载后**重新加载**（XAML 树
        // 重建 / 父容器切换）。此前 Unloaded 解绑后 Loaded 只调 Render() 不重绑，
        // 二次加载后 BufferChanged 再无订阅者 → _dirty 永不置位 → 画面冻结。
        _terminal.BufferChanged += OnBufferChanged;
        Loaded += OnViewLoaded;
        Unloaded += OnViewUnloaded;
        SizeChanged += (_, _) => InvalidateMeasure();
        Render();
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        var terminal = _terminal;
        if (terminal is null) return;
        // 幂等订阅：Setup 已订阅过一次，先解绑再绑，避免重复回调。
        terminal.BufferChanged -= OnBufferChanged;
        terminal.BufferChanged += OnBufferChanged;
        // 卸载期间 PTY 可能已写入新内容 —— 强制一次全量重绘追平。
        _dirty = true;
        Render();
    }

    private void OnViewUnloaded(object sender, RoutedEventArgs e) =>
        _terminal?.BufferChanged -= OnBufferChanged;

    /// <summary>当前绑定的终端（未绑定为 null）。</summary>
    public XTerm.Terminal? Terminal => _terminal;

    /// <summary>
    /// 键盘输入产生的待发送数据（转义序列 / 可打印字符 / 粘贴文本）。
    /// TerminalWindow 订阅后写入 PTY stdin。视图自身不接触 PTY。
    /// </summary>
    public event Action<string>? InputData;

    public TerminalView()
    {
        // Panel 默认不可聚焦/不参与 hit-test：终端要接收键盘事件，
        // IsTabStop + 透明背景（空区域可点）+ 点击聚焦三者缺一不可。
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Tapped += (_, _) => Focus(FocusState.Pointer);
        Loaded += (_, _) => Focus(FocusState.Programmatic);
        KeyDown += OnViewKeyDown;
        CharacterReceived += OnViewCharacterReceived;
    }

    // ------------------------------------------------------------------
    //  键盘输入（R4：真键盘转发）
    // ------------------------------------------------------------------

    private void OnViewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (InputData is null) return;

        // 粘贴：Shift+Insert / Ctrl+Shift+V（终端惯例：Ctrl+V 仍发 \x16）
        var mods = GetModifierState();
        if (mods.HasFlag(VirtualKeyModifiers.Shift) &&
            (e.Key == VirtualKey.Insert || (mods.HasFlag(VirtualKeyModifiers.Control) && e.Key == VirtualKey.V)))
        {
            _ = PasteAsync();
            e.Handled = true;
            return;
        }

        var data = TerminalInputMapper.KeyDown(e.Key, mods,
            _terminal is null ? null : (k, m) => _terminal.GenerateKeyInput(k, m));
        if (data is null) return;
        InputData(data);
        e.Handled = true;
    }

    private void OnViewCharacterReceived(object sender, CharacterReceivedRoutedEventArgs e)
    {
        if (InputData is null) return;
        // 控制字符（<0x20、DEL）走 KeyDown 路径（已 Handled 才不会到这，
        // 但 WinUI 某些组合仍会派发——兜底忽略，防 Ctrl+C 双发）。
        if (e.Character < ' ' || e.Character == '\x7f') return;
        InputData(e.Character.ToString());
        e.Handled = true;
    }

    private async System.Threading.Tasks.Task PasteAsync()
    {
        try
        {
            var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (!content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)) return;
            var text = await content.GetTextAsync();
            if (string.IsNullOrEmpty(text)) return;
            // 终端输入行分隔用 \r（shell 的 icrnl 语义），\r\n 会导致命令双执行
            text = text.Replace("\r\n", "\r").Replace('\n', '\r');
            InputData?.Invoke(text);
        }
        catch
        {
            // 剪贴板读取失败（被占用/权限）：静默，不打断输入流
        }
    }

    private static VirtualKeyModifiers GetModifierState()
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread;
        VirtualKeyModifiers m = VirtualKeyModifiers.None;
        if (state(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            m |= VirtualKeyModifiers.Control;
        if (state(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            m |= VirtualKeyModifiers.Menu;
        if (state(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            m |= VirtualKeyModifiers.Shift;
        return m;
    }

    private void RebuildRowPool()
    {
        var terminal = _terminal ?? throw new InvalidOperationException("TerminalView 未 Setup。");
        foreach (var tb in _rowBlocks) Children.Remove(tb);
        _rowBlocks.Clear();
        for (var y = 0; y < terminal.Rows; y++)
        {
            var tb = CreateRowBlock();
            _rowBlocks.Add(tb);
            Children.Add(tb);
        }
    }

    private TextBlock CreateRowBlock() => new()
    {
        FontFamily = new FontFamily(FontName),
        FontSize = FontSize,
        TextWrapping = TextWrapping.NoWrap,
    };

    /// <summary>
    /// 缓冲区变化 → 置脏位并**主动请求一次布局**。
    /// 只置脏位是不够的：<see cref="Render"/> 的调用点只有 <c>Loaded</c> 和
    /// <see cref="MeasureOverride"/>，不触发布局就再没有第二次重绘，画面会停在
    /// 开窗那一帧直到用户拖动窗口尺寸。布局系统会把同一渲染周期内的多次
    /// InvalidateMeasure 合并成一次 measure，逐行 BufferChanged 不会放大开销。
    /// 回调来自 <c>Terminal.Write</c>（UI 线程），与 Render 改动 Inlines 同一线程。
    /// </summary>
    private void OnBufferChanged(object? sender, XTerm.Events.TerminalEvents.BufferChangedEventArgs e)
    {
        _dirty = true;
        InvalidateMeasure();
    }

    // UI 线程上调用：把 cell 矩阵渲染到行池。
    public void Render()
    {
        var terminal = _terminal;
        if (terminal is null || !_dirty) return;
        _dirty = false;

        // 尺寸变化（Resize）：重建行池
        if (_rowBlocks.Count != terminal.Rows)
            RebuildRowPool();

        for (var y = 0; y < terminal.Rows; y++)
        {
            var tb = _rowBlocks[y];
            tb.Inlines.Clear();
            RenderRow(tb, terminal.Buffer.Lines[y]);
        }
    }

    private void RenderRow(TextBlock tb, BufferLine? line)
    {
        if (line is null) return;
        // 行池复用 TextBlock：高亮范围必须每次重建，否则会叠加到上一帧。
        tb.TextHighlighters.Clear();

        // 连续同属性 cell 合并为一个 run（同色整行是常态，合并后 run 数接近 1）
        var run = new Run { Text = "", Foreground = DefaultFgBrush };
        var pending = new System.Text.StringBuilder();
        // Run 在 WinUI 没有 Background 属性：背景色只能通过 TextBlock 的
        // TextHighlighter（字符区间）绘制。
        var highlights = new List<(int Start, int Length, Brush Background)>();
        Brush? runBackground = null;
        var offset = 0;
        int curFg = ColorCode.DefaultFg, curBg = ColorCode.DefaultBg, curExt = 0;

        void Flush()
        {
            if (pending.Length == 0) return;
            run.Text = pending.ToString();
            tb.Inlines.Add(run);
            if (runBackground is not null)
                highlights.Add((offset, pending.Length, runBackground));
            offset += pending.Length;
            pending.Clear();
        }

        var cols = Math.Min(line.Length, _terminal?.Cols ?? 80);
        var prevWide = false; // 上一格是否为双宽字符（CJK 等）
        for (var x = 0; x < cols; x++)
        {
            var cell = line[x];

            // 双宽字符在 cell 缓冲占 2 格：首格存字符，第二格 CodePoint=0、
            // Content 为空。但空白未写格也是 CodePoint=0——用 wcwidth 判定
            // 前格是否宽字符来区分：宽字符续格整格跳过（TextBlock 里 CJK
            // 字形本身 ≈ 2 个拉丁格宽，补空格会多出一列导致错位）。
            string emit;
            if (cell.CodePoint == 0)
            {
                if (prevWide)
                {
                    // 宽字符的续格：跳过，并且**必须**清掉标志 ——
                    // 否则同一行后续所有空白格（同样是 CodePoint==0）都会被吞掉。
                    prevWide = false;
                    continue;
                }
                emit = " ";
            }
            else
            {
                emit = cell.Content;
                prevWide = CellWidth(cell.CodePoint) == 2;
            }

            var a = cell.Attributes;
            if (a.Fg != curFg || a.Bg != curBg || a.Extended != curExt)
            {
                Flush();
                curFg = a.Fg; curBg = a.Bg; curExt = a.Extended;

                var inverse = (a.Extended & (int)AttributeFlags.Inverse) != 0;
                var fgCode = inverse ? a.Bg : a.Fg;
                var bgCode = inverse ? a.Fg : a.Bg;

                // inverse：把原来的背景当文字、原来的前景当底色。
                // 默认色（256/257）单独映射到主题前景/终端底色，不能落进调色板索引
                // （否则 ESC[7m 的默认背景 257 会被当成调色板索引 1 = 暗红）。
                var fg = inverse
                    ? (ColorCode.IsDefaultColor(fgCode) ? InverseTextBrush : BrushFor(fgCode, foreground: true))
                    : BrushFor(fgCode, foreground: true);
                runBackground = ColorCode.IsDefaultColor(bgCode)
                    ? (inverse ? DefaultFgBrush : null)
                    : BrushFor(bgCode, foreground: false);

                run = new Run
                {
                    Foreground = fg,
                    FontWeight = (a.Extended & (int)AttributeFlags.Bold) != 0
                        ? Microsoft.UI.Text.FontWeights.Bold
                        : Microsoft.UI.Text.FontWeights.Normal,
                };
            }
            pending.Append(emit);
        }
        Flush();

        foreach (var (start, length, background) in highlights)
        {
            var highlighter = new TextHighlighter { Background = background };
            highlighter.Ranges.Add(new TextRange { StartIndex = start, Length = length });
            tb.TextHighlighters.Add(highlighter);
        }
    }

    // Wcwidth 是 XTerm.NET 的传递依赖（同一作者维护，与解释器的宽度判定一致）。
    private static int CellWidth(int codePoint) => Wcwidth.UnicodeCalculator.GetWidth(codePoint);

    // --------------------------------------------------------------------
    //  调色板：XTerm.NET 的 Fg/Bg 是 int 编码（< 0 = 默认；0-255 = 256 色索引；
    //  >= 0x1000000 = 真彩色 RGB）。v1 支持 256 色索引，真彩色降级为索引取色。
    //  与 R1 的 TerminalWindow 调色板同源（xterm 标准）。
    // --------------------------------------------------------------------

    private static readonly SolidColorBrush[] Palette = BuildPalette();

    private static SolidColorBrush[] BuildPalette()
    {
        (byte R, byte G, byte B)[] base16 =
        {
            (0x00, 0x00, 0x00), (0xCD, 0x00, 0x00), (0x00, 0xCD, 0x00), (0xCD, 0xCD, 0x00),
            (0x00, 0x00, 0xEE), (0xCD, 0x00, 0xCD), (0x00, 0xCD, 0xCD), (0xE5, 0xE5, 0xE5),
            (0x7F, 0x7F, 0x7F), (0xFF, 0x00, 0x00), (0x00, 0xFF, 0x00), (0xFF, 0xFF, 0x00),
            (0x5C, 0x5C, 0xFF), (0xFF, 0x00, 0xFF), (0x00, 0xFF, 0xFF), (0xFF, 0xFF, 0xFF),
        };
        var p = new SolidColorBrush[256];
        for (var i = 0; i < 16; i++)
            p[i] = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, base16[i].R, base16[i].G, base16[i].B));
        var levels = new byte[] { 0, 95, 135, 175, 215, 255 };
        for (var i = 16; i < 232; i++)
        {
            var c = i - 16;
            p[i] = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF,
                levels[c / 36], levels[(c / 6) % 6], levels[c % 6]));
        }
        for (var i = 232; i < 256; i++)
        {
            var g = (byte)(8 + (i - 232) * 10);
            p[i] = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, g, g, g));
        }
        return p;
    }

    private static Brush DefaultFgBrush =>
        (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

    /// <summary>
    /// 反显时默认色的文字画笔：取与主题前景相反的明暗，保证「主题前景当底色」时仍可读。
    /// 不能用 LogPaneBg（它在 ThemeDictionaries 里，代码索引器不保证能取到）。
    /// </summary>
    private static Brush InverseTextBrush
    {
        get
        {
            var color = (DefaultFgBrush as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.White;
            var luminance = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255;
            return new SolidColorBrush(luminance > 0.5
                ? Microsoft.UI.Colors.Black
                : Microsoft.UI.Colors.White);
        }
    }

    private static Brush BrushFor(int code, bool foreground)
    {
        if (ColorCode.IsDefaultColor(code)) return DefaultFgBrush;

        // 真彩色：直接构造（R 在高位——实测 0x0A141E 对应 rgb(10,20,30)）
        if (code >= ColorCode.TrueColorBase)
        {
            var r = (byte)((code >> 16) & 0xFF);
            var g = (byte)((code >> 8) & 0xFF);
            var b = (byte)(code & 0xFF);
            return new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, r, g, b));
        }

        // 0-255 调色板索引。前景黑色（0）在深色主题不可见 → 主题前景。
        var idx = code & 0xFF;
        if (foreground && idx == 0) return DefaultFgBrush;
        return Palette[idx];
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Render();
        var width = 0d;
        var height = 0d;
        foreach (var child in Children)
        {
            child.Measure(availableSize);
            width = Math.Max(width, child.DesiredSize.Width);
            height += child.DesiredSize.Height;
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var y = 0d;
        foreach (var child in Children)
        {
            child.Arrange(new Rect(0, y, finalSize.Width, child.DesiredSize.Height));
            y += child.DesiredSize.Height;
        }
        return new Size(finalSize.Width, y);
    }
}

/// <summary>XTerm.NET AttributeData.Extended 的样式标志位（实测 1.1.2 位映射）。</summary>
[Flags]
internal enum AttributeFlags
{
    Bold      = 0x01,
    Dim       = 0x02,
    Italic    = 0x04,
    Underline = 0x08,
    Blink     = 0x10,
    Inverse   = 0x20,
}

/// <summary>
/// XTerm.NET 的 Fg/Bg int 编码（实测）：
///   256（fg）/ 257（bg）= 默认色；0-255 = 256 色调色板索引；
///   >= 0x1000000 = 真彩色（0xRRGGBB）。
/// </summary>
internal static class ColorCode
{
    public const int DefaultFg = 256;
    public const int DefaultBg = 257;
    public const int TrueColorBase = 0x1000000;

    public static bool IsDefaultColor(int code) => code is DefaultFg or DefaultBg;
}
