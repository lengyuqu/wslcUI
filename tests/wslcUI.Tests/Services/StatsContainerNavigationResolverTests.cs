using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class StatsContainerNavigationResolverTests
{
    private const string FirstId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string OtherId = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";

    [Fact]
    public void FullIdSelectsOriginalObjectEvenIfNameChanged()
    {
        var target = new ContainerInfo { Name = "renamed", Id = FirstId };
        var other = new ContainerInfo { Name = "original", Id = OtherId };
        var rows = new[] { other, target };

        var result = StatsContainerNavigationResolver.Resolve("original", FirstId, rows);

        Assert.Equal(StatsContainerNavigationStatus.Found, result.Status);
        Assert.True(result.IsSuccess);
        Assert.Same(target, result.Target);
        Assert.Equal("renamed", target.Name); // 解析不得改写列表或模型。
        Assert.Same(other, rows[0]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0123456789a")]
    [InlineData("012345 789ab")]
    [InlineData("0123456789az")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0")]
    public void MissingOrUnreliableStatsIdNeverFallsBackToName(string? id)
    {
        var row = new ContainerInfo { Name = "web", Id = FirstId };

        var result = StatsContainerNavigationResolver.Resolve("web", id, new[] { row });

        Assert.Equal(StatsContainerNavigationStatus.MissingStatsId, result.Status);
        Assert.False(result.IsSuccess);
        Assert.Null(result.Target);
        Assert.Contains("无法确认", result.Message);
    }

    [Theory]
    [InlineData("0123456789ab", FirstId)]
    [InlineData(FirstId, "0123456789ab")]
    [InlineData("0123456789AB", FirstId)]
    [InlineData("0123456789ab", "0123456789ab")]
    public void ShortAndFullIdsMatchInEitherDirectionIgnoringCase(string snapshotId, string currentId)
    {
        var target = new ContainerInfo { Name = "web", Id = currentId };

        var result = StatsContainerNavigationResolver.Resolve("web", snapshotId, new[] { target });

        Assert.True(result.IsSuccess);
        Assert.Same(target, result.Target);
        Assert.Contains("短 ID", result.Message);
        Assert.Contains("碰撞", result.Message);
    }

    [Fact]
    public void SameNameDifferentIdIsNotTheSnapshotContainer()
    {
        var replacement = new ContainerInfo { Name = "web", Id = OtherId };

        var result = StatsContainerNavigationResolver.Resolve("web", FirstId, new[] { replacement });

        Assert.Equal(StatsContainerNavigationStatus.NotFound, result.Status);
        Assert.Null(result.Target);
        Assert.Contains("重建", result.Message);
    }

    [Fact]
    public void SameNameWithMissingCurrentIdIsNotSelected()
    {
        var row = new ContainerInfo { Name = "WEB", Id = "" };

        var result = StatsContainerNavigationResolver.Resolve("web", FirstId, new[] { row });

        Assert.Equal(StatsContainerNavigationStatus.MissingContainerId, result.Status);
        Assert.Null(result.Target);
        Assert.Contains("无法确认", result.Message);
    }

    [Fact]
    public void CurrentIdWithInvalidSuffixCannotMatchAValidShortId()
    {
        var row = new ContainerInfo { Name = "web", Id = "0123456789ab-not-an-id" };

        var result = StatsContainerNavigationResolver.Resolve("web", "0123456789ab", new[] { row });

        Assert.Equal(StatsContainerNavigationStatus.MissingContainerId, result.Status);
        Assert.Null(result.Target);
    }

    [Fact]
    public void AnUnverifiableRowCannotBeIgnoredToMakeAnotherIdLookUnique()
    {
        var match = new ContainerInfo { Name = "web", Id = FirstId };
        var unknown = new ContainerInfo { Name = "other", Id = "" };

        var result = StatsContainerNavigationResolver.Resolve("web", "0123456789ab", new[] { match, unknown });

        Assert.Equal(StatsContainerNavigationStatus.MissingContainerId, result.Status);
        Assert.Null(result.Target);
        Assert.Contains("无法", result.Message);
    }

    [Fact]
    public void DeletedContainerIsNotFound()
    {
        var result = StatsContainerNavigationResolver.Resolve("web", FirstId, Array.Empty<ContainerInfo>());

        Assert.Equal(StatsContainerNavigationStatus.NotFound, result.Status);
        Assert.Null(result.Target);
    }

    [Fact]
    public void MultipleContainersMatchingShortIdAreAmbiguous()
    {
        var one = new ContainerInfo { Name = "one", Id = FirstId };
        var two = new ContainerInfo { Name = "two", Id = "0123456789ab" + new string('f', 52) };

        var result = StatsContainerNavigationResolver.Resolve("one", "0123456789ab", new[] { one, two });

        Assert.Equal(StatsContainerNavigationStatus.AmbiguousId, result.Status);
        Assert.Null(result.Target);
    }

    [Fact]
    public void DuplicateNamesAreUnsafeEvenWhenOnlyOneIdMatches()
    {
        var one = new ContainerInfo { Name = "web", Id = FirstId };
        var two = new ContainerInfo { Name = "WEB", Id = OtherId };

        var result = StatsContainerNavigationResolver.Resolve("web", FirstId, new[] { one, two });

        Assert.Equal(StatsContainerNavigationStatus.AmbiguousName, result.Status);
        Assert.Null(result.Target);
    }

    [Fact]
    public void MatchedContainerRequiresUsableNameForNameBasedActions()
    {
        var row = new ContainerInfo { Name = "  ", Id = FirstId };

        var result = StatsContainerNavigationResolver.Resolve("web", FirstId, new[] { row });

        Assert.Equal(StatsContainerNavigationStatus.MissingContainerName, result.Status);
        Assert.Null(result.Target);
    }

    [Fact]
    public void NoStatsNameIsNeededWhenTheIdIsPresent()
    {
        var row = new ContainerInfo { Name = "web", Id = FirstId };

        var result = StatsContainerNavigationResolver.Resolve(null, FirstId, new[] { row });

        Assert.True(result.IsSuccess);
        Assert.Same(row, result.Target);
    }

    [Fact]
    public void MissingCollectionIsAProgrammingError()
    {
        Assert.Throws<ArgumentNullException>(() =>
            StatsContainerNavigationResolver.Resolve("web", FirstId, null!));
    }
}
