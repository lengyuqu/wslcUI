using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class ContainerOptionsValidatorTests
{
    private static ContainerCreateOptions Valid(string image = "nginx:latest") => new()
    {
        ImageReference = image,
        ImageIdentity = new ImageIdentity(ImageSourceKind.CliDefaultSession, "default",
            new string('a', 64), "sha256:" + new string('1', 64), "nginx", "latest", image),
    };

    private static ContainerValidationResult Validate(
        ContainerCreateOptions options,
        IReadOnlyCollection<string>? names = null,
        IReadOnlyCollection<string>? networks = null,
        IReadOnlyCollection<string>? volumes = null,
        IReadOnlyCollection<int>? occupied = null) =>
        ContainerOptionsValidator.Validate(options, names, networks, volumes, occupied);

    [Fact]
    public void MinimalValidOptions_HaveNoErrors()
    {
        var result = Validate(Valid());
        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void SdkImageSource_IsRejectedWithGuidance()
    {
        var options = Valid();
        options.ImageIdentity = options.ImageIdentity! with { SourceKind = ImageSourceKind.SdkSession, Session = "wslcUI" };
        var result = Validate(options);
        Assert.False(result.IsValid);
        Assert.Contains("SDK", result.ErrorsFor("Image"));
    }

    [Fact]
    public void InvalidAndDuplicateContainerNames_AreRejected()
    {
        var options = Valid();
        options.ContainerName = "bad name!";
        Assert.Contains("容器名称", Validate(options).ErrorsFor("Name"));
        options.ContainerName = "web";
        Assert.Contains("已存在", Validate(options, names: new[] { "web" }).ErrorsFor("Name"));
    }

    [Fact]
    public void PortValidation_RangeConflictAndProtocolSeparation()
    {
        var options = Valid();
        options.PortMappings = new() { new() { HostAddress = "127.0.0.1", HostPort = "70000", ContainerPort = "80", Protocol = "tcp" } };
        Assert.False(Validate(options).IsValid);

        options.PortMappings = new()
        {
            new() { HostAddress = "127.0.0.1", HostPort = "8080", ContainerPort = "80", Protocol = "tcp" },
            new() { HostAddress = "127.0.0.1", HostPort = "8080", ContainerPort = "81", Protocol = "tcp" },
        };
        Assert.Contains("重复使用", Validate(options).ErrorsFor("Ports"));

        options.PortMappings = new()
        {
            new() { HostAddress = "127.0.0.1", HostPort = "8080", ContainerPort = "80", Protocol = "tcp" },
            new() { HostAddress = "127.0.0.1", HostPort = "8080", ContainerPort = "80", Protocol = "udp" },
        };
        Assert.True(Validate(options).IsValid);

        options.PortMappings = new() { new() { HostAddress = "0.0.0.0", HostPort = "8080", ContainerPort = "80", Protocol = "tcp" } };
        var exposed = Validate(options);
        Assert.True(exposed.IsValid);
        Assert.Contains("所有网卡", exposed.WarningsFor("Ports"));

        var occupied = Validate(options, occupied: new[] { 8080 });
        Assert.Contains("可能被占用", occupied.WarningsFor("Ports"));
    }

    [Fact]
    public void NetworkAndStaticIpValidation()
    {
        var options = Valid();
        options.Network = "missing-net";
        Assert.Contains("不存在", Validate(options, networks: new[] { "bridge" }).ErrorsFor("Network"));
        options.Network = "bridge";
        options.StaticIPv4 = "999.1.1.1";
        Assert.Contains("IPv4", Validate(options, networks: new[] { "bridge" }).ErrorsFor("StaticIPv4"));
        options.StaticIPv4 = "172.18.0.10";
        Assert.True(Validate(options, networks: new[] { "bridge" }).IsValid);
    }

    [Fact]
    public void MountValidation_DuplicateTargetInvalidPathAndReadOnlyValid()
    {
        var temp = Path.Combine(Path.GetTempPath(), "wslcui-validator-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var options = Valid();
            options.VolumeMappings = new()
            {
                new() { Kind = "bind", Source = temp, Target = "/app", ReadOnly = true },
                new() { Kind = "bind", Source = temp, Target = "/app", ReadOnly = false },
            };
            Assert.Contains("重复", Validate(options).ErrorsFor("Mounts"));

            options.VolumeMappings = new() { new() { Kind = "bind", Source = temp, Target = "relative/path", ReadOnly = false } };
            Assert.Contains("Linux 绝对路径", Validate(options).ErrorsFor("Mounts"));

            options.VolumeMappings = new() { new() { Kind = "volume", Source = "missing-vol", Target = "/data", ReadOnly = false } };
            var missing = Validate(options, volumes: new[] { "data-vol" });
            Assert.True(missing.IsValid);
            Assert.Contains("不会自动创建", missing.WarningsFor("Mounts"));

            options.VolumeMappings = new() { new() { Kind = "bind", Source = temp, Target = "/app", ReadOnly = true } };
            Assert.True(Validate(options).IsValid);
        }
        finally { Directory.Delete(temp, recursive: true); }
    }

    [Fact]
    public void EnvironmentAndLabelValidation()
    {
        var options = Valid();
        options.EnvironmentVariables = new()
        {
            new() { Key = "1BAD", Value = "x" },
            new() { Key = "GOOD", Value = "a=b" },
            new() { Key = "GOOD", Value = "again" },
            new() { Key = "EMPTY", Value = "" },
        };
        var errors = Validate(options).ErrorsFor("Environment");
        Assert.Contains("无效", errors);
        Assert.Contains("重复", errors);

        options.EnvironmentVariables = new();
        options.Labels = new List<string> { "not-a-label" };
        Assert.False(Validate(options).IsValid);
        Assert.Contains("KEY=VALUE", Validate(options).ErrorsFor("Labels"));
    }

    [Fact]
    public void ResourceLimits_RejectInvalidCpuMemoryShmAndDns()
    {
        var options = Valid();
        options.CpuLimit = "0";
        options.MemoryLimit = "abc";
        options.ShmSize = "0M";
        options.DnsServers = new() { "not-ip" };
        var result = Validate(options);
        Assert.False(result.IsValid);
        Assert.Contains("CPU", result.ErrorsFor("CpuLimit"));
        Assert.Contains("内存", result.ErrorsFor("MemoryLimit"));
        Assert.Contains("共享内存", result.ErrorsFor("ShmSize"));
        Assert.Contains("DNS", result.ErrorsFor("Dns"));

        options.CpuLimit = "0.5";
        options.MemoryLimit = "512M";
        options.ShmSize = "64M";
        options.DnsServers = new() { "1.1.1.1" };
        Assert.True(Validate(options).IsValid);
    }

    [Fact]
    public void AutoRemoveAndRestartPolicyConflict_IsRejected()
    {
        var options = Valid();
        options.AutoRemove = true;
        options.RestartPolicy = ContainerRestartPolicy.Always;
        Assert.Contains("不能同时启用", Validate(options).ErrorsFor("AutoRemove"));
        options.RestartPolicy = ContainerRestartPolicy.No;
        var result = Validate(options);
        Assert.True(result.IsValid);
        Assert.Contains("自动删除", result.WarningsFor("AutoRemove"));
    }

    [Fact]
    public void HealthCheckValidation_RequiresCommandAndValidDurations()
    {
        var options = Valid();
        options.HealthInterval = "30s";
        Assert.Contains("先填写健康检查命令", Validate(options).ErrorsFor("Health"));
        options.HealthCheckCommand = "true";
        options.HealthInterval = "30x";
        options.HealthRetries = "0";
        var errors = Validate(options).ErrorsFor("Health");
        Assert.Contains("间隔", errors);
        Assert.Contains("重试次数", errors);
        options.HealthInterval = "1m30s";
        options.HealthTimeout = "5s";
        options.HealthRetries = "3";
        options.HealthStartPeriod = "10s";
        Assert.True(Validate(options).IsValid);
        options.DisableHealthCheck = true;
        Assert.False(Validate(options).IsValid);
    }

    [Fact]
    public void ManualImageReference_IsAllowedWithWarning()
    {
        var options = new ContainerCreateOptions { ImageReference = "nginx:latest" };
        var result = Validate(options);
        Assert.True(result.IsValid);
        Assert.Contains("尚未与本地镜像列表核对", result.WarningsFor("Image"));
    }
}
