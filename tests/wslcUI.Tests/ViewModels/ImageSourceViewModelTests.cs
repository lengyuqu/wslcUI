using System.Reflection;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

public class ImageSourceViewModelTests
{
    private sealed class Resources : IResourceAccess
    {
        public bool IsBusy { get; set; }
        public IReadOnlyList<ImageInfo> Images { get; set; } = Array.Empty<ImageInfo>();
        public IReadOnlyList<ContainerInfo> Containers => Array.Empty<ContainerInfo>();
        public IReadOnlyList<NetworkInfo> Networks => Array.Empty<NetworkInfo>();
        public IReadOnlyList<VolumeInfo> Volumes => Array.Empty<VolumeInfo>();
        public IReadOnlyList<StatInfo> Stats => Array.Empty<StatInfo>();
        public int ImageRefreshes { get; private set; }
        public Task RefreshImagesAsync() { ImageRefreshes++; return Task.CompletedTask; }
        public Task RefreshContainersAsync() => Task.CompletedTask;
        public Task RefreshNetworksAsync() => Task.CompletedTask;
        public Task RefreshVolumesAsync() => Task.CompletedTask;
        public Task RefreshStatsAsync() => Task.CompletedTask;
    }

    private sealed class Dialog : IDialogService
    {
        public int Calls { get; private set; }
        public Task<bool> ConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null)
        {
            Calls++;
            return Task.FromResult(true);
        }
    }

    public class Proxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (_, _) => Task.CompletedTask;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    }

    private static (IWslcClient Client, Proxy Proxy) MakeClient()
    {
        var client = DispatchProxy.Create<IWslcClient, Proxy>();
        return (client, (Proxy)client);
    }

    private static ImageInfo Image(string tag, ImageSourceKind source, string idChar, string session = "default") => new()
    {
        Repository = "shared", Tag = tag, Id = new string(idChar[0], 64),
        Digest = "sha256:" + new string(idChar[0], 64), Size = "10 MB",
        SourceKind = source, Session = source == ImageSourceKind.SdkSession ? "wslcUI" : session,
    };

    [Fact]
    public void Refresh_KeepsSelectedImageBySourceAndContentIdentity_NotJustReference()
    {
        var cli = Image("latest", ImageSourceKind.CliDefaultSession, "a");
        var sdk = Image("latest", ImageSourceKind.SdkSession, "a");
        var resources = new Resources { Images = new[] { sdk, cli } };
        var (client, _) = MakeClient();
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = cli };

        var newCli = Image("latest", ImageSourceKind.CliDefaultSession, "a");
        var newSdk = Image("latest", ImageSourceKind.SdkSession, "a");
        resources.Images = new[] { newSdk, newCli };
        vm.Refresh();

        Assert.Same(newCli, vm.SelectedItem);
        Assert.NotSame(newSdk, vm.SelectedItem);
    }

    [Fact]
    public async Task DeleteSelectedImage_UsesSourceAwareIdentityForCorrectNamespace()
    {
        var cli = Image("latest", ImageSourceKind.CliDefaultSession, "a");
        var sdk = Image("latest", ImageSourceKind.SdkSession, "a");
        var resources = new Resources { Images = new[] { cli, sdk } };
        var (client, proxy) = MakeClient();
        var calls = new List<ImageInfo>();
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.DeleteImageAsync), method.Name);
            calls.Add(Assert.IsType<ImageInfo>(args![0]));
            return Task.CompletedTask;
        };
        var vm = new ImagesViewModel(resources, client, null) { SelectedItem = sdk };
        await vm.DeleteImageCommand.ExecuteAsync(null);
        Assert.Equal(ImageSourceKind.SdkSession, Assert.Single(calls).SourceKind);

        vm.SelectedItem = cli;
        await vm.DeleteImageCommand.ExecuteAsync(null);
        Assert.Equal(new[] { ImageSourceKind.SdkSession, ImageSourceKind.CliDefaultSession },
            calls.Select(c => c.SourceKind));
        Assert.Equal(2, resources.ImageRefreshes);
    }

    [Fact]
    public async Task BatchDelete_TracksBothSourcesWithSameReferenceSeparately()
    {
        var cli = Image("latest", ImageSourceKind.CliDefaultSession, "a");
        var sdk = Image("latest", ImageSourceKind.SdkSession, "a");
        var resources = new Resources { Images = new[] { cli, sdk } };
        var (client, proxy) = MakeClient();
        var calls = new List<ImageSourceKind>();
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.DeleteImageAsync), method.Name);
            calls.Add(Assert.IsType<ImageInfo>(args![0]).SourceKind);
            return Task.CompletedTask;
        };
        var vm = new ImagesViewModel(resources, client, null);
        vm.SetSelection(new[] { cli.BusinessKey, sdk.BusinessKey });
        Assert.Equal(2, vm.SelectedReferences.Count);
        await vm.BatchDeleteImagesCommand.ExecuteAsync(null);
        Assert.Equal(new[] { ImageSourceKind.CliDefaultSession, ImageSourceKind.SdkSession }, calls);
        Assert.Equal(1, resources.ImageRefreshes);
    }

    [Fact]
    public async Task SdkImage_DisablesRunPushAndTag_ButAllowsExplicitDefaultSessionPull()
    {
        var cli = Image("latest", ImageSourceKind.CliDefaultSession, "a");
        var sdk = Image("latest", ImageSourceKind.SdkSession, "a");
        var resources = new Resources { Images = new[] { cli, sdk } };
        var (client, proxy) = MakeClient();
        var dialog = new Dialog();
        var pullCalls = new List<string>();
        proxy.Handler = (method, args) =>
        {
            Assert.Equal(nameof(IWslcClient.PullImageAsync), method.Name);
            pullCalls.Add((string)args![0]!);
            return Task.CompletedTask;
        };
        var vm = new ImagesViewModel(resources, client, dialog) { SelectedItem = sdk, TagTarget = "shared:new" };
        Assert.False(vm.CanRunSelected);
        Assert.False(vm.CanPush);
        Assert.False(vm.CanTag);
        Assert.True(vm.CanPullToDefaultSession);
        Assert.Contains("SDK", vm.SelectedRunReason);

        await vm.PushImageCommand.ExecuteAsync(null);
        await vm.TagImageCommand.ExecuteAsync(null);
        Assert.Empty(pullCalls);

        await vm.PullToDefaultSessionCommand.ExecuteAsync(null);
        Assert.Equal(1, dialog.Calls);
        Assert.Equal(new[] { "shared:latest" }, pullCalls);
        Assert.Equal(1, resources.ImageRefreshes);

        vm.SelectedItem = cli;
        Assert.True(vm.CanRunSelected);
        Assert.True(vm.CanPush);
        Assert.True(vm.CanTag);
        Assert.False(vm.CanPullToDefaultSession);
    }
}
