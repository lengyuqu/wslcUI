using System.Reflection;
using Microsoft.UI.Xaml.Controls;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

public class FaultingClientProxy : DispatchProxy
{
    public IWslcClient Inner { get; set; } = null!;
    public bool FailContainerList { get; set; }
    public bool ThrowOnCreate { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        if (method.Name == nameof(IWslcClient.ListContainersAsync) && FailContainerList)
            return Task.FromException<IReadOnlyList<ContainerInfo>>(new InvalidOperationException("list failed"));
        if (method.Name == nameof(IWslcClient.CreateContainerAsync) && ThrowOnCreate)
            return Task.FromException<ContainerCreateResult>(new InvalidOperationException("backend crash"));
        try { return method.Invoke(Inner, args); }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        { throw ex.InnerException; }
    }
}

public class ContainerCreateWorkflowTests
{
    private static async Task<(FakeWslcClient Client, MainViewModel Shell)> CreateShellAsync()
    {
        var client = new FakeWslcClient();
        var shell = new MainViewModel(client);
        await shell.RefreshCommand.ExecuteAsync(null);
        return (client, shell);
    }

    private static ContainerCreateViewModel NewViewModel(MainViewModel shell, IWslcClient? client = null) =>
        new(client ?? new FakeWslcClient(), shell);

    private static ImageInfo CliImage(MainViewModel shell, string reference = "nginx:latest") =>
        shell.Images.First(i => i.SourceKind == ImageSourceKind.CliDefaultSession && i.Reference == reference);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public async Task CreateOnly_AddsContainer_RefreshesAndSelectsIt_WithReveal()
    {
        var (client, shell) = await CreateShellAsync();
        using var vm = NewViewModel(shell, client);
        var closed = 0;
        ContainerInfo? revealed = null;
        vm.CloseRequested += (_, _) => closed++;
        shell.ContainerRevealRequested += (_, target) => revealed = target;
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "created-only";
        vm.AddPortCommand.Execute(null);
        vm.PortMappings[0].HostPort = "18080";
        vm.SelectedVolumeToAdd = "data-vol";
        vm.AddNamedVolumeMountCommand.Execute(null);
        vm.VolumeMappings[0].Target = "/data";
        vm.EnvironmentVariables.Add(new ContainerEnvironmentVariable { Key = "APP_MODE", Value = "prod=1" });
        vm.LabelsText = "com.example.role=web";
        Assert.True(vm.CanSubmit, vm.ValidationSummary);
        vm.PreviewModeIndex = 0;
        Assert.Contains("create", vm.PreviewText);
        Assert.DoesNotContain("run -d", vm.PreviewText);

        await vm.CreateOnlyCommand.ExecuteAsync(null);

        Assert.Equal(1, client.CreateCalls);
        Assert.Equal(1, closed);
        Assert.False(vm.IsSubmitting);
        Assert.False(shell.IsBusy);
        Assert.Equal(ResourcePage.Containers, shell.CurrentPage);
        Assert.Equal("created-only", shell.SelectedContainer?.Name);
        Assert.Same(shell.SelectedContainer, revealed);
        Assert.True(shell.SelectedContainer!.IsStopped);
        Assert.True(shell.SelectedContainer.MountsLoaded);
        Assert.Contains(shell.SelectedContainer.Mounts, m => m.Destination == "/data" && m.Type == "volume");
        var stored = Assert.Single(await client.ListContainersAsync(), c => c.Name == "created-only");
        Assert.Equal(stored.Id, shell.SelectedContainer.Id);
        Assert.True(stored.MountsLoaded);
        Assert.Equal("—", stored.Ports); // 仅创建的停止容器不发布端口，列表端口列为空。
        Assert.Contains("已创建", shell.InfoMessage);
        Assert.Equal(InfoBarSeverity.Success, shell.InfoSeverity);
    }

    [Fact]
    public async Task CreateAndStart_LeavesContainerRunning_AndSelectsIt()
    {
        var (client, shell) = await CreateShellAsync();
        using var vm = NewViewModel(shell, client);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "run-ok";
        vm.Command = "sleep";
        vm.CommandArgumentsText = "30";
        await vm.CreateAndStartCommand.ExecuteAsync(null);

        Assert.Equal(1, closed);
        Assert.Equal(1, client.CreateCalls);
        Assert.True(shell.SelectedContainer?.IsRunning);
        Assert.Equal("run-ok", shell.SelectedContainer?.Name);
        Assert.Contains("已创建并启动", shell.InfoMessage);
        Assert.Equal(InfoBarSeverity.Success, shell.InfoSeverity);
        Assert.False(shell.IsBusy);
    }

    [Fact]
    public async Task StartImmediatelyExited_IsPartialSuccessWithWarningAndSelectedForLogs()
    {
        var (client, shell) = await CreateShellAsync();
        client.ExitImmediatelyAfterStart = true;
        using var vm = NewViewModel(shell, client);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "exit-fast";
        await vm.CreateAndStartCommand.ExecuteAsync(null);

        Assert.Equal(1, closed);
        Assert.True(shell.SelectedContainer?.IsStopped);
        Assert.Contains("已启动", shell.InfoMessage);
        Assert.Contains("退出", shell.InfoMessage);
        Assert.Equal(InfoBarSeverity.Warning, shell.InfoSeverity);
        Assert.Equal("exit-fast", shell.SelectedContainer?.Name);
    }

    [Fact]
    public async Task CreatedButStartFailed_IsPartialSuccessAndCanBeStartedLater()
    {
        var (client, shell) = await CreateShellAsync();
        client.FailNextStart = true;
        using var vm = NewViewModel(shell, client);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "created-not-started";
        await vm.CreateAndStartCommand.ExecuteAsync(null);

        Assert.Equal(1, closed);
        Assert.Equal(1, client.CreateCalls);
        var created = shell.SelectedContainer;
        Assert.NotNull(created);
        Assert.True(created!.IsStopped);
        Assert.Contains("未能启动", shell.InfoMessage);
        Assert.Equal(InfoBarSeverity.Warning, shell.InfoSeverity);
        var stored = Assert.Single(await client.ListContainersAsync(), c => c.Name == "created-not-started");
        Assert.Equal(created.Id, stored.Id);
        Assert.Equal("Created", stored.Status);
        await client.StartAsync(stored.Id);
        Assert.True((await client.ListContainersAsync()).Single(c => c.Id == stored.Id).IsRunning);
    }

    [Fact]
    public async Task CreateFailure_KeepsWindowOpen_AndAllowsEditAndRetry()
    {
        var (client, shell) = await CreateShellAsync();
        client.NextCreateError = new InvalidOperationException("simulated create failure");
        using var vm = NewViewModel(shell, client);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "retry-me";
        await vm.CreateOnlyCommand.ExecuteAsync(null);

        Assert.Equal(0, closed);
        Assert.True(vm.IsOperationMessageOpen);
        Assert.Contains("simulated create failure", vm.OperationMessage);
        Assert.Equal(InfoBarSeverity.Error, vm.OperationSeverity);
        Assert.False(vm.IsSubmitting);
        Assert.False(shell.IsBusy);
        Assert.True(vm.CanSubmit);
        Assert.DoesNotContain(await client.ListContainersAsync(), c => c.Name == "retry-me");

        vm.ContainerName = "retry-me-2";
        await vm.CreateOnlyCommand.ExecuteAsync(null);
        Assert.Equal(1, closed);
        Assert.Equal(2, client.CreateCalls);
        Assert.Equal("retry-me-2", shell.SelectedContainer?.Name);
    }

    [Fact]
    public async Task RefreshFailureAfterCreate_DoesNotTurnSuccessIntoFailure_AndKeepsCreatedContainer()
    {
        var inner = new FakeWslcClient();
        var client = DispatchProxy.Create<IWslcClient, FaultingClientProxy>();
        var proxy = (FaultingClientProxy)(object)client;
        proxy.Inner = inner;
        using var shell = new MainViewModel(client);
        await shell.RefreshCommand.ExecuteAsync(null);
        using var vm = new ContainerCreateViewModel(client, shell);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        vm.SelectImage(shell.Images.First(i => i.IsCliSource));
        vm.ContainerName = "refresh-fails";
        proxy.FailContainerList = true;

        await vm.CreateOnlyCommand.ExecuteAsync(null);

        Assert.Equal(1, closed);
        Assert.Equal(1, inner.CreateCalls);
        Assert.Contains("刷新失败", vm.OperationMessage);
        Assert.Equal(InfoBarSeverity.Warning, vm.OperationSeverity);
        Assert.Contains(await inner.ListContainersAsync(), c => c.Name == "refresh-fails");
        Assert.DoesNotContain(shell.Containers, c => c.Name == "refresh-fails");
        Assert.False(shell.IsBusy);
    }

    [Fact]
    public async Task CancelBeforeCreation_DoesNotCreateContainer_AndReleasesBusyState()
    {
        var (client, shell) = await CreateShellAsync();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.CreateGate = gate;
        using var vm = NewViewModel(shell, client);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "cancel-before";

        var operation = vm.CreateOnlyCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => client.CreateCalls == 1 && vm.IsSubmitting);
        Assert.False(shell.TryBeginEventRefresh());
        vm.CancelCommand.Execute(null);
        await operation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, closed);
        Assert.False(vm.IsSubmitting);
        Assert.False(shell.IsBusy);
        Assert.True(vm.CanSubmit);
        Assert.DoesNotContain(await client.ListContainersAsync(), c => c.Name == "cancel-before");
        Assert.Contains("取消", vm.OperationMessage);
        Assert.DoesNotContain("未提供可信容器 ID", vm.OperationMessage);
        Assert.True(shell.TryBeginEventRefresh());
        shell.EndEventRefresh();
    }

    [Fact]
    public async Task CancelWhenBackendAlreadyCreated_RevealsContainer_DoesNotAutoDeleteOrResubmit()
    {
        var (client, shell) = await CreateShellAsync();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.CreateGate = gate;
        client.CreateSurvivesCancellation = true;
        using var vm = NewViewModel(shell, client);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "cancel-after-create";

        var operation = vm.CreateOnlyCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => client.CreateCalls == 1 && vm.IsSubmitting);
        vm.CancelCommand.Execute(null);
        await operation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, closed);
        Assert.Equal(1, client.CreateCalls);
        Assert.Equal("cancel-after-create", shell.SelectedContainer?.Name);
        Assert.Contains("检测到容器已创建", shell.InfoMessage);
        Assert.Equal(InfoBarSeverity.Warning, shell.InfoSeverity);
        var created = Assert.Single(await client.ListContainersAsync(), c => c.Name == "cancel-after-create");
        Assert.Equal(created.Id, shell.SelectedContainer?.Id);
        Assert.False(shell.IsBusy);
    }

    [Fact]
    public async Task DuplicateSubmitClicks_CreateOnlyOneContainer()
    {
        var (client, shell) = await CreateShellAsync();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.CreateGate = gate;
        using var vm = NewViewModel(shell, client);
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "single-submit";

        var first = vm.CreateOnlyCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => client.CreateCalls == 1 && vm.IsSubmitting);
        Assert.False(vm.CanSubmit);
        await vm.CreateOnlyCommand.ExecuteAsync(null);
        await vm.CreateAndStartCommand.ExecuteAsync(null);
        Assert.Equal(1, client.CreateCalls);
        gate.SetResult(true);
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        var containers = await client.ListContainersAsync();
        Assert.Single(containers, c => c.Name == "single-submit");
        Assert.Equal(1, client.CreateCalls);
    }

    [Fact]
    public async Task ExistingNameAndSdkImage_BlockSubmissionUntilCorrected()
    {
        var (client, shell) = await CreateShellAsync();
        using var vm = NewViewModel(shell, client);
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "web";
        Assert.False(vm.CanSubmit);
        Assert.Contains("已存在", vm.NameError);
        await vm.CreateOnlyCommand.ExecuteAsync(null);
        Assert.Equal(0, client.CreateCalls);

        vm.ContainerName = "unique-name";
        Assert.True(vm.CanSubmit);
        var sdk = shell.Images.Single(i => i.IsSdkSource);
        vm.SelectImage(sdk);
        Assert.False(vm.CanSubmit);
        Assert.Contains("SDK", vm.ImageError);
        Assert.Contains("SDK", vm.ImageHint);
        await vm.CreateOnlyCommand.ExecuteAsync(null);
        Assert.Equal(0, client.CreateCalls);
    }

    [Fact]
    public async Task ImageOrNetworkChangingDuringCreate_FailsConservativelyWithoutRetry()
    {
        var (client, shell) = await CreateShellAsync();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.CreateGate = gate;
        using var vm = NewViewModel(shell, client);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        var image = CliImage(shell);
        vm.SelectImage(image);
        vm.ContainerName = "identity-race";

        var operation = vm.CreateOnlyCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => client.CreateCalls == 1 && vm.IsSubmitting);
        await client.DeleteImageAsync(image);
        gate.SetResult(true);
        await operation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, closed);
        Assert.Equal(1, client.CreateCalls);
        Assert.Contains("镜像", vm.OperationMessage);
        Assert.DoesNotContain(await client.ListContainersAsync(), c => c.Name == "identity-race");
        Assert.False(shell.IsBusy);
    }

    [Fact]
    public async Task BackendException_IsUncertainOutcome_BlocksImmediateRetryUntilEdited()
    {
        var inner = new FakeWslcClient();
        var client = DispatchProxy.Create<IWslcClient, FaultingClientProxy>();
        var proxy = (FaultingClientProxy)(object)client;
        proxy.Inner = inner;
        proxy.ThrowOnCreate = true;
        using var shell = new MainViewModel(client);
        await shell.RefreshCommand.ExecuteAsync(null);
        using var vm = new ContainerCreateViewModel(client, shell);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        vm.SelectImage(shell.Images.First(i => i.IsCliSource));
        vm.ContainerName = "uncertain";

        await vm.CreateOnlyCommand.ExecuteAsync(null);

        Assert.Equal(0, closed);
        Assert.Contains("结果待确认", vm.OperationMessage);
        Assert.Contains("backend crash", vm.OperationMessage);
        Assert.False(vm.IsSubmitting);
        Assert.False(shell.IsBusy);
        Assert.False(vm.CanSubmit);
        vm.ContainerName = "uncertain-edited";
        Assert.True(vm.CanSubmit);
    }

    [Fact]
    public async Task SensitivePreviewIsRedacted_AndBatchEnvPreservesEqualsAndSpaces()
    {
        var (client, shell) = await CreateShellAsync();
        using var vm = NewViewModel(shell, client);
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "env-preview";
        vm.EnvBatchText = "TOKEN=abc=def\nEMPTY=\nSPACED=  a b  \n# comment\n";
        vm.ParseEnvironmentBatchCommand.Execute(null);
        Assert.Empty(vm.EnvBatchError);
        Assert.Equal(3, vm.EnvironmentVariables.Count);
        Assert.Equal("abc=def", vm.EnvironmentVariables[0].Value);
        Assert.Equal("", vm.EnvironmentVariables[1].Value);
        Assert.Equal("  a b  ", vm.EnvironmentVariables[2].Value);
        vm.EnvironmentVariables[0].IsSensitive = true;
        Assert.True(vm.EnvironmentVariables[0].IsMasked);
        Assert.DoesNotContain("abc=def", vm.EnvironmentVariables[0].MaskedValue);
        Assert.True(vm.PreviewIsRedacted);
        Assert.DoesNotContain("abc=def", vm.PreviewText);
        Assert.Contains("TOKEN=••••••", vm.PreviewText);
        Assert.Contains("不可直接执行", vm.PreviewNote);

        vm.EnvironmentVariables[0].ToggleRevealCommand.Execute(null);
        Assert.False(vm.EnvironmentVariables[0].IsMasked);
        Assert.True(vm.PreviewIsRedacted);
        Assert.DoesNotContain("abc=def", vm.PreviewText);
        Assert.True(vm.CanSubmit);
    }

    [Fact]
    public async Task PortAndMountCollections_CanBeAddedAndRemoved_AndPreviewUpdates()
    {
        var (client, shell) = await CreateShellAsync();
        using var vm = NewViewModel(shell, client);
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "edit-rows";
        vm.AddPortCommand.Execute(null);
        Assert.Single(vm.PortMappings);
        vm.PortMappings[0].HostPort = "18081";
        Assert.Contains("-p 127.0.0.1:18081:80/tcp", vm.PreviewText);
        var port = vm.PortMappings[0];
        vm.RemovePort(port);
        Assert.Empty(vm.PortMappings);
        Assert.DoesNotContain("-p ", vm.PreviewText);

        vm.SelectedVolumeToAdd = "data-vol";
        vm.AddNamedVolumeMountCommand.Execute(null);
        Assert.Single(vm.VolumeMappings);
        vm.VolumeMappings[0].Target = "/app";
        vm.VolumeMappings[0].ReadOnly = true;
        Assert.Contains("target=/app,readonly", vm.PreviewText);
        var mount = vm.VolumeMappings[0];
        vm.RemoveVolumeMount(mount);
        Assert.Empty(vm.VolumeMappings);
    }

    [Fact]
    public async Task WinUiCrOnlyNewlines_AreAcceptedForBatchEnvArgumentsAndLabels()
    {
        var (client, shell) = await CreateShellAsync();
        using var vm = NewViewModel(shell, client);
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "cr-newlines";
        vm.EnvBatchText = "TOKEN=abc=def\rEMPTY=\rSPACED=  a b  ";
        vm.ParseEnvironmentBatchCommand.Execute(null);
        Assert.Empty(vm.EnvBatchError);
        Assert.Equal(3, vm.EnvironmentVariables.Count);
        Assert.Equal("abc=def", vm.EnvironmentVariables[0].Value);
        Assert.Equal("", vm.EnvironmentVariables[1].Value);
        Assert.Equal("  a b  ", vm.EnvironmentVariables[2].Value);
        vm.CommandArgumentsText = "--first\rvalue with space\r中文";
        vm.LabelsText = "com.example.role=web\rcom.example.note=中文 值";
        var options = vm.BuildOptions();
        Assert.Equal(new[] { "--first", "value with space", "中文" }, options.CommandArguments);
        Assert.Equal(new[] { "com.example.role=web", "com.example.note=中文 值" }, options.Labels);
        Assert.True(vm.CanSubmit, vm.ValidationSummary);
    }
}
