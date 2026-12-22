using System.Diagnostics;
using System.Text;
using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class ContainerLogsTests
{
    private const string Id = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static ProcessStartInfo Cmd(string command)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("/d");
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add(command);
        return psi;
    }

    private static ContainerLogQuery Query(int tail = 10, string? since = null, string? until = null) =>
        new() { ContainerId = Id, TailLines = tail, Since = since, Until = until };

    private static void AssertProcessGone(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            Assert.True(process.HasExited, $"子进程 {pid} 应在操作结束前已退出并回收");
        }
        catch (ArgumentException)
        {
            // No process with this id: the child exited and was reaped.
        }
    }

    // ---------------- argument construction ----------------

    [Fact]
    public void BuildLogsArguments_UsesStructuredSupportedOptionsOnly()
    {
        Assert.Equal(new[] { "logs", "-n", "500", Id },
            WslcCli.BuildLogsArguments(new ContainerLogQuery { ContainerId = Id }, follow: false));
        Assert.Equal(new[] { "logs", "-n", "500", "-f", Id },
            WslcCli.BuildLogsArguments(new ContainerLogQuery { ContainerId = Id }, follow: true));
        Assert.Equal(new[] { "logs", "--since", "2024-01-15T10:30:00Z", "--until", "1700000000", "-n", "1000", "-f", Id },
            WslcCli.BuildLogsArguments(new ContainerLogQuery
            {
                ContainerId = "sha256:" + Id,
                TailLines = 1000,
                Since = " 2024-01-15T10:30:00Z ",
                Until = "1700000000",
            }, follow: true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(5001)]
    public void BuildLogsArguments_RejectsTailOutsideBounds(int tail)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WslcCli.BuildLogsArguments(Query(tail), follow: false));
    }

    [Theory]
    [InlineData("")]
    [InlineData("web")]
    [InlineData("123")]
    [InlineData("0123456789ag")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef00")]
    public void BuildLogsArguments_RejectsUntrustedTarget(string id)
    {
        Assert.Throws<ArgumentException>(() =>
            WslcCli.BuildLogsArguments(new ContainerLogQuery { ContainerId = id }, follow: false));
    }

    [Fact]
    public void BuildLogsArguments_RejectsControlCharactersInTimeRange()
    {
        Assert.Throws<ArgumentException>(() =>
            WslcCli.BuildLogsArguments(Query(since: "5m\n--follow"), follow: false));
        Assert.Throws<ArgumentException>(() =>
            WslcCli.BuildLogsArguments(Query(until: "5m\0"), follow: false));
    }

    // ---------------- incremental UTF-8 / line decoder ----------------

    private static List<DecodedLogLine> Decode(byte[] bytes, int chunkSize, int maxLineChars = 4096)
    {
        var decoder = new LogLineDecoder(maxLineChars);
        var result = new List<DecodedLogLine>();
        for (var i = 0; i < bytes.Length; i += chunkSize)
        {
            var count = Math.Min(chunkSize, bytes.Length - i);
            decoder.Feed(bytes.AsSpan(i, count), result.Add);
        }
        decoder.Complete(result.Add);
        return result;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(4096)]
    public void Decoder_HandlesUtf8AcrossChunksAndNewlineForms(int chunkSize)
    {
        const string input = "中文🙂\r\n第二行\n第三行\r第四行\n末尾无换行";
        var lines = Decode(Encoding.UTF8.GetBytes(input), chunkSize);
        Assert.Equal(new[] { "中文🙂", "第二行", "第三行", "第四行", "末尾无换行" },
            lines.Select(l => l.Text));
        Assert.All(lines, l => Assert.False(l.Truncated));
    }

    [Fact]
    public void Decoder_HandlesCrLfSplitAcrossChunksAndBlankLines()
    {
        var bytes = Encoding.UTF8.GetBytes("a\r\n\r\nb\n");
        var decoder = new LogLineDecoder(4096);
        var lines = new List<DecodedLogLine>();
        decoder.Feed(bytes.AsSpan(0, 2), lines.Add); // a\r
        decoder.Feed(bytes.AsSpan(2, 1), lines.Add); // \n
        decoder.Feed(bytes.AsSpan(3), lines.Add);
        decoder.Complete(lines.Add);
        Assert.Equal(new[] { "a", "", "b" }, lines.Select(l => l.Text));
    }

    [Fact]
    public void Decoder_EmitsIncompleteFinalLineAndTrailingCr()
    {
        var noNewline = Decode(Encoding.UTF8.GetBytes("alpha\r\nbeta"), 2);
        Assert.Equal(new[] { "alpha", "beta" }, noNewline.Select(l => l.Text));

        var trailingCr = Decode(Encoding.UTF8.GetBytes("alpha\r"), 1);
        Assert.Equal(new[] { "alpha" }, trailingCr.Select(l => l.Text));

        var empty = Decode(Array.Empty<byte>(), 4);
        Assert.Empty(empty);
    }

    [Fact]
    public void Decoder_TruncatesLongLineAndMarksIt()
    {
        var lines = Decode(Encoding.UTF8.GetBytes("abcdefghij\nok\nlast-long-tail"), 2, maxLineChars: 5);
        Assert.Equal(new[] { "abcde", "ok", "last-" }, lines.Select(l => l.Text));
        Assert.Equal(new[] { true, false, true }, lines.Select(l => l.Truncated));
    }

    [Fact]
    public void Decoder_FlushesIncompleteUtf8AsReplacementAtEnd()
    {
        var decoder = new LogLineDecoder(16);
        var lines = new List<DecodedLogLine>();
        decoder.Feed(new byte[] { 0xE4, 0xB8 }, lines.Add);
        Assert.Empty(lines);
        decoder.Complete(lines.Add);
        Assert.Single(lines);
        Assert.Contains('\uFFFD', lines[0].Text);
    }

    // ---------------- bounded buffer & queue ----------------

    [Fact]
    public void LogBuffer_EnforcesLineAndCharacterCapacityAndCountsDrops()
    {
        var byLines = new LogBuffer(3, 1000, 100);
        byLines.AddRange(new[] { "1", "2", "3", "4", "5" }.Select(s => new LogLine(s)));
        Assert.Equal(3, byLines.Count);
        Assert.Equal(new[] { "3", "4", "5" }, byLines.Snapshot().Select(l => l.Text));
        Assert.Equal(2, byLines.DroppedLines);
        Assert.Equal(2, byLines.DroppedChars);

        var byChars = new LogBuffer(10, 6, 100);
        byChars.Add(new LogLine("aaaa"));
        byChars.Add(new LogLine("bbbb"));
        Assert.Equal(new[] { "bbbb" }, byChars.Snapshot().Select(l => l.Text));
        Assert.Equal(1, byChars.DroppedLines);
        Assert.Equal(4, byChars.DroppedChars);
    }

    [Fact]
    public void LogBuffer_TruncatesOversizedSingleLineAndClearResetsCounters()
    {
        var buffer = new LogBuffer(10, 8, 5);
        buffer.Add(new LogLine("abcdefghij"));
        var line = Assert.Single(buffer.Snapshot());
        Assert.Equal("abcde", line.Text);
        Assert.True(line.Truncated);
        Assert.Equal(1, buffer.TruncatedLines);
        buffer.Add(new LogLine("xy", truncated: true));
        Assert.Equal(2, buffer.TruncatedLines);

        buffer.Clear();
        Assert.Equal(0, buffer.Count);
        Assert.Equal(0, buffer.DroppedLines);
        Assert.Equal(0, buffer.TruncatedLines);
        Assert.Empty(buffer.Snapshot());
    }

    [Fact]
    public void BoundedLogQueue_DropsOldestWhenLineOrCharCapacityReached()
    {
        var queue = new BoundedLogQueue(maxLines: 3, maxChars: 100);
        for (var i = 1; i <= 5; i++) queue.Enqueue(new LogLine(i.ToString()));
        Assert.Equal(3, queue.Count);
        Assert.Equal(2, queue.DroppedLines);
        Assert.Equal(2, queue.DroppedChars);
        Assert.Equal(new[] { "3", "4" }, queue.Drain(2, 100).Select(l => l.Text));
        Assert.Equal(new[] { "5" }, queue.Drain(10, 100).Select(l => l.Text));

        var chars = new BoundedLogQueue(maxLines: 10, maxChars: 5);
        chars.Enqueue(new LogLine("abcd"));
        chars.Enqueue(new LogLine("efgh"));
        Assert.Equal(1, chars.DroppedLines);
        Assert.Equal(4, chars.DroppedChars);
        Assert.Equal(new[] { "efgh" }, chars.Drain(10, 100).Select(l => l.Text));
    }

    [Fact]
    public void BoundedLogQueue_DrainRespectsBatchLimitsAndAlwaysMakesProgress()
    {
        var queue = new BoundedLogQueue(maxLines: 100, maxChars: 100);
        queue.Enqueue(new LogLine("aaaa"));
        queue.Enqueue(new LogLine("bbbb"));
        queue.Enqueue(new LogLine("cccc"));
        var first = queue.Drain(maxLines: 10, maxChars: 5);
        Assert.Equal(new[] { "aaaa" }, first.Select(l => l.Text));
        var second = queue.Drain(maxLines: 1, maxChars: 1); // oversized line still progresses
        Assert.Equal(new[] { "bbbb" }, second.Select(l => l.Text));
        Assert.Equal(new[] { "cccc" }, queue.Drain(10, 100).Select(l => l.Text));
    }

    // ---------------- real child process (cmd.exe) history/follow seams ----------------

    [Fact]
    public async Task HistoryProcess_ReadsLinesFinalPartialAndEmptyOutput()
    {
        var query = Query(10);
        var result = await WslcCli.ReadLogProcessAsync(
            Cmd("echo alpha& <nul set /p =tail& exit /b 0"), query, CancellationToken.None);
        Assert.Equal(new[] { "alpha", "tail" }, result.Lines.Select(l => l.Text));
        Assert.Equal("", result.Diagnostics);

        var empty = await WslcCli.ReadLogProcessAsync(Cmd("exit /b 0"), query, CancellationToken.None);
        Assert.Empty(empty.Lines);
        Assert.Equal("", empty.Diagnostics);
    }

    [Fact]
    public async Task HistoryProcess_NonZeroExitIncludesCodeAndStderr()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WslcCli.ReadLogProcessAsync(Cmd("echo partial& echo boom 1>&2& exit /b 7"),
                Query(10), CancellationToken.None));
        Assert.Contains("exit 7", ex.Message);
        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    public async Task HistoryProcess_CancellationKillsAndReapsChild()
    {
        var observedPid = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var operation = WslcCli.ReadLogProcessAsync(
            Cmd("echo start& pause >nul"), Query(10), cts.Token,
            terminate: p => { observedPid = p.Id; p.Kill(entireProcessTree: true); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(Timeout));
        Assert.NotEqual(0, observedPid);
        AssertProcessGone(observedPid);
    }

    [Fact]
    public async Task HistoryProcess_PreCanceledTokenNeverStarts()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WslcCli.ReadLogProcessAsync(Cmd("exit /b 0"), Query(10), cts.Token));
    }

    private static async Task<(List<LogLine> Lines, List<string> Diagnostics, int? ExitCode)> CollectFollowAsync(
        ProcessStartInfo psi, CancellationToken ct = default, int maxLineChars = 4096,
        Action<Process>? terminate = null)
    {
        var lines = new List<LogLine>();
        var diagnostics = new List<string>();
        int? exit = null;
        await foreach (var ev in WslcCli.FollowLogProcessAsync(psi, maxLineChars, ct, terminate))
        {
            switch (ev.Kind)
            {
                case ContainerLogStreamEventKind.Line:
                    if (ev.Line is not null) lines.Add(ev.Line);
                    break;
                case ContainerLogStreamEventKind.Diagnostic:
                    diagnostics.Add(ev.Text ?? "");
                    break;
                case ContainerLogStreamEventKind.Completed:
                    exit = ev.ExitCode;
                    break;
            }
        }
        return (lines, diagnostics, exit);
    }

    [Fact]
    public async Task FollowProcess_StreamsLinesThenNormalExit()
    {
        var (lines, diagnostics, exit) = await CollectFollowAsync(
            Cmd("echo first& echo second& exit /b 0"), CancellationToken.None).WaitAsync(Timeout);
        Assert.Equal(new[] { "first", "second" }, lines.Select(l => l.Text));
        Assert.Empty(diagnostics);
        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task FollowProcess_ReadsStdoutAndStderrConcurrentlyWithoutBlocking()
    {
        var command = "for /L %i in (1,1,700) do @echo err-line-%i 1>&2 & echo out-marker";
        var (lines, diagnostics, exit) = await CollectFollowAsync(Cmd(command), CancellationToken.None)
            .WaitAsync(Timeout);
        Assert.Contains(lines, l => l.Text == "out-marker");
        Assert.NotEmpty(diagnostics);
        Assert.Contains("err-line-1", string.Join("\n", diagnostics));
        Assert.Contains("err-line-700", string.Join("\n", diagnostics));
        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task FollowProcess_AbnormalExitReportsExitCodeAndDiagnostics()
    {
        var (lines, diagnostics, exit) = await CollectFollowAsync(
            Cmd("echo partial& echo boom 1>&2& exit /b 9"), CancellationToken.None).WaitAsync(Timeout);
        Assert.Equal(new[] { "partial" }, lines.Select(l => l.Text));
        Assert.Contains("boom", string.Join("\n", diagnostics));
        Assert.Equal(9, exit);
    }

    [Fact]
    public async Task FollowProcess_CancellationKillsAndReapsProcessBeforeEnding()
    {
        using var cts = new CancellationTokenSource();
        var observedPid = 0;
        var lines = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = Task.Run(async () =>
        {
            try
            {
                await foreach (var ev in WslcCli.FollowLogProcessAsync(
                    Cmd("echo started& pause >nul"), 4096, cts.Token,
                    terminate: p => { observedPid = p.Id; p.Kill(entireProcessTree: true); }))
                {
                    if (ev.Kind == ContainerLogStreamEventKind.Line && ev.Line is not null)
                    {
                        lines.Add(ev.Line.Text);
                        started.TrySetResult();
                    }
                }
            }
            catch (OperationCanceledException) { }
        });
        await started.Task.WaitAsync(Timeout);
        cts.Cancel();
        await operation.WaitAsync(Timeout);
        Assert.Equal(new[] { "started" }, lines);
        Assert.NotEqual(0, observedPid);
        AssertProcessGone(observedPid);
    }

    [Fact]
    public async Task FollowProcess_PreCanceledTokenDoesNotStartProcess()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CollectFollowAsync(Cmd("echo should-not-run"), cts.Token).WaitAsync(Timeout));
    }
}
