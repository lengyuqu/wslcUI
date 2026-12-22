using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class ContainerCommandBuilderTests
{
    private static ContainerCreateOptions Minimal(string image = "nginx:latest") =>
        new() { ImageReference = image, ImageIdentity = ImageIdentity.ManualCli(image) };

    [Fact]
    public void MinimalCreate_AndRun_UseExactExpectedArgv()
    {
        var options = Minimal();
        var create = ContainerCommandBuilder.Build(options, run: false);
        Assert.Equal(new[] { "create", "nginx:latest" }, create.Arguments);
        var run = ContainerCommandBuilder.Build(options, run: true);
        Assert.Equal(new[] { "run", "-d", "nginx:latest" }, run.Arguments);
        Assert.DoesNotContain(create.Arguments, a => a is "--rm" or "--restart" or "--pull");
    }

    [Fact]
    public void Preview_UsesCidFilePlaceholder_AndActualPlanUsesSuppliedPath()
    {
        var preview = ContainerCommandBuilder.BuildPreview(Minimal(), run: true);
        Assert.Contains("--cidfile", preview.Arguments);
        Assert.Equal(ContainerCommandBuilder.CidFilePreviewPlaceholder,
            preview.Arguments[Array.IndexOf(preview.Arguments.ToArray(), "--cidfile") + 1]);
        var actual = ContainerCommandBuilder.Build(Minimal(), run: true, cidFilePath: @"C:\temp\unique.cid");
        Assert.Equal(@"C:\temp\unique.cid", actual.Arguments[Array.IndexOf(actual.Arguments.ToArray(), "--cidfile") + 1]);
    }

    [Fact]
    public void MultiplePorts_SupportHostAddressTcpUdpAndRandomHostPort()
    {
        var options = Minimal();
        options.PortMappings = new()
        {
            new() { HostAddress = "127.0.0.1", HostPort = "8080", ContainerPort = "80", Protocol = "tcp" },
            new() { HostAddress = "127.0.0.1", HostPort = "8443", ContainerPort = "443", Protocol = "tcp" },
            new() { HostAddress = "127.0.0.1", HostPort = "", ContainerPort = "53", Protocol = "udp" },
            new() { HostAddress = "", HostPort = "9000", ContainerPort = "9000", Protocol = "tcp" },
        };
        var plan = ContainerCommandBuilder.Build(options, false);
        var ports = GetOptionValues(plan.Arguments, "-p");
        Assert.Equal(new[] { "127.0.0.1:8080:80/tcp", "127.0.0.1:8443:443/tcp", "127.0.0.1::53/udp", "9000:9000/tcp" }, ports);
    }

    [Fact]
    public void MultipleMounts_KeepWindowsDriveChineseSpacesAndReadOnlyAsSingleArguments()
    {
        var options = Minimal();
        options.VolumeMappings = new()
        {
            new() { Kind = "volume", Source = "mysql-data", Target = "/var/lib/mysql", ReadOnly = false },
            new() { Kind = "bind", Source = @"D:\项目 数据\web", Target = "/app", ReadOnly = true },
        };
        var plan = ContainerCommandBuilder.Build(options, false);
        var mounts = GetOptionValues(plan.Arguments, "--mount");
        Assert.Equal(new[]
        {
            "type=volume,source=mysql-data,target=/var/lib/mysql",
            @"type=bind,source=D:\项目 数据\web,target=/app,readonly",
        }, mounts);
        Assert.Equal(2, mounts.Count);
    }

    [Fact]
    public void Environment_PreservesEqualsAndEmptyValues_RedactsSensitivePreviewOnly()
    {
        var options = Minimal();
        options.EnvironmentVariables = new()
        {
            new() { Key = "TOKEN", Value = "abc=def=ghi", IsSensitive = true },
            new() { Key = "EMPTY", Value = "", IsSensitive = false },
            new() { Key = "SPACED", Value = "  a b  ", IsSensitive = false },
        };
        var plan = ContainerCommandBuilder.Build(options, false);
        var env = GetOptionValues(plan.Arguments, "-e");
        Assert.Equal(new[] { "TOKEN=abc=def=ghi", "EMPTY=", "SPACED=  a b  " }, env);
        Assert.True(plan.IsRedacted);
        Assert.Equal(new[] { "TOKEN", "EMPTY", "SPACED" }, plan.RedactedEnvironmentKeys);
        Assert.DoesNotContain("abc=def=ghi", plan.PreviewText);
        Assert.DoesNotContain("a b", plan.PreviewText);
        Assert.Contains("TOKEN=••••••", plan.PreviewText);
        Assert.Contains("SPACED=••••••", plan.PreviewText);
        Assert.Contains("已脱敏", plan.PreviewText);
    }

    [Fact]
    public void Labels_RepeatedOptions_AndEntrypointCommandArgumentsStaySeparate()
    {
        var options = Minimal("localhost:5000/team/app:v1");
        options.Entrypoint = "/bin/custom-entry";
        options.Command = "/usr/bin/tool";
        options.CommandArguments = new List<string> { "--flag", "value with space", "中文'引号", "a=b" };
        options.Labels = new List<string> { "com.example.role=web", "com.example.note=中文 值" };
        var plan = ContainerCommandBuilder.Build(options, false);
        var imageIndex = plan.Arguments.ToList().IndexOf("localhost:5000/team/app:v1");
        Assert.True(imageIndex > 0);
        Assert.Equal("/usr/bin/tool", plan.Arguments[imageIndex + 1]);
        Assert.Equal(new[] { "--flag", "value with space", "中文'引号", "a=b" }, plan.Arguments.Skip(imageIndex + 2));
        Assert.DoesNotContain("/bin/sh", plan.Arguments);
        Assert.Equal(2, GetOptionValues(plan.Arguments, "-l").Count);
        Assert.Equal("/bin/custom-entry", GetOptionValues(plan.Arguments, "--entrypoint").Single());
    }

    [Fact]
    public void ResourcesRestartPullHealthAndTmpfs_AreEmittedOnlyWhenEnabled()
    {
        var options = Minimal();
        options.CpuLimit = "0.5";
        options.MemoryLimit = "512M";
        options.ShmSize = "64M";
        options.GpuDevices = "all";
        options.RestartPolicy = ContainerRestartPolicy.OnFailure;
        options.RestartMaxRetries = "3";
        options.StopTimeout = "10";
        options.AutoRemove = true;
        options.PullPolicy = ContainerPullPolicy.Never;
        options.DnsServers = new() { "1.1.1.1", "8.8.8.8" };
        options.TmpfsMounts = new() { "/run", "/tmp" };
        options.HealthCheckCommand = "curl -f http://localhost/ || exit 1";
        options.HealthInterval = "30s";
        options.HealthTimeout = "5s";
        options.HealthRetries = "3";
        options.HealthStartPeriod = "10s";
        var plan = ContainerCommandBuilder.Build(options, true);
        Assert.Equal("0.5", GetOptionValues(plan.Arguments, "--cpus").Single());
        Assert.Equal("512M", GetOptionValues(plan.Arguments, "--memory").Single());
        Assert.Equal("64M", GetOptionValues(plan.Arguments, "--shm-size").Single());
        Assert.Equal("all", GetOptionValues(plan.Arguments, "--gpus").Single());
        Assert.Equal("on-failure:3", GetOptionValues(plan.Arguments, "--restart").Single());
        Assert.Equal("10", GetOptionValues(plan.Arguments, "--stop-timeout").Single());
        Assert.Contains("--rm", plan.Arguments);
        Assert.Equal("never", GetOptionValues(plan.Arguments, "--pull").Single());
        Assert.Equal(new[] { "1.1.1.1", "8.8.8.8" }, GetOptionValues(plan.Arguments, "--dns"));
        Assert.Equal(new[] { "/run", "/tmp" }, GetOptionValues(plan.Arguments, "--tmpfs"));
        Assert.Equal("curl -f http://localhost/ || exit 1", GetOptionValues(plan.Arguments, "--health-cmd").Single());
        Assert.Equal("30s", GetOptionValues(plan.Arguments, "--health-interval").Single());
        Assert.Equal("5s", GetOptionValues(plan.Arguments, "--health-timeout").Single());
        Assert.Equal("3", GetOptionValues(plan.Arguments, "--health-retries").Single());
        Assert.Equal("10s", GetOptionValues(plan.Arguments, "--health-start-period").Single());
    }

    [Fact]
    public void DisabledHealthCheck_OnlyEmitsNoHealthcheck()
    {
        var options = Minimal();
        options.DisableHealthCheck = true;
        var plan = ContainerCommandBuilder.Build(options, false);
        Assert.Contains("--no-healthcheck", plan.Arguments);
        Assert.DoesNotContain("--health-cmd", plan.Arguments);
        Assert.DoesNotContain("--health-interval", plan.Arguments);
    }

    [Fact]
    public void PowerShellPreview_QuotesSpacesQuotesAndNewlines()
    {
        Assert.Equal("nginx:latest", ContainerCommandPreview.QuotePowerShell("nginx:latest"));
        Assert.Equal("'hello world'", ContainerCommandPreview.QuotePowerShell("hello world"));
        Assert.Equal("'a''b'", ContainerCommandPreview.QuotePowerShell("a'b"));
        Assert.Equal("'line1`nline2'", ContainerCommandPreview.QuotePowerShell("line1\nline2"));
        Assert.Contains("'value with space'", ContainerCommandPreview.Format(new[] { "run", "value with space" }));
    }

    [Fact]
    public void FreeText_IsHiddenInPreviewByDefault_AndOnlyShownOnExplicitChoice_WhileArgumentsStayExact()
    {
        var options = Minimal();
        options.Entrypoint = "/bin/entry-secret";
        options.Command = "/usr/bin/cmd-secret";
        options.CommandArguments = new List<string> { "arg-secret", "--flag" };
        options.Labels = new List<string> { "label=label-secret" };
        options.HealthCheckCommand = "curl health-secret";
        options.EnvironmentVariables = new()
        {
            new() { Key = "TOKEN", Value = "env-secret", IsSensitive = false },
        };

        var hidden = ContainerCommandBuilder.BuildPreview(options, run: true);
        Assert.True(hidden.IsRedacted);
        Assert.True(hidden.RedactedFreeText);
        foreach (var secret in new[] { "entry-secret", "cmd-secret", "arg-secret", "label-secret", "health-secret", "env-secret" })
            Assert.DoesNotContain(secret, hidden.PreviewText);
        Assert.Contains("••••••", hidden.PreviewText);
        Assert.Contains("/bin/entry-secret", hidden.Arguments);
        Assert.Contains("/usr/bin/cmd-secret", hidden.Arguments);
        Assert.Contains("arg-secret", hidden.Arguments);
        Assert.Contains("label=label-secret", hidden.Arguments);
        Assert.Contains("curl health-secret", hidden.Arguments);

        var shown = ContainerCommandBuilder.BuildPreview(options, run: true, includeFreeTextInPreview: true);
        Assert.True(shown.IsRedacted); // 环境变量值仍隐藏
        Assert.False(shown.RedactedFreeText);
        Assert.Contains("entry-secret", shown.PreviewText);
        Assert.Contains("cmd-secret", shown.PreviewText);
        Assert.Contains("label-secret", shown.PreviewText);
        Assert.Contains("health-secret", shown.PreviewText);
        Assert.DoesNotContain("env-secret", shown.PreviewText);
        Assert.Contains("TOKEN=••••••", shown.PreviewText);
    }

    [Fact]
    public void EmptyImage_IsRejectedByBuilder()
    {
        Assert.Throws<ArgumentException>(() => ContainerCommandBuilder.Build(new ContainerCreateOptions(), false));
    }

    private static List<string> GetOptionValues(IReadOnlyList<string> args, string option)
    {
        var result = new List<string>();
        for (var i = 0; i + 1 < args.Count; i++)
            if (args[i] == option) result.Add(args[i + 1]);
        return result;
    }
}
