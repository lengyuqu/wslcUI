using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

/// <summary>
/// 标签输入解析（<see cref="LabelParser"/>）。卷/网络创建用它把多行 KEY=VALUE
/// 变成 wslc 的重复 <c>-l</c> 参数 —— 校验放错会把半残参数直接发给 wslc，
/// 因此把合法/非法边界都钉住。
/// </summary>
public class LabelParserTests
{
    // ---- 空输入：合法的「无标签」状态 ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\r\n\r\n")]
    public void EmptyInputYieldsNoLabelsAndNoError(string? input)
    {
        var (labels, error) = LabelParser.Parse(input);
        Assert.Null(error);
        Assert.Empty(labels);
    }

    // ---- 正常解析 ----

    [Fact]
    public void ParsesSingleLine()
    {
        var (labels, error) = LabelParser.Parse("team=infra");
        Assert.Null(error);
        Assert.Equal(new[] { "team=infra" }, labels);
    }

    [Fact]
    public void ParsesMultipleLinesAndSkipsBlankLines()
    {
        var (labels, error) = LabelParser.Parse("a=1\r\n\r\nb=2\n\n\nenv=prod");
        Assert.Null(error);
        Assert.Equal(new[] { "a=1", "b=2", "env=prod" }, labels);
    }

    [Fact]
    public void TrimsWhitespaceAroundKeyAndValue()
    {
        var (labels, error) = LabelParser.Parse("  key = value  ");
        Assert.Null(error);
        Assert.Equal(new[] { "key=value" }, labels);
    }

    [Fact]
    public void ValueMayBeEmpty()
    {
        // docker 语义：-l key=（或裸 key）表示「只有键、值为空」。
        var (labels, error) = LabelParser.Parse("flag=");
        Assert.Null(error);
        Assert.Equal(new[] { "flag" }, labels);
    }

    [Fact]
    public void ValueMayContainEqualsSign()
    {
        // 只有第一个 = 是分隔符，值里允许再有 =（docker 同样如此）。
        var (labels, error) = LabelParser.Parse("url=http://x?a=b");
        Assert.Null(error);
        Assert.Equal(new[] { "url=http://x?a=b" }, labels);
    }

    // ---- 非法输入：整体拒绝并给中文原因 ----

    [Theory]
    [InlineData("novalue")]           // 没有 =
    [InlineData("=bare")]             // 空键
    [InlineData("k v=1")]             // 键含空格
    [InlineData("k\tv=1")]            // 键含制表符
    public void InvalidLinesAreRejectedWithReason(string input)
    {
        var (labels, error) = LabelParser.Parse(input);
        Assert.NotNull(error);
        Assert.Empty(labels); // 拒绝时不允许半途采用
    }

    [Fact]
    public void DuplicateKeysAreRejected()
    {
        var (labels, error) = LabelParser.Parse("a=1\na=2");
        Assert.NotNull(error);
        Assert.Contains("重复", error);
        Assert.Empty(labels);
    }
}
