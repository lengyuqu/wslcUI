using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class ImageNamespaceRoutingTests
{
    private sealed class FakeStores
    {
        public List<(string Name, string Id)> Sdk { get; } = [];
        public List<string> Cli { get; } = [];
        public Func<CancellationToken, Task<FakeStores>>? Open { get; set; }
        public Func<FakeStores, IReadOnlyList<string>>? QuerySdk { get; set; }
        public Func<CancellationToken, Task<IReadOnlyList<string>>>? QueryCli { get; set; }
        public List<string> SdkDeletes { get; } = [];
        public List<string> CliDeletes { get; } = [];
        public List<string> CliOperations { get; } = [];

        private Task<FakeStores> OpenSession(CancellationToken ct) =>
            Open is null ? Task.FromResult(this) : Open(ct);
        private IReadOnlyList<string> SdkNames(FakeStores stores) =>
            QuerySdk is null ? stores.Sdk.Select(image => image.Name).ToArray() : QuerySdk(stores);
        private Task<IReadOnlyList<string>> CliNames(CancellationToken ct) =>
            QueryCli is null ? Task.FromResult<IReadOnlyList<string>>(Cli.ToArray()) : QueryCli(ct);

        public Task Delete(string name, CancellationToken ct = default) =>
            WslcSdkClient.DeleteImageAsync(name, OpenSession, SdkNames, CliNames,
                (_, actual) => SdkDeletes.Add(actual),
                (actual, _) => { CliDeletes.Add(actual); return Task.CompletedTask; }, ct);

        public Task CliOperation(string name, bool allTags, CancellationToken ct = default) =>
            WslcSdkClient.ExecuteCliImageOperationAsync(name, allTags, OpenSession, SdkNames, CliNames,
                (actual, _) => { CliOperations.Add(actual); return Task.CompletedTask; }, ct);

        public void AssertNoMutation()
        {
            Assert.Empty(SdkDeletes);
            Assert.Empty(CliDeletes);
            Assert.Empty(CliOperations);
        }
    }

    [Theory]
    [InlineData("app", "app:latest")]
    [InlineData("localhost:5000/team/app:RC1", "localhost:5000/team/app:RC1")]
    public async Task SdkOnly_UsesOriginalSdkName(string sdkName, string selected)
    {
        var stores = new FakeStores();
        stores.Sdk.Add((sdkName, "aaaaaaaaaaaa"));
        await stores.Delete(selected);
        Assert.Equal(new[] { sdkName }, stores.SdkDeletes);
        Assert.Empty(stores.CliDeletes);
    }

    [Fact]
    public async Task CliOnly_RoutesToCliAfterBothQueries()
    {
        var stores = new FakeStores();
        stores.Sdk.Add(("other:latest", "aaaaaaaaaaaa"));
        stores.Cli.Add("app:latest");
        await stores.Delete("app:latest");
        Assert.Equal(new[] { "app:latest" }, stores.CliDeletes);
        Assert.Empty(stores.SdkDeletes);
    }

    [Theory]
    [InlineData("app:RC1", "app:rc1")]
    [InlineData("app", "app:latest")]
    [InlineData("docker.io/library/app:latest", "app:latest")]
    [InlineData("index.docker.io/library/app:latest", "app:latest")]
    public async Task CrossNamespaceAliases_AreRejected(string sdk, string cli)
    {
        var stores = new FakeStores();
        stores.Sdk.Add((sdk, "aaaaaaaaaaaa"));
        stores.Cli.Add(cli);
        await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete(cli));
        stores.AssertNoMutation();
    }

    [Fact]
    public async Task SdkAliasHiddenByShortIdMerge_IsStillDetected()
    {
        var stores = new FakeStores();
        // The UI's ID-keyed merge can retain only the second SDK row.
        stores.Sdk.Add(("app:tag", "aaaaaaaaaaaa"));
        stores.Sdk.Add(("other:tag", "aaaaaaaaaaaa"));
        stores.Cli.Add("app:tag");
        await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete("app:tag"));
        stores.AssertNoMutation();
    }

    [Fact]
    public async Task DifferentDisplayCaseAloneDoesNotRouteToSdk()
    {
        var stores = new FakeStores();
        stores.Sdk.Add(("app:RC1", "aaaaaaaaaaaa"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete("app:rc1"));
        stores.AssertNoMutation();
    }

    [Theory]
    [InlineData("app:RC1", "app:rc1")]
    [InlineData("docker.io/library/app:latest", "app:latest")]
    public async Task DifferentDisplayNameAloneDoesNotRouteToCli(string cli, string selected)
    {
        var stores = new FakeStores();
        stores.Cli.Add(cli);
        await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete(selected));
        stores.AssertNoMutation();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateMatchesInEitherStoreAreRejected(bool sdk)
    {
        var stores = new FakeStores();
        if (sdk)
        {
            stores.Sdk.Add(("app:tag", "aaaaaaaaaaaa"));
            stores.Sdk.Add(("app:tag", "bbbbbbbbbbbb"));
        }
        else
        {
            stores.Cli.Add("app:tag");
            stores.Cli.Add("app:tag");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete("app:tag"));
        stores.AssertNoMutation();
    }

    [Theory]
    [InlineData("<none>")]
    [InlineData("broken@sha256:123456789abc")]
    [InlineData("trunc...:latest")]
    [InlineData("repo:")]
    public async Task UnknownSdkNameFailsClosedEvenWhenOtherRowMatches(string invalidName)
    {
        var stores = new FakeStores();
        stores.Sdk.Add((invalidName, "aaaaaaaaaaaa"));
        stores.Cli.Add("app:latest");
        await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete("app:latest"));
        stores.AssertNoMutation();
    }

    [Fact]
    public async Task UnknownCliNameFailsClosedEvenWhenSdkRowMatches()
    {
        var stores = new FakeStores();
        stores.Sdk.Add(("app:latest", "aaaaaaaaaaaa"));
        stores.Cli.Add("<none>");
        await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete("app:latest"));
        stores.AssertNoMutation();
    }

    [Fact]
    public async Task NeitherStoreContainsReference_NoMutation()
    {
        var stores = new FakeStores();
        await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete("app:latest"));
        stores.AssertNoMutation();
    }

    [Fact]
    public async Task SessionAndBothQueryFailuresAreNotCliFallback()
    {
        var stores = new FakeStores();
        stores.Cli.Add("app:latest");
        var sessionError = new InvalidOperationException("session");
        stores.Open = _ => Task.FromException<FakeStores>(sessionError);
        Assert.Same(sessionError, await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete("app:latest")));
        stores.Open = null;
        var sdkError = new InvalidOperationException("sdk list");
        stores.QuerySdk = _ => throw sdkError;
        Assert.Same(sdkError, await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete("app:latest")));
        stores.QuerySdk = null;
        var cliError = new InvalidOperationException("cli list");
        stores.QueryCli = _ => Task.FromException<IReadOnlyList<string>>(cliError);
        Assert.Same(cliError, await Assert.ThrowsAsync<InvalidOperationException>(() => stores.Delete("app:latest")));
        stores.AssertNoMutation();
    }

    [Fact]
    public async Task CancellationAtCliQueryBoundaryDoesNotMutate()
    {
        using var cts = new CancellationTokenSource();
        var stores = new FakeStores();
        stores.Sdk.Add(("app", "aaaaaaaaaaaa"));
        stores.QueryCli = _ =>
        {
            cts.Cancel();
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stores.Delete("app:latest", cts.Token));
        stores.AssertNoMutation();
    }

    [Fact]
    public async Task CancellationAtSdkQueryBoundarySkipsValidationAndCliQuery()
    {
        using var cts = new CancellationTokenSource();
        var stores = new FakeStores();
        var cliQueried = false;
        stores.QuerySdk = _ =>
        {
            cts.Cancel();
            return new[] { "<none>" };
        };
        stores.QueryCli = _ =>
        {
            cliQueried = true;
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stores.Delete("app:latest", cts.Token));
        Assert.False(cliQueried);
        stores.AssertNoMutation();
    }

    [Theory]
    [InlineData(false)] // tag
    [InlineData(true)]  // push --all-tags
    public async Task CliOperations_AllowCliOnlyAndRejectSdkPresence(bool allTags)
    {
        var stores = new FakeStores();
        stores.Cli.Add("app:latest");
        await stores.CliOperation("app:latest", allTags);
        Assert.Equal(new[] { "app:latest" }, stores.CliOperations);
        stores.CliOperations.Clear();
        stores.Sdk.Add(("app", "aaaaaaaaaaaa"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stores.CliOperation("app:latest", allTags));
        stores.AssertNoMutation();
    }

    [Fact]
    public async Task PushAllTagsRejectsAnySdkTagForRepository()
    {
        var stores = new FakeStores();
        stores.Cli.Add("app:latest");
        stores.Sdk.Add(("docker.io/library/app:other", "aaaaaaaaaaaa"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stores.CliOperation("app:latest", true));
        stores.AssertNoMutation();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CliOperations_SdkFailureAndCancellationNeverInvokeCli(bool allTags)
    {
        var stores = new FakeStores();
        stores.Cli.Add("app:latest");
        var failure = new InvalidOperationException("sdk unavailable");
        stores.QuerySdk = _ => throw failure;
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
            () => stores.CliOperation("app:latest", allTags)));
        stores.QuerySdk = null;
        using var cts = new CancellationTokenSource();
        stores.QueryCli = _ =>
        {
            cts.Cancel();
            return Task.FromResult<IReadOnlyList<string>>(stores.Cli);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => stores.CliOperation("app:latest", allTags, cts.Token));
        stores.AssertNoMutation();
    }

    [Theory]
    [InlineData("REPOSITORY   TAG      IMAGE ID       CREATED   SIZE\npostgres     16       80f4c7a5e916   2 周前      451MB\nalpine       latest   d529dd0c6e55   2 个月前     8.42MB\n")]
    [InlineData("存储库         标记        图像 ID         已创建      大小\npostgres    16        80f4c7a5e916  2 周前     451MB\nalpine      latest    d529dd0c6e55  2 个月前    8.42MB\n")]
    public void StrictTable_KnownCompleteRows(string table)
    {
        Assert.Equal(new[] { "postgres:16", "alpine:latest" }, WslcCli.ParseImageReferencesStrict(table));
    }

    [Fact]
    public void StrictTable_AcceptsPaddedHeaderAndSha256Id()
    {
        const string table = "REPOSITORY   TAG      IMAGE ID              CREATED        SIZE  \n" +
            "alpine       latest   sha256:d529dd0c6e55   2 months ago   8.42MB\n";
        Assert.Equal(new[] { "alpine:latest" }, WslcCli.ParseImageReferencesStrict(table));
    }

    [Theory]
    [InlineData("REPOSITORY   TAG      IMAGE ID       CREATED   SIZE\n")]
    [InlineData("存储库         标记        图像 ID         已创建      大小\n")]
    public void StrictTable_OnlyKnownHeaderConfirmsEmpty(string table) =>
        Assert.Empty(WslcCli.ParseImageReferencesStrict(table));

    [Theory]
    [InlineData("")]
    [InlineData("warning\nREPOSITORY   TAG      IMAGE ID       CREATED   SIZE\n")]
    [InlineData("UNKNOWN   TAG      IMAGE ID       CREATED   SIZE\n")]
    [InlineData("REPOSITORY   TAG      IMAGE ID       CREATED   SIZE\napp   latest   bad-id   2 days ago   20MB\n")]
    [InlineData("REPOSITORY   TAG      IMAGE ID       CREATED   SIZE\napp   latest   123456789abc   2 days ago   unknown\n")]
    [InlineData("REPOSITORY   TAG      IMAGE ID       CREATED   SIZE\napp   latest   123456789abc   2 days ago\n")]
    [InlineData("REPOSITORY   TAG      IMAGE ID       CREATED   SIZE\napp...   latest   123456789abc   2 days ago   20MB\n")]
    [InlineData("REPOSITORY   TAG      IMAGE ID       CREATED   SIZE\n<none>   <none>   123456789abc   2 days ago   20MB\n")]
    [InlineData("REPOSITORY   TAG      IMAGE ID       CREATED   SIZE\napp   latest   123456789abc   2 days ago   20MB\nbroken row\n")]
    public void StrictTable_UnknownOrIncompleteOutputIsRejected(string table) =>
        Assert.Throws<InvalidOperationException>(() => WslcCli.ParseImageReferencesStrict(table));
}
