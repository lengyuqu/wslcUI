using System;
using System.Collections.Generic;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// 有界日志缓冲：同时限制行数、总字符数与单行长度；超限时淘汰最旧日志并累计计数。
/// 非线程安全：由 UI 线程（或测试线程）独占访问。
/// </summary>
internal sealed class LogBuffer
{
    private readonly Queue<LogLine> _lines = new();
    private int _chars;

    public LogBuffer(int maxLines, int maxChars, int maxLineChars)
    {
        if (maxLines < 1) throw new ArgumentOutOfRangeException(nameof(maxLines));
        if (maxChars < 1) throw new ArgumentOutOfRangeException(nameof(maxChars));
        if (maxLineChars < 1) throw new ArgumentOutOfRangeException(nameof(maxLineChars));
        MaxLines = maxLines;
        MaxChars = maxChars;
        MaxLineChars = maxLineChars;
    }

    public int MaxLines { get; }
    public int MaxChars { get; }
    public int MaxLineChars { get; }
    public int Count => _lines.Count;
    public int Chars => _chars;
    public long DroppedLines { get; private set; }
    public long DroppedChars { get; private set; }
    public long TruncatedLines { get; private set; }

    public IReadOnlyList<LogLine> Snapshot() => _lines.ToArray();

    public IReadOnlyList<LogLine> AddRange(IEnumerable<LogLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var evicted = new List<LogLine>();
        foreach (var line in lines)
            AddInternal(line, evicted);
        return evicted;
    }

    /// <summary>批量添加并返回实际入库条目（可能已截断）与淘汰条目，供增量 UI 视图同步。</summary>
    public IReadOnlyList<LogLine> AddRange(IEnumerable<LogLine> lines,
        out List<LogLine> added, out List<LogLine> evicted)
    {
        ArgumentNullException.ThrowIfNull(lines);
        added = new List<LogLine>();
        evicted = new List<LogLine>();
        foreach (var line in lines)
            added.Add(AddInternal(line, evicted));
        return evicted;
    }

    public IReadOnlyList<LogLine> Add(LogLine line)
    {
        var evicted = new List<LogLine>();
        AddInternal(line, evicted);
        return evicted;
    }

    private LogLine AddInternal(LogLine line, List<LogLine> evicted)
    {
        var text = line.Text ?? "";
        var truncated = line.Truncated;
        if (text.Length > MaxLineChars)
        {
            text = text[..MaxLineChars];
            truncated = true;
        }
        if (text.Length > MaxChars)
        {
            text = text[..MaxChars];
            truncated = true;
        }

        while (_lines.Count > 0 &&
               (_lines.Count >= MaxLines || _chars + text.Length > MaxChars))
        {
            var old = _lines.Dequeue();
            _chars -= old.Text.Length;
            DroppedLines++;
            DroppedChars += old.Text.Length;
            evicted.Add(old);
        }

        var entry = truncated == line.Truncated ? line : new LogLine(text, true);
        _lines.Enqueue(entry);
        _chars += text.Length;
        if (truncated) TruncatedLines++;
        return entry;
    }

    public void Clear()
    {
        _lines.Clear();
        _chars = 0;
        DroppedLines = 0;
        DroppedChars = 0;
        TruncatedLines = 0;
    }
}

/// <summary>
/// 后台读取线程 → UI 批量刷新之间的有界队列。满时丢弃最旧日志并累计丢弃计数，
/// 不阻塞子进程读取；UI 每次最多取走指定行数/字符数，避免一次刷新过大。
/// </summary>
internal sealed class BoundedLogQueue
{
    private readonly object _gate = new();
    private readonly Queue<LogLine> _lines = new();
    private int _chars;

    public BoundedLogQueue(int maxLines = ContainerLogLimits.MaxQueueLines,
        int maxChars = ContainerLogLimits.MaxQueueChars)
    {
        if (maxLines < 1) throw new ArgumentOutOfRangeException(nameof(maxLines));
        if (maxChars < 1) throw new ArgumentOutOfRangeException(nameof(maxChars));
        MaxLines = maxLines;
        MaxChars = maxChars;
    }

    public int MaxLines { get; }
    public int MaxChars { get; }

    public int Count
    {
        get { lock (_gate) return _lines.Count; }
    }

    public int Chars
    {
        get { lock (_gate) return _chars; }
    }

    public long DroppedLines { get; private set; }
    public long DroppedChars { get; private set; }

    public void Enqueue(LogLine line)
    {
        var text = line.Text ?? "";
        var truncated = line.Truncated;
        if (text.Length > MaxChars)
        {
            text = text[..MaxChars];
            truncated = true;
        }
        var entry = truncated == line.Truncated ? line : new LogLine(text, true);

        lock (_gate)
        {
            while (_lines.Count > 0 &&
                   (_lines.Count >= MaxLines || _chars + text.Length > MaxChars))
            {
                var old = _lines.Dequeue();
                _chars -= old.Text.Length;
                DroppedLines++;
                DroppedChars += old.Text.Length;
            }
            _lines.Enqueue(entry);
            _chars += text.Length;
        }
    }

    public List<LogLine> Drain(int maxLines, int maxChars)
    {
        if (maxLines < 1) throw new ArgumentOutOfRangeException(nameof(maxLines));
        if (maxChars < 1) throw new ArgumentOutOfRangeException(nameof(maxChars));
        var result = new List<LogLine>();
        var taken = 0;
        lock (_gate)
        {
            while (_lines.Count > 0 && result.Count < maxLines)
            {
                var next = _lines.Peek();
                if (result.Count > 0 && taken + next.Text.Length > maxChars) break;
                _lines.Dequeue();
                _chars -= next.Text.Length;
                result.Add(next);
                taken += next.Text.Length;
            }
        }
        return result;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _lines.Clear();
            _chars = 0;
            DroppedLines = 0;
            DroppedChars = 0;
        }
    }
}
