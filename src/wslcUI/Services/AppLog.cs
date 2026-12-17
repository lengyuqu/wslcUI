using System.Text;

namespace wslcUI.Services;

public sealed record AppLogFileInfo(string Name, string Path, long Bytes, DateTime LastWriteTime);

/// <summary>
/// 轻量系统日志（设计移植自姊妹项目 wslstack 的 <c>AppLog</c>）：
/// 写入 <c>%LOCALAPPDATA%\wslcUI\logs\wslcUI-YYYYMMDD.log</c>。
///
/// <list type="bullet">
/// <item>单文件超过 5MB 自动分卷（wslcUI-YYYYMMDD-1.log、-2.log…）；</item>
/// <item>保留 14 天且最多 30 个文件（仅清理本前缀 *.log）；</item>
/// <item>可通过环境变量 <c>WSLCUI_LOG_DIR</c> 覆盖目录（测试用），或 <see cref="Initialize"/> 传目录；</item>
/// <item>所有异常在内部吞掉，日志失败绝不影响主流程。</item>
/// </list>
///
/// <para>
/// 用途：排查「应用在我机器上起不来 / wslc 报错」类用户反馈 —— GUI 里一闪而过的
/// InfoBar 错误在文件里留痕。记录范围刻意收窄：启动/关闭、未处理异常、CLI 失败，
/// 不记普通操作（避免把日志变成行为审计）。
/// </para>
/// </summary>
public static class AppLog
{
    public const long MaxFileBytes = 5 * 1024 * 1024;
    public const int RetentionDays = 14;
    public const int MaxFiles = 30;
    private const string FilePrefix = "wslcUI-";

    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static string? _directoryOverride;
    private static string _component = "wslcUI";
    private static StreamWriter? _writer;
    private static string? _writerPath;
    private static DateOnly _writerDate;

    public static string LogDirectory
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("WSLCUI_LOG_DIR");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
            lock (Gate)
            {
                if (!string.IsNullOrWhiteSpace(_directoryOverride)) return _directoryOverride!;
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wslcUI", "logs");
        }
    }

    public static string CurrentLogFilePath
    {
        get
        {
            lock (Gate)
            {
                return _writerPath ?? Path.Combine(LogDirectory, $"{FilePrefix}{DateTime.Now:yyyyMMdd}.log");
            }
        }
    }

    /// <summary>
    /// 最近一次被吞掉的内部错误（诊断用；正常恒为 null）。
    /// 日志「永不抛异常」意味着失败静默 —— 这里留一个可观测口，
    /// 测试与排障能知道写入到底有没有真的落盘。
    /// </summary>
    public static string? LastError { get; private set; }

    /// <summary>初始化组件名/目录并清理过期日志；不抛异常。测试用 <paramref name="directory"/> 隔离到临时目录。</summary>
    public static void Initialize(string component, string? directory = null)
    {
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(component)) _component = component.Trim();
            if (!string.IsNullOrWhiteSpace(directory)) _directoryOverride = directory.Trim();
            CloseWriterLocked();
            try
            {
                Directory.CreateDirectory(LogDirectory);
                PruneLocked(DateTime.Now);
            }
            catch
            {
                // 日志目录不可用不影响主流程
            }
        }
    }

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);

    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    public static void Write(string level, string message, Exception? ex = null)
    {
        LastError = null;
        try
        {
            var now = DateTime.Now;
            var date = DateOnly.FromDateTime(now);
            var dateStamp = now.ToString("yyyyMMdd");
            var line = FormatLine(now, level, message, ex);

            lock (Gate)
            {
                var dir = LogDirectory;
                Directory.CreateDirectory(dir);

                if (_writer is null || _writerDate != date || _writerPath is null || !File.Exists(_writerPath))
                {
                    OpenWriterLocked(dir, dateStamp, date, now, forceNewSegment: false);
                }
                else if (_writer.BaseStream.Length >= MaxFileBytes)
                {
                    OpenWriterLocked(dir, dateStamp, date, now, forceNewSegment: true);
                }

                _writer?.WriteLine(line);
                // AutoFlush 只把 StreamWriter 的缓冲交给 FileStream；FileStream 还有
                // 自己的 4096 内部缓冲，不主动 Flush 的话，其他句柄（诊断读取 /
                // 用户直接打开文件）短时间内读到的是空文件。每行强制落到 OS。
                _writer?.BaseStream.Flush();
            }
        }
        catch (Exception writeFailure)
        {
            // 日志写入永不抛出；留观测口便于诊断（正常应为 null）。
            LastError = $"{writeFailure.GetType().Name}: {writeFailure.Message}";
        }
    }

    private static string FormatLine(DateTime now, string level, string message, Exception? ex)
    {
        // 多行消息压成一行：日志分析按行读，换行会破坏行结构。
        var text = (message ?? string.Empty).Replace("\r\n", " | ").Replace('\r', ' ').Replace('\n', ' ');
        var line = $"{now:yyyy-MM-dd HH:mm:ss.fff} [{level,-5}] [{_component}] {text}";
        if (ex is not null)
        {
            line += Environment.NewLine + "    " + ex.ToString().Replace("\r\n", "\n").Replace("\n", Environment.NewLine + "    ");
        }
        return line;
    }

    private static void OpenWriterLocked(string dir, string dateStamp, DateOnly date, DateTime now, bool forceNewSegment)
    {
        CloseWriterLocked();
        try
        {
            PruneLocked(now);
            var path = NextWritablePath(dir, dateStamp, forceNewSegment);
            // 重试 + 退避：FileMode.Append 会**先创建文件**，而新出现的文件会被
            // 杀软（Defender 实时扫描）/ 备份服务瞬间抢占独占，随后的追加打开会碰
            // sharing violation。锁通常在几百毫秒内释放 —— 5 次退避重试基本必过；
            // 全部耗尽才放弃（外层 catch 记 LastError 后静默，绝不抛出）。
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    _writer = new StreamWriter(stream, Utf8NoBom) { AutoFlush = true };
                    _writerPath = path;
                    _writerDate = date;
                    return;
                }
                catch (System.IO.IOException) when (attempt < 4)
                {
                    Thread.Sleep(50 * (attempt + 1));
                }
            }
        }
        catch (Exception openFailure)
        {
            LastError = $"OpenWriter {openFailure.GetType().Name}: {openFailure.Message}";
            CloseWriterLocked();
        }
    }

    private static string NextWritablePath(string dir, string dateStamp, bool forceNewSegment)
    {
        var basePath = Path.Combine(dir, $"{FilePrefix}{dateStamp}.log");
        if (!forceNewSegment && IsWritable(basePath)) return basePath;

        for (var i = 1; i < 10000; i++)
        {
            var path = Path.Combine(dir, $"{FilePrefix}{dateStamp}-{i}.log");
            if (IsWritable(path)) return path;
        }
        return Path.Combine(dir, $"{FilePrefix}{dateStamp}-{DateTime.Now.Ticks}.log");
    }

    private static bool IsWritable(string path)
    {
        try
        {
            return !File.Exists(path) || new FileInfo(path).Length < MaxFileBytes;
        }
        catch
        {
            return false;
        }
    }

    private static void CloseWriterLocked()
    {
        try { _writer?.Dispose(); } catch { /* ignore */ }
        _writer = null;
        _writerPath = null;
    }

    private static void PruneLocked(DateTime now)
    {
        try
        {
            var dir = LogDirectory;
            if (!Directory.Exists(dir)) return;
            var cutoff = now.AddDays(-RetentionDays);
            var files = new DirectoryInfo(dir).GetFiles($"{FilePrefix}*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc).ToList();

            foreach (var file in files)
            {
                if (file.LastWriteTime < cutoff)
                {
                    try { file.Delete(); } catch { /* ignore */ }
                }
            }

            var kept = files.Where(f => f.Exists).OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            foreach (var file in kept.Skip(MaxFiles))
            {
                try { file.Delete(); } catch { /* ignore */ }
            }
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>
    /// 列出日志文件（新的在前）。失败返回空列表。
    ///
    /// <para>
    /// ⚠️ Bytes 取**打开句柄的长度**而不是 <c>FileInfo.Length</c>：writer 句柄仍打开时
    /// NTFS 目录索引的尺寸更新可能滞后数秒（实测会让刚写入的文件显示 0 字节）。
    /// 日志目录上限 30 个文件，逐个开句柄的开销可忽略。
    /// </para>
    /// </summary>
    public static IReadOnlyList<AppLogFileInfo> GetLogFiles()
    {
        try
        {
            var dir = LogDirectory;
            if (!Directory.Exists(dir)) return Array.Empty<AppLogFileInfo>();
            return new DirectoryInfo(dir).GetFiles($"{FilePrefix}*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Select(f =>
                {
                    long bytes = f.Length;
                    try
                    {
                        using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        bytes = s.Length;
                    }
                    catch
                    {
                        // 句柄打不开（被独占 / 已删除）时退回目录元数据
                    }
                    return new AppLogFileInfo(f.Name, f.FullName, bytes, f.LastWriteTime);
                })
                .ToArray();
        }
        catch (Exception ex)
        {
            LastError = $"GetLogFiles {ex.GetType().Name}: {ex.Message}";
            return Array.Empty<AppLogFileInfo>();
        }
    }

    /// <summary>共享读取单个日志文件的尾部（最多 maxBytes 字节，截断时丢首条不完整行）；失败返回空串。</summary>
    public static string ReadFileTail(string path, int maxBytes = 256 * 1024)
    {
        try
        {
            if (maxBytes <= 0 || !File.Exists(path)) return string.Empty;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var total = stream.Length;
            var take = (int)Math.Min(total, maxBytes);
            stream.Seek(-take, SeekOrigin.End);
            var buffer = new byte[take];
            var read = 0;
            while (read < take)
            {
                var n = stream.Read(buffer, read, take - read);
                if (n <= 0) break;
                read += n;
            }
            var text = Encoding.UTF8.GetString(buffer, 0, read);
            if (take < total)
            {
                var firstNl = text.IndexOf('\n');
                text = firstNl >= 0 ? text[(firstNl + 1)..] : string.Empty;
            }
            return text.TrimEnd('\r', '\n');
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>读取最近日志尾部（跨文件，按时间从旧到新），最多 maxLines 行 / maxBytes 字节；失败返回空串。</summary>
    public static string ReadTail(int maxLines = 200, int maxBytes = 512 * 1024)
    {
        try
        {
            if (maxLines <= 0 || maxBytes <= 0) return string.Empty;
            var files = GetLogFiles(); // 新的在前
            var chunks = new List<string>();
            var totalBytes = 0;
            foreach (var file in files)
            {
                if (totalBytes >= maxBytes) break;
                using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // ⚠️ 尺寸必须取**打开句柄的 stream.Length**，不能用枚举时的 file.Bytes：
                // writer 句柄仍打开时，NTFS 目录索引（FindFirstFile 一族）的文件大小
                // 更新可能滞后数秒 —— 枚举值 0 会让 take=0 静默漏读整个文件。
                var total = stream.Length;
                var remaining = maxBytes - totalBytes;
                var take = (int)Math.Min(total, remaining);
                if (take <= 0) continue;
                var buffer = new byte[take];
                stream.Seek(-take, SeekOrigin.End);
                var read = 0;
                while (read < take)
                {
                    var n = stream.Read(buffer, read, take - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read == 0) continue;
                var text = Encoding.UTF8.GetString(buffer, 0, read);
                // 若截断了文件开头，丢掉可能不完整的第一行
                if (take < total)
                {
                    var firstNl = text.IndexOf('\n');
                    text = firstNl >= 0 ? text[(firstNl + 1)..] : string.Empty;
                }
                if (text.Length > 0) chunks.Add(text);
                totalBytes += read;
            }

            if (chunks.Count == 0) return string.Empty;
            chunks.Reverse(); // 旧 → 新
            var combined = string.Join(Environment.NewLine, chunks.Select(c => c.TrimEnd('\r', '\n', ' ')));
            var lines = combined.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (lines.Length > maxLines) lines = lines[^maxLines..];
            return string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex)
        {
            LastError = $"ReadTail {ex.GetType().Name}: {ex.Message}";
            return string.Empty;
        }
    }
}
