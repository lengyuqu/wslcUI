using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class FakeContainerCreateTests
{
    private static async Task<ImageInfo> CliImageAsync(FakeWslcClient client, string reference = "nginx:latest") =>
        (await client.ListImagesAsync()).First(i =>
            i.SourceKind == ImageSourceKind.CliDefaultSession && i.Reference == reference);

    private static async Task<ContainerCreateOptions> OptionsAsync(FakeWslcClient client, string name)
    {
        var image = await CliImageAsync(client);
        return new ContainerCreateOptions
        {
            Image = image, ImageIdentity = image.Identity, ImageReference = image.Reference,
            ContainerName = name,
        };
    }

    [Fact]
    public async Task CreateAndRun_PersistStateAcrossRefreshes_WithUniqueIdsAndMountsAndPorts()
    {
        var client = new FakeWslcClient();
        var first = await OptionsAsync(client, "fake-one");
        first.PortMappings.Add(new ContainerPortMapping { HostAddress = "127.0.0.1", HostPort = "18101", ContainerPort = "80" });
        first.VolumeMappings.Add(new ContainerVolumeMapping { Kind = "volume", Source = "data-vol", Target = "/data" });
        first.EnvironmentVariables.Add(new ContainerEnvironmentVariable { Key = "A", Value = "b=c", IsSensitive = true });
        var created = await client.CreateContainerAsync(first);
        Assert.Equal(ContainerCreateOutcome.CreatedOnly, created.Outcome);
        Assert.True(created.Created);
        Assert.False(created.Started);

        var second = await OptionsAsync(client, "fake-two");
        second.PortMappings.Add(new ContainerPortMapping { HostAddress = "127.0.0.1", HostPort = "18102", ContainerPort = "80" });
        var running = await client.RunContainerAsync(second);
        Assert.Equal(ContainerCreateOutcome.Succeeded, running.Outcome);
        Assert.True(running.Created);
        Assert.True(running.Started);

        var containers = await client.ListContainersAsync();
        Assert.Equal(4, containers.Count);
        Assert.Equal(4, containers.Select(c => c.Id).Distinct().Count());
        var c1 = Assert.Single(containers, c => c.Name == "fake-one");
        var c2 = Assert.Single(containers, c => c.Name == "fake-two");
        Assert.Equal(created.ContainerId, c1.Id);
        Assert.Equal(running.ContainerId, c2.Id);
        Assert.Equal("Created", c1.Status);
        Assert.Equal("Running", c2.Status);
        Assert.Contains("18102", c2.Ports);
        var mounts = await client.InspectContainerAsync(c1.Id);
        Assert.Contains(mounts, m => m.Destination == "/data" && m.Type == "volume");
        var stats = await client.GetStatsAsync();
        Assert.Equal(4, stats.Count);
        Assert.Contains(stats, s => s.Container == "fake-two" && s.ContainerId == c2.Id);
    }

    [Fact]
    public async Task NameConflictMissingImageAndPortConflict_FailWithoutCreating()
    {
        var client = new FakeWslcClient();
        var existing = await OptionsAsync(client, "web");
        Assert.Equal(ContainerCreateOutcome.Failed, (await client.CreateContainerAsync(existing)).Outcome);

        var missing = new ContainerCreateOptions
        {
            ImageReference = "not-there:latest", ImageIdentity = ImageIdentity.ManualCli("not-there:latest"),
            ContainerName = "missing-image",
        };
        var missingResult = await client.CreateContainerAsync(missing);
        Assert.Equal(ContainerCreateOutcome.Failed, missingResult.Outcome);
        Assert.Contains("镜像不存在", missingResult.Message);

        client.OccupiedHostPorts.Add(18200);
        var occupied = await OptionsAsync(client, "port-conflict");
        occupied.PortMappings.Add(new ContainerPortMapping { HostAddress = "127.0.0.1", HostPort = "18200", ContainerPort = "80" });
        var occupiedResult = await client.CreateContainerAsync(occupied);
        Assert.Equal(ContainerCreateOutcome.Failed, occupiedResult.Outcome);
        Assert.Contains("占用", occupiedResult.Message);
        Assert.DoesNotContain(await client.ListContainersAsync(), c => c.Name is "missing-image" or "port-conflict");
    }

    [Fact]
    public async Task CreateErrorStartFailureAndImmediateExit_AreDistinctOutcomes()
    {
        var client = new FakeWslcClient();
        var failedOptions = await OptionsAsync(client, "explicit-fail");
        client.NextCreateError = new InvalidOperationException("create exploded");
        var failed = await client.CreateContainerAsync(failedOptions);
        Assert.Equal(ContainerCreateOutcome.Failed, failed.Outcome);
        Assert.Contains("create exploded", failed.Error);

        client.FailNextStart = true;
        var startOptions = await OptionsAsync(client, "start-fail");
        var startFail = await client.RunContainerAsync(startOptions);
        Assert.Equal(ContainerCreateOutcome.CreatedButStartFailed, startFail.Outcome);
        Assert.True(startFail.Created);
        Assert.False(startFail.Started);
        Assert.Equal("Created", (await client.ListContainersAsync()).Single(c => c.Name == "start-fail").Status);

        client.ExitImmediatelyAfterStart = true;
        var exitOptions = await OptionsAsync(client, "exit-now");
        var exited = await client.RunContainerAsync(exitOptions);
        Assert.Equal(ContainerCreateOutcome.StartedButExited, exited.Outcome);
        Assert.True(exited.ExitedImmediately);
        var stored = (await client.ListContainersAsync()).Single(c => c.Name == "exit-now");
        Assert.True(stored.IsStopped);
        Assert.Contains("Exited", stored.Status);
    }

    [Fact]
    public async Task Cancellation_RespectsBeforeCreateAndAlreadyCreatedCases()
    {
        var client = new FakeWslcClient();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.CreateGate = gate;
        var options = await OptionsAsync(client, "cancel-before");
        using var cts = new CancellationTokenSource();
        var task = client.CreateContainerAsync(options, cts.Token);
        cts.Cancel();
        var result = await task;
        Assert.Equal(ContainerCreateOutcome.Canceled, result.Outcome);
        Assert.False(result.Created);
        Assert.DoesNotContain(await client.ListContainersAsync(), c => c.Name == "cancel-before");

        var client2 = new FakeWslcClient();
        client2.CreateGate = gate;
        client2.CreateSurvivesCancellation = true;
        var options2 = await OptionsAsync(client2, "cancel-after");
        using var cts2 = new CancellationTokenSource();
        var task2 = client2.CreateContainerAsync(options2, cts2.Token);
        cts2.Cancel();
        var result2 = await task2;
        Assert.Equal(ContainerCreateOutcome.Canceled, result2.Outcome);
        Assert.True(result2.Created);
        Assert.Contains(await client2.ListContainersAsync(), c => c.Name == "cancel-after");
    }

    [Fact]
    public async Task PullAndBuild_AddCliImages_AndSdkImageCannotBeUsedForCreate()
    {
        var client = new FakeWslcClient();
        var before = await client.ListImagesAsync();
        Assert.Contains(before, i => i.IsSdkSource && i.Reference == "legacy-sdk:dev");
        Assert.All(before.Where(i => i.IsCliSource), i => Assert.True(i.IsRunnable));

        var sdk = before.Single(i => i.IsSdkSource);
        var sdkOptions = new ContainerCreateOptions
        {
            Image = sdk, ImageIdentity = sdk.Identity, ImageReference = sdk.Reference, ContainerName = "sdk-blocked",
        };
        var blocked = await client.CreateContainerAsync(sdkOptions);
        Assert.Equal(ContainerCreateOutcome.ValidationFailed, blocked.Outcome);
        Assert.Contains("SDK", blocked.Message);

        await client.PullImageAsync("busybox:latest");
        var afterPull = await client.ListImagesAsync();
        var pulled = Assert.Single(afterPull, i => i.Reference == "busybox:latest");
        Assert.True(pulled.IsCliSource);
        Assert.Equal(64, pulled.Id.Length);
        Assert.StartsWith("sha256:", pulled.Digest);

        await client.BuildImageAsync("context", "built:test");
        var afterBuild = await client.ListImagesAsync();
        Assert.Contains(afterBuild, i => i.IsCliSource && i.Reference == "built:test");
    }

    [Fact]
    public async Task LifecycleMutations_UpdateStateAndSourceAwareImageDeleteOnlyRemovesMatchingSource()
    {
        var client = new FakeWslcClient();
        var web = (await client.ListContainersAsync()).Single(c => c.Name == "web");
        await client.StopAsync(web.Id);
        Assert.True((await client.ListContainersAsync()).Single(c => c.Name == "web").IsStopped);
        await client.StartAsync(web.Id[..12]);
        Assert.True((await client.ListContainersAsync()).Single(c => c.Name == "web").IsRunning);
        await client.RestartAsync(web.Name);
        Assert.True((await client.ListContainersAsync()).Single(c => c.Name == "web").IsRunning);

        var images = await client.ListImagesAsync();
        var sdk = images.Single(i => i.IsSdkSource);
        await client.DeleteImageAsync(sdk);
        var afterSdkDelete = await client.ListImagesAsync();
        Assert.DoesNotContain(afterSdkDelete, i => i.IsSdkSource);
        Assert.Contains(afterSdkDelete, i => i.IsCliSource && i.Reference == "nginx:latest");

        var cli = afterSdkDelete.Single(i => i.IsCliSource && i.Reference == "alpine:latest");
        await client.TagImageAsync(cli, "alpine:test");
        var tagged = Assert.Single(await client.ListImagesAsync(), i => i.Reference == "alpine:test");
        Assert.Equal(cli.Id, tagged.Id);
        await client.DeleteImageAsync(cli);
        Assert.DoesNotContain(await client.ListImagesAsync(), i => i.Reference == "alpine:latest");
        Assert.Contains(await client.ListImagesAsync(), i => i.Reference == "alpine:test");
    }
}
