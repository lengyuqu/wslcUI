using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class ContainerTemplateImageResolverTests
{
    private static ImageInfo Cli(string reference = "nginx:latest", string idSeed = "a",
        string digestSeed = "b", string session = "default")
    {
        var (repo, tag) = ImageIdentity.SplitReference(reference);
        return new ImageInfo
        {
            Repository = repo,
            Tag = tag,
            Id = new string(idSeed[0], 64),
            Digest = "sha256:" + new string(digestSeed[0], 64),
            SourceKind = ImageSourceKind.CliDefaultSession,
            Session = session,
        };
    }

    private static ImageInfo Sdk(string reference = "nginx:latest", string idSeed = "a",
        string digestSeed = "b")
    {
        var (repo, tag) = ImageIdentity.SplitReference(reference);
        return new ImageInfo
        {
            Repository = repo,
            Tag = tag,
            Id = new string(idSeed[0], 64),
            Digest = "sha256:" + new string(digestSeed[0], 64),
            SourceKind = ImageSourceKind.SdkSession,
            Session = "wslcUI",
        };
    }

    private static ContainerTemplateImageSnapshot Snapshot(ImageInfo image) =>
        ContainerTemplateImageSnapshot.FromImage(image);

    [Fact]
    public void ExactCliIdentity_MatchesCurrentImage()
    {
        var saved = Cli();
        var current = Cli();
        var result = ContainerTemplateImageResolver.Resolve(Snapshot(saved), new[] { current });
        Assert.Equal(ContainerTemplateImageResolutionStatus.Matched, result.Status);
        Assert.Same(current, result.CurrentImage);
        Assert.True(result.IsUsable);
    }

    [Fact]
    public void SameReferenceDifferentIdentity_IsChanged_NotMatched()
    {
        var saved = Cli(idSeed: "a", digestSeed: "b");
        var replaced = Cli(idSeed: "c", digestSeed: "d");
        var result = ContainerTemplateImageResolver.Resolve(Snapshot(saved), new[] { replaced });
        Assert.Equal(ContainerTemplateImageResolutionStatus.IdentityChanged, result.Status);
        Assert.False(result.IsUsable);
        Assert.Contains("不一致", result.Message);
        Assert.Contains("重新选择", result.Message);
    }

    [Fact]
    public void MissingImage_IsNotFound_WhileRefreshFailureIsNotNotFound()
    {
        var saved = Cli();
        var missing = ContainerTemplateImageResolver.Resolve(Snapshot(saved), Array.Empty<ImageInfo>());
        Assert.Equal(ContainerTemplateImageResolutionStatus.NotFound, missing.Status);
        Assert.Contains("未找到", missing.Message);

        var failed = ContainerTemplateImageResolver.Resolve(
            Snapshot(saved), Array.Empty<ImageInfo>(), refreshFailed: true, refreshError: "query exploded");
        Assert.Equal(ContainerTemplateImageResolutionStatus.RefreshFailed, failed.Status);
        Assert.Contains("不能把查询失败当作镜像不存在", failed.Message);
        Assert.Contains("query exploded", failed.Message);
        Assert.NotEqual(ContainerTemplateImageResolutionStatus.NotFound, failed.Status);
    }

    [Fact]
    public void SdkOnlyOrSdkSnapshot_IsSourceUnavailable()
    {
        var saved = Cli();
        var onlySdk = ContainerTemplateImageResolver.Resolve(Snapshot(saved), new[] { Sdk() });
        Assert.Equal(ContainerTemplateImageResolutionStatus.SourceUnavailable, onlySdk.Status);
        Assert.Contains("SDK", onlySdk.Message);

        var sdkSnapshot = ContainerTemplateImageResolver.Resolve(Snapshot(Sdk()), new[] { Sdk(), Cli() });
        Assert.Equal(ContainerTemplateImageResolutionStatus.SourceUnavailable, sdkSnapshot.Status);
        Assert.Contains("SDK", sdkSnapshot.Message);
    }

    [Fact]
    public void MultipleCurrentImagesWithSameReference_AreAmbiguous()
    {
        var saved = Cli();
        var other = Cli(idSeed: "c", digestSeed: "d");
        var result = ContainerTemplateImageResolver.Resolve(Snapshot(saved), new[] { Cli(), other });
        Assert.Equal(ContainerTemplateImageResolutionStatus.Ambiguous, result.Status);
        Assert.False(result.IsUsable);
    }

    [Fact]
    public void ShortIdPrefixCollision_IsNeverTreatedAsIdentityMatch()
    {
        var saved = new ContainerTemplateImageSnapshot
        {
            Reference = "nginx:latest", Repository = "nginx", Tag = "latest",
            SourceKind = ImageSourceKind.CliDefaultSession, Session = "default",
            Id = "aaaaaaaaaaaa" + new string('1', 52),
            Digest = "sha256:" + new string('b', 64),
        };
        var colliding = new ImageInfo
        {
            Repository = "nginx", Tag = "latest",
            Id = "aaaaaaaaaaaa" + new string('2', 52),
            Digest = "sha256:" + new string('c', 64),
            SourceKind = ImageSourceKind.CliDefaultSession, Session = "default",
        };
        var result = ContainerTemplateImageResolver.Resolve(saved, new[] { colliding });
        Assert.Equal(ContainerTemplateImageResolutionStatus.IdentityChanged, result.Status);
        Assert.False(result.IsUsable);

        // 短 ID + 完整摘要可严格匹配；仅有短 ID 或无摘要则不能仅凭前缀匹配。
        var full = Cli(idSeed: "d", digestSeed: "e");
        var shortWithDigest = new ContainerTemplateImageSnapshot
        {
            Reference = full.Reference, Repository = full.Repository, Tag = full.Tag,
            SourceKind = ImageSourceKind.CliDefaultSession, Session = "default",
            Id = full.Id[..12], Digest = full.Digest,
        };
        Assert.Equal(ContainerTemplateImageResolutionStatus.Matched,
            ContainerTemplateImageResolver.Resolve(shortWithDigest, new[] { full }).Status);
        var shortWithoutDigest = new ContainerTemplateImageSnapshot
        {
            Reference = full.Reference, Repository = full.Repository, Tag = full.Tag,
            SourceKind = ImageSourceKind.CliDefaultSession, Session = "default",
            Id = full.Id[..12], Digest = "",
        };
        Assert.Equal(ContainerTemplateImageResolutionStatus.IdentityChanged,
            ContainerTemplateImageResolver.Resolve(shortWithoutDigest, new[] { full }).Status);
    }

    [Fact]
    public void ManualReference_MatchesUniqueCurrentCliImage_ButNotSdkOrMissing()
    {
        var manual = new ContainerTemplateImageSnapshot
        {
            Reference = "nginx:latest", Repository = "nginx", Tag = "latest",
            SourceKind = ImageSourceKind.CliDefaultSession, Session = "default",
        };
        var current = Cli();
        var matched = ContainerTemplateImageResolver.Resolve(manual, new[] { current });
        Assert.Equal(ContainerTemplateImageResolutionStatus.Matched, matched.Status);
        Assert.Same(current, matched.CurrentImage);

        Assert.Equal(ContainerTemplateImageResolutionStatus.SourceUnavailable,
            ContainerTemplateImageResolver.Resolve(manual, new[] { Sdk() }).Status);
        Assert.Equal(ContainerTemplateImageResolutionStatus.NotFound,
            ContainerTemplateImageResolver.Resolve(manual, Array.Empty<ImageInfo>()).Status);
        Assert.Equal(ContainerTemplateImageResolutionStatus.NoImage,
            ContainerTemplateImageResolver.Resolve(null, new[] { current }).Status);
    }
}
