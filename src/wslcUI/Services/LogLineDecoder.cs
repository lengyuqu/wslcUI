using System;
using System.Collections.Generic;
using System.Text;

namespace wslcUI.Services;

internal readonly record struct DecodedLogLine(string Text, bool Truncated);

/// <summary>
/// 有状态 UTF-8 字节 → 日志行解码器。
/// 处理跨块多字节字符、CRLF / LF / 单独 CR、不完整末行与超长行截断；
/// 单行超过 <c>maxLineChars</c> 后只保留前缀并标记截断，直到行结束才产出一行。
/// </summary>
internal sealed class LogLineDecoder
{
    private readonly Decoder _utf8 = Encoding.UTF8.GetDecoder();
    private readonly int _maxLineChars;
    private readonly StringBuilder _line;
    private char[] _chars = Array.Empty<char>();
    private bool _truncated;
    private bool _pendingCr;
    private bool _completed;
    private bool _skipBom = true;

    public LogLineDecoder(int maxLineChars)
    {
        if (maxLineChars < 1) throw new ArgumentOutOfRangeException(nameof(maxLineChars));
        _maxLineChars = maxLineChars;
        _line = new StringBuilder(Math.Min(maxLineChars, 256));
    }

    public void Feed(ReadOnlySpan<byte> bytes, Action<DecodedLogLine> emit)
    {
        ArgumentNullException.ThrowIfNull(emit);
        if (_completed || bytes.Length == 0) return;

        var capacity = bytes.Length + 8;
        if (_chars.Length < capacity) _chars = new char[capacity];
        _utf8.Convert(bytes, _chars.AsSpan(0, capacity), flush: false,
            out _, out var charsUsed, out _);
        ProcessChars(_chars.AsSpan(0, charsUsed), emit);
    }

    public void Complete(Action<DecodedLogLine> emit)
    {
        ArgumentNullException.ThrowIfNull(emit);
        if (_completed) return;
        _completed = true;

        // 刷新残留的半个 UTF-8 序列（会以替换字符呈现），再结算末尾不完整行。
        if (_chars.Length < 8) _chars = new char[8];
        _utf8.Convert(ReadOnlySpan<byte>.Empty, _chars.AsSpan(0, 8), flush: true,
            out _, out var charsUsed, out _);
        ProcessChars(_chars.AsSpan(0, charsUsed), emit);

        if (_pendingCr)
        {
            _pendingCr = false;
            Emit(emit);
        }
        if (_line.Length > 0 || _truncated)
            Emit(emit);
    }

    private void ProcessChars(ReadOnlySpan<char> chars, Action<DecodedLogLine> emit)
    {
        foreach (var c in chars)
        {
            if (_skipBom)
            {
                _skipBom = false;
                if (c == '\uFEFF') continue;
            }

            if (_pendingCr)
            {
                _pendingCr = false;
                Emit(emit);
                if (c == '\n') continue;
            }

            if (c == '\r')
            {
                _pendingCr = true;
                continue;
            }
            if (c == '\n')
            {
                Emit(emit);
                continue;
            }

            if (_line.Length < _maxLineChars) _line.Append(c);
            else _truncated = true;
        }
    }

    private void Emit(Action<DecodedLogLine> emit)
    {
        emit(new DecodedLogLine(_line.ToString(), _truncated));
        _line.Clear();
        _truncated = false;
    }
}
