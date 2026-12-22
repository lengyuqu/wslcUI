using System.Reflection;
using Microsoft.UI.Xaml.Controls;
using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using Xunit;

namespace wslcUI.Tests.ViewModels;

public class TemplateFaultProxy : DispatchProxy
{
    public IWslcClient Inner { get; set; } = null!;
    public bool FailImages { get; set; }
    public bool FailContainers { get; set; }
    public ContainerCreateResult? CreateResultOverride { get; set; }
    public int CreateCalls { get; private set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        if (method.Name == nameof(IWslcClient.ListImagesAsync) && FailImages)
            return Task.FromException<IReadOnlyList<ImageInfo>>(new InvalidOperationException("image query failed"));
        if (method.Name == nameof(IWslcClient.ListContainersAsync) && FailContainers)
            return Task.FromException<IReadOnlyList<ContainerInfo>>(new InvalidOperationException("container query failed"));
        if (method.Name is nameof(IWslcClient.CreateContainerAsync) or nameof(IWslcClient.RunContainerAsync))
        {
            CreateCalls++;
            if (CreateResultOverride is not null)
            {
                if (method.Name == nameof(IWslcClient.RunContainerAsync))
                    return Task.FromResult(CreateResultOverride);
                return Task.FromResult(CreateResultOverride);
            }
        }
        try { return method.Invoke(Inner, args); }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        { throw ex.InnerException; }
    }
}

public class ContainerTemplateWorkflowTests
{
    private sealed class TempTemplateStore : IDisposable
    {
        public string DirectoryPath { get; } =
            Path.Combine(Path.GetTempPath(), "wslcui-template-vm-" + Guid.NewGuid().ToString("N"));

        public ContainerTemplateStore Store { get; }

        public TempTemplateStore() => Store = new ContainerTemplateStore(DirectoryPath);

        public string ReadAllTemplateJson() =>
            !Directory.Exists(DirectoryPath)
                ? ""
                : string.Join("\n", Directory.GetFiles(DirectoryPath, "*.json")
                    .OrderBy(p => p, StringComparer.Ordinal)
                    .Select(File.ReadAllText));

        public void Dispose()
        {
            try { if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, true); }
            catch { /* best effort */ }
        }
    }

    private static async Task<(FakeWslcClient Client, MainViewModel Shell)> CreateShellAsync()
    {
        var client = new FakeWslcClient();
        var shell = new MainViewModel(client);
        await shell.RefreshCommand.ExecuteAsync(null);
        return (client, shell);
    }

    private static ImageInfo CliImage(MainViewModel shell, string reference = "nginx:latest") =>
        shell.Images.First(i => i.SourceKind == ImageSourceKind.CliDefaultSession && i.Reference == reference);

    private static ContainerTemplate NewTemplateFromShell(MainViewModel shell, string name) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = name,
        Image = ContainerTemplateImageSnapshot.FromImage(CliImage(shell)),
        ContainerName = "tpl-web",
        Network = "wslcUI-net",
        PortMappings = new()
        {
            new() { HostAddress = "127.0.0.1", HostPort = "18080", ContainerPort = "80", Protocol = "tcp" },
        },
        VolumeMappings = new()
        {
            new() { Kind = ContainerVolumeMapping.NamedVolumeKind, Source = "data-vol", Target = "/data" },
        },
        EnvironmentKeys = new()
        {
            new() { Key = "TOKEN", IsSensitive = true },
            new() { Key = "APP_MODE", IsSensitive = false },
        },
        CpuLimit = "0.5",
        MemoryAmount = "256",
        MemoryUnit = "M",
        ShmAmount = "64",
        ShmUnit = "M",
        RestartPolicy = "on-failure",
        RestartMaxRetries = "3",
        PullPolicy = "never",
        IncludeFreeText = false,
    };

    [Fact]
    public async Task SaveTemplate_RedactsEnvAndFreeTextPreview_AndNeverPersistsSensitiveValues()
    {
        var (client, shell) = await CreateShellAsync();
        using var temp = new TempTemplateStore();
        using var vm = new ContainerCreateViewModel(client, shell, templateStore: temp.Store);
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "tpl-web";
        vm.AddPortCommand.Execute(null);
        vm.PortMappings[0].HostPort = "18080";
        vm.SelectedNetwork = "wslcUI-net";
        vm.SelectedVolumeToAdd = "data-vol";
        vm.AddNamedVolumeMountCommand.Execute(null);
        vm.VolumeMappings[0].Target = "/data";
        vm.EnvironmentVariables.Add(new ContainerEnvironmentVariable
        {
            Key = "TOKEN", Value = "ENV_SECRET_SENTINEL", IsSensitive = false,
        });
        vm.EnvironmentVariables.Add(new ContainerEnvironmentVariable
        {
            Key = "APP_MODE", Value = "prod", IsSensitive = false,
        });
        vm.Command = "echo CMD_SECRET_SENTINEL";
        vm.CommandArgumentsText = "ARG_SECRET_SENTINEL\n--flag";
        vm.Entrypoint = "/bin/ENTRY_SECRET_SENTINEL";
        vm.LabelsText = "com.example.role=LABEL_SECRET_SENTINEL";
        vm.HealthCheckCommand = "curl HEALTH_SECRET_SENTINEL";
        vm.CpuLimit = "0.5";
        vm.MemoryAmount = "256";
        vm.MemoryUnit = "G";
        vm.ShmAmount = "64";
        vm.ShmUnit = "M";
        vm.RestartPolicy = "on-failure";
        vm.RestartMaxRetries = "3";
        vm.PullPolicy = "never";
        vm.DnsText = "1.1.1.1";
        vm.TmpfsText = "/tmp";
        Assert.True(vm.CanSubmit, vm.ValidationSummary);

        // 预览默认隐藏全部环境变量值以及自由文本，即使变量未勾选“敏感”。
        Assert.True(vm.PreviewIsRedacted);
        var secrets = new[]
        {
            "ENV_SECRET_SENTINEL", "CMD_SECRET_SENTINEL", "ARG_SECRET_SENTINEL",
            "ENTRY_SECRET_SENTINEL", "LABEL_SECRET_SENTINEL", "HEALTH_SECRET_SENTINEL",
        };
        foreach (var secret in secrets) Assert.DoesNotContain(secret, vm.PreviewText);
        Assert.Contains("TOKEN=••••••", vm.PreviewText);
        Assert.Contains("APP_MODE=••••••", vm.PreviewText);

        // 明确勾选后才显示自由文本；环境变量值仍隐藏。
        vm.PreviewShowFreeText = true;
        Assert.Contains("CMD_SECRET_SENTINEL", vm.PreviewText);
        Assert.DoesNotContain("ENV_SECRET_SENTINEL", vm.PreviewText);
        Assert.Contains("TOKEN=••••••", vm.PreviewText);

        vm.OpenTemplatePanelCommand.Execute(null);
        vm.NewTemplateName = "Web 模板";
        Assert.False(vm.IncludeFreeTextInTemplate);
        vm.SaveCurrentAsTemplateCommand.Execute(null);
        Assert.Equal("", vm.TemplateNameError);
        Assert.Contains("已保存", vm.TemplateMessage);
        Assert.Single(vm.Templates);
        var json = temp.ReadAllTemplateJson();
        foreach (var secret in secrets) Assert.DoesNotContain(secret, json);
        Assert.DoesNotContain("prod", json);
        Assert.Contains("TOKEN", json);
        Assert.Contains("APP_MODE", json);
        Assert.Contains("18080", json);
        Assert.Contains("wslcUI-net", json);
        Assert.Contains("data-vol", json);
        Assert.Contains("\"memoryAmount\": \"256\"", json);
        Assert.Contains("\"memoryUnit\": \"G\"", json);

        vm.NewTemplateName = "Web 模板（含自由文本）";
        vm.IncludeFreeTextInTemplate = true;
        vm.SaveCurrentAsTemplateCommand.Execute(null);
        Assert.Equal(2, vm.Templates.Count);
        var jsonWithFreeText = temp.ReadAllTemplateJson();
        Assert.Contains("CMD_SECRET_SENTINEL", jsonWithFreeText);
        Assert.Contains("ARG_SECRET_SENTINEL", jsonWithFreeText);
        Assert.Contains("ENTRY_SECRET_SENTINEL", jsonWithFreeText);
        Assert.Contains("LABEL_SECRET_SENTINEL", jsonWithFreeText);
        Assert.Contains("HEALTH_SECRET_SENTINEL", jsonWithFreeText);
        Assert.DoesNotContain("ENV_SECRET_SENTINEL", jsonWithFreeText);
        Assert.DoesNotContain("\"value\"", jsonWithFreeText);
    }

    [Fact]
    public async Task SaveTemplate_NameErrors_AreVisible_AndDuplicateIsRejected()
    {
        var (client, shell) = await CreateShellAsync();
        using var temp = new TempTemplateStore();
        using var vm = new ContainerCreateViewModel(client, shell, templateStore: temp.Store);
        vm.SelectImage(CliImage(shell));
        vm.OpenTemplatePanelCommand.Execute(null);

        vm.NewTemplateName = "   ";
        vm.SaveCurrentAsTemplateCommand.Execute(null);
        Assert.Contains("请输入模板名称", vm.TemplateNameError);
        Assert.Empty(vm.Templates);

        vm.NewTemplateName = "重复模板";
        vm.SaveCurrentAsTemplateCommand.Execute(null);
        Assert.Equal("", vm.TemplateNameError);
        Assert.Single(vm.Templates);

        vm.NewTemplateName = " 重复模板 ";
        vm.SaveCurrentAsTemplateCommand.Execute(null);
        Assert.Contains("已存在", vm.TemplateNameError);
        Assert.Single(vm.Templates);

        vm.NewTemplateName = "bad/name";
        vm.SaveCurrentAsTemplateCommand.Execute(null);
        Assert.Contains("非法字符", vm.TemplateNameError);
    }

    [Fact]
    public async Task LoadTemplate_RequiresConfirmationAndEnvReentry_ThenCreatesNormally()
    {
        var (client, shell) = await CreateShellAsync();
        using var temp = new TempTemplateStore();
        var created = temp.Store.Create(NewTemplateFromShell(shell, "Web 生产"));
        Assert.True(created.Success, created.Error);
        using var vm = new ContainerCreateViewModel(client, shell, templateStore: temp.Store);
        vm.OpenTemplatePanelCommand.Execute(null);
        var template = Assert.Single(vm.Templates);
        await vm.RequestLoadTemplateAsync(template);

        // 加载后使用当前镜像对象，而不是模板中的历史快照。
        var current = CliImage(shell);
        Assert.Same(current, vm.SelectedImage);
        Assert.Equal("tpl-web", vm.ContainerName);
        Assert.Equal("18080", Assert.Single(vm.PortMappings).HostPort);
        Assert.Equal("wslcUI-net", vm.SelectedNetwork);
        Assert.Equal("data-vol", Assert.Single(vm.VolumeMappings).Source);
        Assert.Equal("0.5", vm.CpuLimit);
        Assert.Equal("256", vm.MemoryAmount);
        Assert.Equal("on-failure", vm.RestartPolicy);
        Assert.Equal("never", vm.PullPolicy);
        Assert.Equal("", vm.Command);
        Assert.Equal("", vm.CommandArgumentsText);
        Assert.Equal("", vm.Entrypoint);
        Assert.Equal("", vm.LabelsText);
        Assert.Equal("", vm.HealthCheckCommand);

        Assert.True(vm.IsTemplateConfirmationOpen);
        Assert.False(vm.CanSubmit);
        Assert.Equal(0, client.CreateCalls);
        Assert.Contains("重新输入", vm.TemplateNotice);
        Assert.Contains("模板未保存环境变量值", vm.EnvError);
        Assert.Equal(2, vm.EnvironmentVariables.Count);
        Assert.All(vm.EnvironmentVariables, e =>
        {
            Assert.Equal("", e.Value);
            Assert.True(e.RequiresValueEntry);
            Assert.False(e.ValueEntryConfirmed);
            Assert.True(e.NeedsValueAttention);
        });

        vm.ConfirmTemplateConfigurationCommand.Execute(null);
        Assert.False(vm.IsTemplateConfirmationOpen);
        Assert.False(vm.CanSubmit); // 环境变量值仍需重新输入/确认

        vm.EnvironmentVariables[0].Value = "NEW-SECRET-VALUE";
        Assert.True(vm.EnvironmentVariables[0].ValueEntryConfirmed);
        Assert.False(vm.CanSubmit);
        Assert.DoesNotContain("NEW-SECRET-VALUE", vm.PreviewText);
        Assert.Contains("TOKEN=••••••", vm.PreviewText);
        Assert.True(vm.EnvironmentVariables[1].CanConfirmEmptyValue); // 空值需显式确认
        vm.EnvironmentVariables[1].ConfirmEmptyValueCommand.Execute(null);
        Assert.True(vm.EnvironmentVariables[1].ValueEntryConfirmed);
        Assert.True(vm.CanSubmit, vm.ValidationSummary + "\n" + vm.EnvError);

        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        await vm.CreateAndStartCommand.ExecuteAsync(null);
        Assert.Equal(1, client.CreateCalls);
        Assert.Equal(1, closed);
        Assert.Equal("tpl-web", shell.SelectedContainer?.Name);
        Assert.True(shell.SelectedContainer?.IsRunning);
    }

    [Fact]
    public async Task LoadTemplate_WithUnsavedForm_AsksReplaceOrCancel_WithoutOverwriting()
    {
        var (client, shell) = await CreateShellAsync();
        using var temp = new TempTemplateStore();
        var created = temp.Store.Create(NewTemplateFromShell(shell, "目标模板"));
        Assert.True(created.Success, created.Error);
        using var vm = new ContainerCreateViewModel(client, shell, templateStore: temp.Store);
        vm.SelectImage(CliImage(shell));
        vm.ContainerName = "draft-unsaved";
        Assert.True(vm.CanSubmit, vm.ValidationSummary);

        vm.OpenTemplatePanelCommand.Execute(null);
        await vm.RequestLoadTemplateAsync(Assert.Single(vm.Templates));
        Assert.True(vm.IsLoadReplaceConfirmOpen);
        Assert.Equal("draft-unsaved", vm.ContainerName);
        Assert.Equal(0, client.CreateCalls);

        vm.CancelReplaceAndLoadCommand.Execute(null);
        Assert.False(vm.IsLoadReplaceConfirmOpen);
        Assert.Equal("draft-unsaved", vm.ContainerName);
        Assert.False(vm.IsTemplateConfirmationOpen);

        await vm.RequestLoadTemplateAsync(Assert.Single(vm.Templates));
        Assert.True(vm.IsLoadReplaceConfirmOpen);
        await vm.ConfirmReplaceAndLoadCommand.ExecuteAsync(null);
        Assert.False(vm.IsLoadReplaceConfirmOpen);
        Assert.Equal("tpl-web", vm.ContainerName);
        Assert.True(vm.IsTemplateConfirmationOpen);
        Assert.False(vm.CanSubmit);
        Assert.Equal(0, client.CreateCalls);
    }

    [Fact]
    public async Task LoadedTemplate_InvalidNameNetworkPath_ShowsErrors_ThenCanBeFixedAndCreated()
    {
        var (client, shell) = await CreateShellAsync();
        using var temp = new TempTemplateStore();
        var template = NewTemplateFromShell(shell, "待修复模板");
        template.ContainerName = "web"; // 已存在
        template.Network = "missing-network";
        template.VolumeMappings = new()
        {
            new()
            {
                Kind = ContainerVolumeMapping.BindKind,
                Source = Path.Combine(temp.DirectoryPath, "missing-host-dir"),
                Target = "/app",
            },
        };
        template.EnvironmentKeys = new();
        Assert.True(temp.Store.Create(template).Success);
        using var vm = new ContainerCreateViewModel(client, shell, templateStore: temp.Store);
        vm.OpenTemplatePanelCommand.Execute(null);
        await vm.RequestLoadTemplateAsync(Assert.Single(vm.Templates));

        Assert.False(vm.CanSubmit);
        Assert.Contains("已存在", vm.NameError);
        Assert.Contains("不存在", vm.NetworkError);
        Assert.Contains("本地目录不存在", vm.MountError);
        Assert.Contains("missing-network", vm.NetworkError);

        vm.ConfirmTemplateConfigurationCommand.Execute(null);
        Assert.False(vm.CanSubmit);
        vm.ContainerName = "tpl-fixed";
        vm.SelectedNetwork = "wslcUI-net";
        vm.VolumeMappings.Clear();
        Assert.True(vm.CanSubmit, vm.ValidationSummary);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        await vm.CreateOnlyCommand.ExecuteAsync(null);
        Assert.Equal(1, client.CreateCalls);
        Assert.Equal(1, closed);
        Assert.Equal("tpl-fixed", shell.SelectedContainer?.Name);
        Assert.True(shell.SelectedContainer?.IsStopped);
    }

    [Fact]
    public async Task ImageQueryFailure_IsNotTreatedAsMissing_AndRefreshCanRecover()
    {
        var inner = new FakeWslcClient();
        var client = DispatchProxy.Create<IWslcClient, TemplateFaultProxy>();
        var proxy = (TemplateFaultProxy)(object)client;
        proxy.Inner = inner;
        using var shell = new MainViewModel(client);
        await shell.RefreshCommand.ExecuteAsync(null);
        using var temp = new TempTemplateStore();
        var template = NewTemplateFromShell(shell, "镜像查询失败模板");
        template.EnvironmentKeys = new();
        Assert.True(temp.Store.Create(template).Success);
        using var vm = new ContainerCreateViewModel(client, shell, templateStore: temp.Store);
        vm.OpenTemplatePanelCommand.Execute(null);
        proxy.FailImages = true;
        await vm.RequestLoadTemplateAsync(Assert.Single(vm.Templates));

        Assert.Null(vm.SelectedImage);
        Assert.Contains("无法查询当前镜像来源", vm.ImageError);
        Assert.Contains("不能把查询失败当作镜像不存在", vm.ImageError);
        Assert.DoesNotContain("未找到模板引用的镜像", vm.ImageError);
        Assert.False(vm.CanSubmit);
        Assert.Equal(0, proxy.CreateCalls);

        proxy.FailImages = false;
        await vm.RefreshResourcesCommand.ExecuteAsync(null);
        Assert.Equal("", vm.ImageError);
        Assert.NotNull(vm.SelectedImage);
        vm.ConfirmTemplateConfigurationCommand.Execute(null);
        Assert.True(vm.CanSubmit, vm.ValidationSummary + "\n" + vm.ImageError);
    }

    [Fact]
    public async Task SameReferenceReplacedImage_RequiresReselect_AndUsesCurrentIdentityOnCreate()
    {
        var (client, shell) = await CreateShellAsync();
        using var temp = new TempTemplateStore();
        var template = NewTemplateFromShell(shell, "镜像变化模板");
        template.EnvironmentKeys = new();
        Assert.True(temp.Store.Create(template).Success);
        using var vm = new ContainerCreateViewModel(client, shell, templateStore: temp.Store);
        vm.OpenTemplatePanelCommand.Execute(null);

        var oldImage = CliImage(shell);
        await client.DeleteImageAsync(oldImage);
        await client.PullImageAsync(oldImage.Reference);
        await shell.RefreshCommand.ExecuteAsync(null);
        var newImage = CliImage(shell);
        Assert.NotEqual(oldImage.Id, newImage.Id);

        await vm.RequestLoadTemplateAsync(Assert.Single(vm.Templates));
        Assert.Null(vm.SelectedImage);
        Assert.Contains("不一致", vm.ImageError);
        Assert.Contains("重新选择", vm.ImageError);
        Assert.False(vm.CanSubmit);
        Assert.Equal(0, client.CreateCalls);

        vm.SelectImage(newImage);
        Assert.Equal("", vm.ImageError);
        vm.ConfirmTemplateConfigurationCommand.Execute(null);
        Assert.True(vm.CanSubmit, vm.ValidationSummary + "\n" + vm.ImageError);
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        await vm.CreateOnlyCommand.ExecuteAsync(null);
        Assert.Equal(1, client.CreateCalls);
        Assert.Equal(1, closed);
        Assert.Equal("tpl-web", shell.SelectedContainer?.Name);
    }

    [Fact]
    public async Task SdkOnlySameReference_IsSourceUnavailable_AndDoesNotCreate()
    {
        var (client, shell) = await CreateShellAsync();
        using var temp = new TempTemplateStore();
        var template = NewTemplateFromShell(shell, "仅 SDK 镜像模板");
        template.EnvironmentKeys = new();
        template.Image = new ContainerTemplateImageSnapshot
        {
            Reference = "legacy-sdk:dev",
            Repository = "legacy-sdk",
            Tag = "dev",
            SourceKind = ImageSourceKind.CliDefaultSession,
            Session = "default",
        };
        Assert.True(temp.Store.Create(template).Success);
        using var vm = new ContainerCreateViewModel(client, shell, templateStore: temp.Store);
        vm.OpenTemplatePanelCommand.Execute(null);
        await vm.RequestLoadTemplateAsync(Assert.Single(vm.Templates));

        Assert.Null(vm.SelectedImage);
        Assert.Contains("SDK", vm.ImageError);
        Assert.False(vm.CanSubmit);
        Assert.Equal(0, client.CreateCalls);
    }

    [Fact]
    public async Task TemplateOldId_IsNotAuthorization_BackendRechecksIdentityBeforeCreate()
    {
        var (client, shell) = await CreateShellAsync();
        using var temp = new TempTemplateStore();
        var template = NewTemplateFromShell(shell, "旧身份不可授权模板");
        template.EnvironmentKeys = new();
        Assert.True(temp.Store.Create(template).Success);
        using var vm = new ContainerCreateViewModel(client, shell, templateStore: temp.Store);
        vm.OpenTemplatePanelCommand.Execute(null);
        await vm.RequestLoadTemplateAsync(Assert.Single(vm.Templates));
        vm.ConfirmTemplateConfigurationCommand.Execute(null);
        Assert.True(vm.CanSubmit);

        var oldImage = vm.SelectedImage!;
        await client.DeleteImageAsync(oldImage);
        await client.PullImageAsync(oldImage.Reference);
        // 不刷新表单：提交时后端仍须重新严格复验当前镜像身份。
        var closed = 0;
        vm.CloseRequested += (_, _) => closed++;
        await vm.CreateOnlyCommand.ExecuteAsync(null);
        Assert.Equal(1, client.CreateCalls);
        Assert.Equal(0, closed);
        Assert.Contains("镜像身份已变化或不存在", vm.OperationMessage);
        Assert.DoesNotContain(await client.ListContainersAsync(), c => c.Name == "tpl-web");
    }

    [Fact]
    public async Task UncertainCanceledOutcome_BlocksImmediateRetry_EvenAfterResourceRefresh()
    {
        var inner = new FakeWslcClient();
        var client = DispatchProxy.Create<IWslcClient, TemplateFaultProxy>();
        var proxy = (TemplateFaultProxy)(object)client;
        proxy.Inner = inner;
        using var shell = new MainViewModel(client);
        await shell.RefreshCommand.ExecuteAsync(null);
        using var temp = new TempTemplateStore();
        var template = NewTemplateFromShell(shell, "取消结果待确认模板");
        template.EnvironmentKeys = new();
        Assert.True(temp.Store.Create(template).Success);
        using var vm = new ContainerCreateViewModel(client, shell, templateStore: temp.Store);
        vm.OpenTemplatePanelCommand.Execute(null);
        await vm.RequestLoadTemplateAsync(Assert.Single(vm.Templates));
        vm.ConfirmTemplateConfigurationCommand.Execute(null);
        Assert.True(vm.CanSubmit);

        proxy.CreateResultOverride = new ContainerCreateResult
        {
            Outcome = ContainerCreateOutcome.Canceled,
            Created = false,
            RequiresReconciliation = true,
            ImageReference = "nginx:latest",
            Message = "已请求取消，但无法查询最终容器状态；结果待确认，请刷新列表核实，不要重复提交。",
        };
        await vm.CreateOnlyCommand.ExecuteAsync(null);
        Assert.Equal(1, proxy.CreateCalls);
        Assert.False(vm.CanSubmit);
        Assert.Contains("结果待确认", vm.OperationMessage);
        Assert.False(shell.IsBusy);

        // 刷新资源不得解除“结果待确认”的提交锁。
        await vm.RefreshResourcesCommand.ExecuteAsync(null);
        Assert.False(vm.CanSubmit);
        // 用户明确修改表单后才允许再次提交。
        vm.ContainerName = "tpl-web-edited";
        Assert.True(vm.CanSubmit, vm.ValidationSummary);
        Assert.Equal(0, inner.CreateCalls);
    }
}
