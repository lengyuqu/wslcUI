using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

/// <summary>
/// 系统日志（<see cref="AppLog"/>，设计移植自 wslstack）。日志是排障的最后手段，
/// 三个性质必须钉死：**写入永不抛异常**（日志失败不能影响主流程）、
/// **多行消息压成一行**（按行读的分析工具不能被破坏）、
/// **保留策略真的会删**（14 天 / 30 文件，只清本前缀）。
///
/// <para>
/// 所有测试通过 <c>Initialize</c> 的目录参数隔离到临时目录；整个测试程序集通过
/// <c>xunit.runner.json</c> 关闭并行 —— AppLog 是静态类，并行会让 A 用例的读撞上
/// B 用例刚换的目录。</para>
/// </summary>
public class AppLogTests : IDisposable
{
    private readonly string _dir;

    public AppLogTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"wslcui-logtest-{Guid.NewGuid():N}");
        AppLog.Initialize("test", _dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void WritesAndReadsBack()
    {
        AppLog.Info("hello log");
        var tail = AppLog.ReadTail();
        Assert.Null(AppLog.LastError); // 静默失败会在这里现形
        Assert.Contains("hello log", tail);
        Assert.Contains("[INFO ]", tail);
        Assert.Contains("[test]", tail);
    }

    [Fact]
    public void ErrorLevelAndExceptionAreRecorded()
    {
        try
        {
            throw new InvalidOperationException("boom");
        }
        catch (Exception ex)
        {
            AppLog.Error("operation failed", ex);
        }

        var tail = AppLog.ReadTail();
        Assert.Null(AppLog.LastError);
        Assert.Contains("[ERROR]", tail);
        Assert.Contains("operation failed", tail);
        Assert.Contains("boom", tail);
        Assert.Contains("InvalidOperationException", tail);
    }

    [Fact]
    public void MultilineMessageIsFlattenedToSingleLine()
    {
        // FormatLine 的压缩语义：\r\n → " | "，孤立的 \r / \n → 空格。
        // 因此 "line1\r\nline2\nline3" 变成 "line1 | line2 line3"（第二个分隔是空格）。
        AppLog.Info("line1\r\nline2\nline3");
        var tail = AppLog.ReadTail();
        Assert.Null(AppLog.LastError);
        Assert.Contains("line1 | line2 line3", tail);
        // 压缩后不应出现裸换行把消息拆开
        Assert.DoesNotContain("line1\r", tail);
        Assert.DoesNotContain("line1\n", tail);
    }

    [Fact]
    public void GetLogFilesListsNewestFirst()
    {
        AppLog.Info("one");
        var files = AppLog.GetLogFiles();
        Assert.Null(AppLog.LastError);
        Assert.NotEmpty(files);
        Assert.StartsWith("wslcUI-", files[0].Name);
        Assert.EndsWith(".log", files[0].Name);
        Assert.True(files[0].Bytes > 0);
    }

    [Fact]
    public void RetentionDeletesOldFiles()
    {
        // 造一个「15 天前」的旧文件：日期在本前缀内才会被清，LastWriteTime 过 cutoff。
        var oldPath = Path.Combine(_dir, "wslcUI-19990101.log");
        File.WriteAllText(oldPath, "old");
        File.SetLastWriteTime(oldPath, DateTime.Now.AddDays(-(AppLog.RetentionDays + 1)));

        // 下一次 Initialize 触发清理
        AppLog.Initialize("test", _dir);

        Assert.False(File.Exists(oldPath));
    }

    [Fact]
    public void RetentionKeepsRecentFiles()
    {
        AppLog.Info("recent");
        AppLog.Initialize("test", _dir); // 重新触发清理，新文件必须幸存
        var files = AppLog.GetLogFiles();
        Assert.Contains(files, f => f.Bytes > 0);
    }

    [Fact]
    public void RetentionOnlyTouchesOwnPrefix()
    {
        // 别人的文件（不同前缀）就算再旧也不许动 —— 只清 wslcUI-*.log。
        var foreign = Path.Combine(_dir, "other-app-19990101.log");
        File.WriteAllText(foreign, "foreign");
        File.SetLastWriteTime(foreign, DateTime.Now.AddDays(-365));

        AppLog.Initialize("test", _dir);

        Assert.True(File.Exists(foreign));
    }

    [Fact]
    public void WriteNeverThrowsOnUnusableDirectory()
    {
        // 目录参数指向一个「文件」—— CreateDirectory 必然失败，Write 也要静默吞掉。
        var blocked = Path.Combine(_dir, "blocked-not-a-dir");
        File.WriteAllText(blocked, "i am a file");
        AppLog.Initialize("test", blocked);

        // 不抛异常即为通过
        AppLog.Info("should be swallowed");
        AppLog.Error("also swallowed");
    }

    [Fact]
    public void ReadTailRespectsLineLimit()
    {
        for (var i = 0; i < 50; i++) AppLog.Info($"msg-{i:D2}");
        var tail = AppLog.ReadTail(maxLines: 10);
        Assert.Null(AppLog.LastError);
        var lines = tail.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(10, lines.Length);
        Assert.EndsWith("msg-49", lines[^1].TrimEnd());
    }
}
