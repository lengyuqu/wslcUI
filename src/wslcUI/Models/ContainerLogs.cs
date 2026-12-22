using System;
using System.Collections.Generic;

namespace wslcUI.Models;

/// <summary>
/// 容器日志缓冲与 UI 投递的统一边界（v1.8.0）。
/// 同时限制行数、总字符数与单行长度，避免长行、高速日志或无换行输出拖垮 UI。
/// </summary>
public static class ContainerLogLimits
{
    public const int DefaultTailLines = 500;
    public const int MinTailLines = 1;
    public const int MaxTailLines = 5000;

    /// <summary>单条日志最多保留的字符数；超出部分丢弃并标记截断。</summary>
    public const int MaxLineChars = 4096;

    /// <summary>当前显示缓冲区的容量上限（行数 + 总字符数）。</summary>
    public const int MaxBufferLines = 5000;
    public const int MaxBufferChars = 1_000_000;

    /// <summary>后台读取到 UI 投递之间的有界队列；满时丢弃最旧内容并累计提示。</summary>
    public const int MaxQueueLines = 2000;
    public const int MaxQueueChars = 500_000;

    /// <summary>stderr 诊断文本只保留末尾有限长度，用于异常退出原因，不写入应用日志。</summary>
    public const int MaxDiagnosticsChars = 16_384;

    /// <summary>UI 批量刷新策略：每 100ms 最多应用 250 行 / 128K 字符。</summary>
    public const int FlushBatchLines = 250;
    public const int FlushBatchChars = 131_072;
    public const int FlushIntervalMilliseconds = 100;

    public static int ClampTailLines(int value) =>
        Math.Clamp(value, MinTailLines, MaxTailLines);
}

/// <summary>
/// 单次日志读取请求。目标必须是调用方捕获并复验的可信容器 ID（完整 ID 优先）。
/// <see cref="Since"/> / <see cref="Until"/> 仅在真实 CLI 帮助明确支持后透传；
/// UI 当前只暴露最近行数，不假设 Docker 的其他参数语义。
/// </summary>
public sealed record ContainerLogQuery
{
    public string ContainerId { get; init; } = "";
    public int TailLines { get; init; } = ContainerLogLimits.DefaultTailLines;
    public string? Since { get; init; }
    public string? Until { get; init; }
}

/// <summary>一条已解码的日志。没有来源标记：wslc logs 不提供可靠的逐行 stdout/stderr 归属。</summary>
public sealed class LogLine
{
    public LogLine(string text, bool truncated = false)
    {
        Text = text ?? "";
        Truncated = truncated;
    }

    public string Text { get; }
    public bool Truncated { get; }
    public string DisplayText => Truncated ? Text + " …[已截断]" : Text;
}

/// <summary>一次性历史日志读取结果。Diagnostics 是命令 stderr 诊断，不是容器日志行。</summary>
public sealed record ContainerLogReadResult(
    IReadOnlyList<LogLine> Lines,
    string Diagnostics,
    long DroppedLines,
    long DroppedChars,
    long TruncatedLines);

public enum ContainerLogStreamEventKind
{
    Line,
    Diagnostic,
    Completed,
}

/// <summary>
/// 跟踪流事件：Line 为日志行；Diagnostic 为 CLI 的 stderr 诊断（不冒充容器日志来源）；
/// Completed 表示子进程已退出并给出退出码（非零由调用方呈现为异常退出）。
/// </summary>
public sealed record ContainerLogStreamEvent
{
    private ContainerLogStreamEvent() { }

    public ContainerLogStreamEventKind Kind { get; private init; }
    public LogLine? Line { get; private init; }
    public string? Text { get; private init; }
    public int? ExitCode { get; private init; }

    public static ContainerLogStreamEvent FromLine(LogLine line) =>
        new() { Kind = ContainerLogStreamEventKind.Line, Line = line };

    public static ContainerLogStreamEvent FromDiagnostic(string text) =>
        new() { Kind = ContainerLogStreamEventKind.Diagnostic, Text = text ?? "" };

    public static ContainerLogStreamEvent FromExit(int exitCode) =>
        new() { Kind = ContainerLogStreamEventKind.Completed, ExitCode = exitCode };
}
