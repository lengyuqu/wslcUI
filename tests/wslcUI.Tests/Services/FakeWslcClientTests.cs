using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class FakeWslcClientTests
{
    [Fact]
    public async Task ContainerIdentitiesStayValidAndConsistentAcrossAllSnapshots()
    {
        var client = new FakeWslcClient();
        var containers = await client.ListContainersAsync();
        var laterContainers = await client.ListContainersAsync();
        var otherClientContainers = await new FakeWslcClient().ListContainersAsync();
        var stats = await client.GetStatsAsync();
        var samples = await client.GetStatsSnapshotAsync();

        Assert.Equal(new[] { "web", "db" }, containers.Select(c => c.Name));
        Assert.Equal(containers.Count, stats.Count);
        Assert.Equal(containers.Count, samples.Count);
        Assert.Equal(containers.Count, containers.Select(c => c.Id[..12]).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var container in containers)
        {
            Assert.Matches("^[0-9a-fA-F]{12,64}$", container.Id);
            Assert.Equal(container.Id, Assert.Single(laterContainers, c => c.Name == container.Name).Id);
            Assert.Equal(container.Id, Assert.Single(otherClientContainers, c => c.Name == container.Name).Id);

            var row = Assert.Single(stats, s => s.Container == container.Name);
            var sample = Assert.Single(samples, s => s.Container == container.Name);
            Assert.Equal(container.Id, row.ContainerId);
            Assert.Equal(container.Id, sample.ContainerId);
            Assert.True(sample.HasNumbers);
            Assert.Same(container, StatsContainerNavigationResolver.Resolve(row.Container, row.ContainerId, containers).Target);
            Assert.Same(container, StatsContainerNavigationResolver.Resolve(sample.Container, sample.ContainerId, containers).Target);
        }

        var events = await client.ListEventsAsync(null);
        Assert.NotEmpty(events);
        var webId = Assert.Single(containers, c => c.Name == "web").Id;
        Assert.All(events, e => Assert.Equal(webId, e.ObjectId));
    }

    [Fact]
    public async Task InspectAndLogsAcceptContainerNameFullIdAndShortId()
    {
        var client = new FakeWslcClient();
        foreach (var container in await client.ListContainersAsync())
        {
            var mounts = await client.InspectContainerAsync(container.Name);
            Assert.NotEmpty(mounts);
            var expected = mounts.Select(m => (m.Name, m.Destination, m.Source, m.Type, m.ReadWrite)).ToArray();
            var expectedLogs = await client.GetLogsAsync(container.Name);

            foreach (var reference in new[] { container.Id, container.Id[..12], container.Id[..12].ToUpperInvariant() })
            {
                var actual = await client.InspectContainerAsync(reference);
                Assert.Equal(expected, actual.Select(m => (m.Name, m.Destination, m.Source, m.Type, m.ReadWrite)).ToArray());
                Assert.Equal(expectedLogs, await client.GetLogsAsync(reference));
            }

            Assert.Empty(await client.InspectContainerAsync(container.Id[..11]));
            Assert.Empty(await client.InspectContainerAsync(container.Id + "0"));
        }

        Assert.Empty(await client.InspectContainerAsync("unknown"));
        Assert.Equal("[fake logs] container unknown is running…", await client.GetLogsAsync("unknown"));
    }
}
