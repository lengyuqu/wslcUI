using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class ImageIdentityTests
{
    private const string FullA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string FullB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string DigestA = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string DigestB = "sha256:2222222222222222222222222222222222222222222222222222222222222222";

    private static ImageInfo Image(string repo, string tag, string id, string digest,
        ImageSourceKind source = ImageSourceKind.CliDefaultSession, string session = "default") =>
        new() { Repository = repo, Tag = tag, Id = id, Digest = digest, SourceKind = source, Session = session };

    [Fact]
    public void SameIdDifferentTags_HaveDistinctBusinessKeysAndBothRemainRepresentable()
    {
        var latest = Image("nginx", "latest", FullA, DigestA);
        var stable = Image("nginx", "stable", FullA, DigestA);
        Assert.NotEqual(latest.BusinessKey, stable.BusinessKey);
        Assert.False(latest.Identity.Matches(stable));
        Assert.Equal("nginx:latest", latest.Reference);
        Assert.Equal("nginx:stable", stable.Reference);
    }

    [Fact]
    public void SameReferenceDifferentSources_AreNeverMergedAndSdkCannotRun()
    {
        var cli = Image("app", "1", FullA, DigestA);
        var sdk = Image("app", "1", FullA, DigestA, ImageSourceKind.SdkSession, "wslcUI");
        Assert.NotEqual(cli.BusinessKey, sdk.BusinessKey);
        Assert.False(cli.Identity.Matches(sdk));
        Assert.True(cli.IsRunnable);
        Assert.False(sdk.IsRunnable);
        Assert.Contains("SDK", sdk.RunUnavailableReason);
        Assert.False(sdk.CanPushOrTag);
        Assert.True(sdk.NeedsDefaultPull);
    }

    [Fact]
    public void SameReferenceDifferentContent_DoesNotMatchOrShareKey()
    {
        var first = Image("app", "1", FullA, DigestA);
        var second = Image("app", "1", FullB, DigestB);
        Assert.NotEqual(first.BusinessKey, second.BusinessKey);
        Assert.False(first.Identity.Matches(second));
        Assert.False(first.Identity.MatchesStrict(second));
    }

    [Fact]
    public void ShortIdPrefixCollision_IsRejectedWithoutEqualDigest()
    {
        var left = Image("a", "1", FullA, DigestA);
        var right = Image("a", "1", "aaaaaaaaaaaa" + FullB[12..], DigestB);
        Assert.StartsWith("aaaaaaaaaaaa", left.Id);
        Assert.StartsWith("aaaaaaaaaaaa", right.Id);
        Assert.NotEqual(left.BusinessKey, right.BusinessKey);
        Assert.False(left.Identity.MatchesStrict(right));
    }

    [Fact]
    public void ShortIdWithMatchingFullDigest_CanBeStrictlyMatched()
    {
        var full = Image("app", "1", FullA, DigestA);
        var shortRow = Image("app", "1", FullA[..12], DigestA);
        Assert.True(full.Identity.MatchesStrict(shortRow));
        Assert.True(shortRow.Identity.MatchesStrict(full));
    }

    [Fact]
    public void ShortIdWithoutDigest_IsNotEnoughForStrictMutation()
    {
        var full = Image("app", "1", FullA, "");
        var shortRow = Image("app", "1", FullA[..12], "");
        Assert.False(full.Identity.MatchesStrict(shortRow));
    }

    [Fact]
    public void UnknownLegacySource_UsesReferenceAsBusinessKeyButIsNotRunnable()
    {
        var legacy = new ImageInfo { Repository = "app", Tag = "1" };
        Assert.Equal("app:1", legacy.BusinessKey);
        Assert.False(legacy.IsSourceKnown);
        Assert.False(legacy.IsRunnable);
        Assert.Contains("来源未知", legacy.RunUnavailableReason);
    }

    [Fact]
    public void ParseImageList_SevenColumnDigestOutput_KeepsFullIdsAndBothTags()
    {
        var headers = new[] { "REPOSITORY", "TAG", "DIGEST", "IMAGE ID", "CREATED", "SIZE" };
        var dataRows = new[]
        {
            new[] { "nginx", "latest", DigestA, "sha256:" + FullA, "2 months", "162MB" },
            new[] { "nginx", "stable", DigestA, "sha256:" + FullA, "2 months", "162MB" },
        };
        var widths = headers.Select((h, i) => Math.Max(h.Length, dataRows.Max(r => r[i].Length))).ToArray();
        string Line(string[] cells) => string.Join("  ", cells.Select((c, i) => c.PadRight(widths[i])));
        var output = Line(headers) + "\n" + string.Join("\n", dataRows.Select(Line)) + "\n";
        var rows = WslcCli.ParseImageList(output);
        Assert.Equal(2, rows.Count);
        Assert.Equal(("nginx", "latest"), (rows[0].Repository, rows[0].Tag));
        Assert.Equal(("nginx", "stable"), (rows[1].Repository, rows[1].Tag));
        Assert.All(rows, row =>
        {
            Assert.Equal(FullA, row.Id);
            Assert.Equal(DigestA, row.Digest);
            Assert.Equal(ImageSourceKind.CliDefaultSession, row.SourceKind);
            Assert.Equal("default", row.Session);
        });
        Assert.NotEqual(rows[0].BusinessKey, rows[1].BusinessKey);
    }

    [Fact]
    public void ParseImageRowsStrict_RejectsDanglingAndMalformedRows()
    {
        const string header = "存储库  标记  摘要  图像 ID  已创建  大小\n";
        Assert.Throws<InvalidOperationException>(() => WslcCli.ParseImageRowsStrict(
            header + "<none>  <none>  <none>  aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  now  1MB\n"));
        Assert.Throws<InvalidOperationException>(() => WslcCli.ParseImageRowsStrict(header + "broken row\n"));
        Assert.Throws<InvalidOperationException>(() => WslcCli.ParseImageRowsStrict("UNKNOWN HEADER\n"));
    }

    [Fact]
    public async Task SourceQueryFailure_PreservesOtherSourceAndAddsWarning()
    {
        var cliImage = Image("nginx", "latest", FullA, DigestA);
        var sdkFailure = await WslcSdkClient.CollectImagesAsync(
            _ => Task.FromResult("session"),
            _ => throw new InvalidOperationException("sdk down"),
            _ => Task.FromResult<IReadOnlyList<ImageInfo>>(new[] { cliImage }),
            _ => new List<ImageInfo>(), CancellationToken.None);
        Assert.Equal("nginx:latest", Assert.Single(sdkFailure.Images).Reference);
        var warning = Assert.Single(sdkFailure.Warnings);
        Assert.Equal(ImageSourceKind.SdkSession, warning.SourceKind);
        Assert.Contains("sdk down", warning.Message);

        var sdkImage = Image("legacy", "dev", FullB, DigestB, ImageSourceKind.SdkSession, "wslcUI");
        var cliFailure = await WslcSdkClient.CollectImagesAsync(
            _ => Task.FromResult("session"),
            _ => Array.Empty<Microsoft.WSL.Containers.ImageInfo>(),
            _ => Task.FromException<IReadOnlyList<ImageInfo>>(new InvalidOperationException("cli down")),
            _ => new List<ImageInfo> { sdkImage }, CancellationToken.None);
        Assert.Equal("legacy:dev", Assert.Single(cliFailure.Images).Reference);
        Assert.Equal(ImageSourceKind.CliDefaultSession, Assert.Single(cliFailure.Warnings).SourceKind);
    }

    [Fact]
    public async Task BothSourceQueriesFailing_IsAnErrorNotAnEmptyList()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WslcSdkClient.CollectImagesAsync(
                _ => Task.FromResult("session"),
                _ => throw new InvalidOperationException("sdk down"),
                _ => Task.FromException<IReadOnlyList<ImageInfo>>(new InvalidOperationException("cli down")),
                _ => new List<ImageInfo>(), CancellationToken.None));
        Assert.Contains("两个镜像来源均不可用", error.Message);
        Assert.Contains("sdk down", error.Message);
        Assert.Contains("cli down", error.Message);
    }
}
