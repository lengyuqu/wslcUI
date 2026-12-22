using System.Text.Json;
using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

/// <summary>
/// v1.9.0 inspect 诊断解析测试。除 Mounts 外的新字段均为**合成兼容性夹具**，
/// 尚未在真实 wslc 3.1.0 容器上逐项验证；测试证明解析器按白名单容错且不泄露敏感字段。
/// </summary>
public class ContainerInspectDiagnosticsTests
{
    private const string FullHealthyJson = """
        [
          {
            "Id": "0f1e2d3c4b5a6789abcdef0123456789abcdef0123456789abcdef0123456789",
            "Name": "/web",
            "RestartCount": 0,
            "State": {
              "Status": "running",
              "Running": true,
              "ExitCode": 0,
              "StartedAt": "2026-12-22T09:00:00+08:00",
              "FinishedAt": "0001-01-01T00:00:00Z",
              "Health": {"Status":"healthy","FailingStreak":0,"Log":[{"Start":"2026-12-22T10:01:00+08:00","End":"2026-12-22T10:01:02+08:00","ExitCode":0,"Output":"HEALTH_OUTPUT_SENTINEL"}]},
              "Error": "ERROR_SECRET_SENTINEL"
            },
            "Config": {
              "Image": "nginx:latest",
              "Env": ["TOKEN=TOKEN_SECRET_SENTINEL"],
              "Cmd": ["sh", "-c", "CMD_SECRET_SENTINEL"],
              "Labels": {"secret": "LABEL_SECRET_SENTINEL"},
              "Healthcheck": {"Test":["CMD-SHELL","curl HEALTH_COMMAND_SECRET_SENTINEL"],"Interval":30000000000}
            },
            "NetworkSettings": {
              "Networks": {"bridge": {"IPAddress":"172.18.0.2","Gateway":"172.18.0.1"}},
              "Ports": {"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"8080"}],"443/tcp":null}
            },
            "HostConfig": {
              "Memory": 536870912,
              "NanoCpus": 1500000000,
              "CpusetCpus": "0-1",
              "ShmSize": 67108864,
              "PidsLimit": 256,
              "NetworkMode": "bridge",
              "RestartPolicy": {"Name":"on-failure","MaximumRetryCount":3}
            },
            "Mounts": [
              {"Type":"volume","Name":"web-data","Source":"web-data","Destination":"/usr/share/nginx/html","ReadWrite":true},
              {"Type":"bind","Name":"","Source":"/host/PRIVATE_PATH_SENTINEL/cfg","Destination":"/etc/nginx/conf.d","ReadWrite":false}
            ],
            "UnknownFutureField": {"nested": true}
          }
        ]
        """;

    [Fact]
    public void ParsesFullKnownShape_AndSingleObjectRootEquivalently()
    {
        var array = WslcCli.ParseContainerInspectDetails(FullHealthyJson);
        var single = WslcCli.ParseContainerInspectDetails(FullHealthyJson.Trim().TrimStart('[').TrimEnd(']').Trim());
        foreach (var snapshot in new[] { array, single })
        {
            var d = snapshot.Diagnostics;
            Assert.Equal("0f1e2d3c4b5a6789abcdef0123456789abcdef0123456789abcdef0123456789", d.InspectId);
            Assert.Equal("web", d.InspectName);
            Assert.True(d.IsRunning);
            Assert.Equal("running", d.StateStatus);
            Assert.Equal(DiagnosticFieldAvailability.Available, d.ExitCodeAvailability);
            Assert.Equal(0, d.ExitCode);
            Assert.Equal(DiagnosticFieldAvailability.Available, d.StartedAtAvailability);
            Assert.Equal(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.FromHours(8)), d.StartedAt);
            Assert.Equal(DiagnosticFieldAvailability.Unavailable, d.FinishedAtAvailability);
            Assert.Equal(DiagnosticFieldAvailability.Available, d.RestartCountAvailability);
            Assert.Equal(0, d.RestartCount);
            Assert.Equal(ContainerHealthStatus.Healthy, d.HealthStatus);
            Assert.Equal(0, d.LastHealthExitCode);
            Assert.Equal(0, d.HealthFailingStreak);
            Assert.Equal(new DateTimeOffset(2026, 12, 22, 10, 1, 2, TimeSpan.FromHours(8)), d.LastHealthCheckedAt);
            Assert.Equal("nginx:latest", d.Image);
            Assert.True(d.NetworksAvailable);
            var net = Assert.Single(d.Networks);
            Assert.Equal("bridge", net.Name);
            Assert.Equal("172.18.0.2", net.IpAddress);
            Assert.True(d.PortsAvailable);
            Assert.Equal(2, d.Ports.Count);
            Assert.Contains(d.Ports, p => p.Display == "127.0.0.1:8080 → 80/tcp");
            Assert.Contains(d.Ports, p => p.Display == "443/tcp（未发布到宿主）");
            Assert.True(d.MountsAvailable);
            Assert.Equal(2, d.Mounts.Count);
            Assert.Equal(2, d.MountSummaries.Count);
            Assert.Contains(d.MountSummaries, s => s.Contains("卷 web-data") && s.Contains("/usr/share/nginx/html"));
            Assert.Contains(d.MountSummaries, s => s.Contains("/etc/nginx/conf.d") && s.Contains("宿主路径已隐藏"));
            Assert.True(d.ResourceConfigAvailable);
            Assert.Contains(d.ResourceLimitLines, l => l.Contains("内存限制：512 MiB"));
            Assert.Contains(d.ResourceLimitLines, l => l.Contains("CPU 限制：1.5 核"));
            Assert.Contains(d.ResourceLimitLines, l => l.Contains("共享内存：64 MiB"));
            Assert.Contains(d.ResourceLimitLines, l => l.Contains("PID 上限：256"));
            Assert.Contains(d.ResourceLimitLines, l => l.Contains("重启策略：失败时重启（最多 3 次）"));
            Assert.Empty(d.MissingFields);
            Assert.Empty(d.InvalidFields);
            Assert.Equal(ContainerDiagnosticsState.Success, d.ParsedState);
        }
    }

    [Fact]
    public void SingleObjectRoot_IsSupportedByLegacyMountParser()
    {
        const string json = """
            {"Name":"x","Mounts":[{"Destination":"/data","Name":"v","Source":"v","Type":"volume","ReadWrite":true}]}
            """;
        var mounts = WslcCli.ParseContainerInspect(json);
        var m = Assert.Single(mounts);
        Assert.Equal("v", m.Name);
        Assert.Equal("/data", m.Destination);
        Assert.Equal("v → /data", m.Display);
    }

    [Fact]
    public void MissingNullWrongTypesAndUnknownFields_DoNotThrowAndAreReported()
    {
        const string json = """
            {
              "State": null,
              "Config": "broken",
              "HostConfig": [],
              "NetworkSettings": {"Networks": 123, "Ports": "broken"},
              "Mounts": "broken",
              "RestartCount": "not-a-number",
              "UnknownField": {"secret": "UNKNOWN_SECRET_SENTINEL"}
            }
            """;
        var snapshot = WslcCli.ParseContainerInspectDetails(json);
        var d = snapshot.Diagnostics;
        Assert.Equal(ContainerDiagnosticsState.Partial, d.ParsedState);
        Assert.False(d.MountsAvailable);
        Assert.Contains("Mounts", d.InvalidFields);
        Assert.Contains("State", d.MissingFields);
        Assert.Contains("Config", d.InvalidFields);
        Assert.Contains("HostConfig", d.InvalidFields);
        Assert.Contains("Networks", d.InvalidFields);
        Assert.Contains("Ports", d.InvalidFields);
        Assert.Equal(ContainerHealthStatus.Unavailable, d.HealthStatus);
        Assert.Null(d.Image);
        Assert.Equal("不可用", ContainerDiagnosticsFormat.HealthLabel(d.HealthStatus));
        Assert.DoesNotContain("UNKNOWN_SECRET_SENTINEL", JsonSerializer.Serialize(d));
    }

    [Fact]
    public void EmptyObject_IsPartialWithNoRecognizedFields()
    {
        var d = WslcCli.ParseContainerInspectDetails("{}").Diagnostics;
        Assert.Equal(ContainerDiagnosticsState.Partial, d.ParsedState);
        Assert.False(d.HasRecognizedFields);
        Assert.NotEmpty(d.MissingFields);
        Assert.Contains(d.Notes, n => n.Contains("缺少可识别"));
    }

    [Fact]
    public void EmptyMalformedAndMultipleRoot_ThrowSanitizedMessages()
    {
        Assert.Throws<InvalidOperationException>(() => WslcCli.ParseContainerInspectDetails(""));
        Assert.Throws<InvalidOperationException>(() => WslcCli.ParseContainerInspectDetails("   \n"));

        const string malformed = "[{\"Env\":[\"SECRET=RAW_OUTPUT_SECRET_SENTINEL\"],";
        var ex = Assert.Throws<InvalidOperationException>(() => WslcCli.ParseContainerInspectDetails(malformed));
        Assert.DoesNotContain("RAW_OUTPUT_SECRET_SENTINEL", ex.Message);
        Assert.DoesNotContain("SECRET", ex.Message);

        const string multiple = "[{\"Name\":\"a\"},{\"Name\":\"b\"}]";
        Assert.Throws<InvalidOperationException>(() => WslcCli.ParseContainerInspectDetails(multiple));

        // 旧挂载路径保留宽松语义：空输出返回空列表，坏 JSON 仍抛出且不泄露原文。
        Assert.Empty(WslcCli.ParseContainerInspect(""));
        var legacyEx = Assert.Throws<InvalidOperationException>(() => WslcCli.ParseContainerInspect(malformed));
        Assert.DoesNotContain("RAW_OUTPUT_SECRET_SENTINEL", legacyEx.Message);
    }

    [Theory]
    [InlineData("healthy", ContainerHealthStatus.Healthy)]
    [InlineData("unhealthy", ContainerHealthStatus.Unhealthy)]
    [InlineData("starting", ContainerHealthStatus.Starting)]
    [InlineData("none", ContainerHealthStatus.NotConfigured)]
    [InlineData("something-new", ContainerHealthStatus.Unknown)]
    public void HealthStatus_MapsKnownAndUnknownValues(string raw, ContainerHealthStatus expected)
    {
        var json = FullHealthyJson.Replace("\"Status\":\"healthy\"", $"\"Status\":\"{raw}\"");
        var d = WslcCli.ParseContainerInspectDetails(json).Diagnostics;
        Assert.Equal(expected, d.HealthStatus);
    }

    [Fact]
    public void HealthNotConfigured_FromExplicitNone_DistinctFromUnavailable()
    {
        const string json = """
            [{
              "Name": "web",
              "RestartCount": 0,
              "State": {"Status":"running","Running":true,"ExitCode":0,"StartedAt":"2026-12-22T09:00:00+08:00"},
              "Config": {"Image":"nginx:latest","Healthcheck":{"Test":["NONE"]}},
              "NetworkSettings": {"Networks":{"bridge":{}},"Ports":{}},
              "HostConfig": {"Memory":0,"NanoCpus":0,"ShmSize":67108864,"PidsLimit":null,"RestartPolicy":{"Name":"no"}},
              "Mounts": []
            }]
            """;
        var d = WslcCli.ParseContainerInspectDetails(json).Diagnostics;
        Assert.Equal(ContainerHealthStatus.NotConfigured, d.HealthStatus);
        Assert.Equal(ContainerDiagnosticsState.NotConfigured, d.ParsedState);
        Assert.Empty(d.MissingFields);
        Assert.Empty(d.InvalidFields);

        // 旧的最小夹具只有 Name/Mounts：没有 State/Config，不能把“没提供健康字段”猜成未配置。
        var minimal = WslcCli.ParseContainerInspectDetails("""[{"Name":"web","Mounts":[]}]""").Diagnostics;
        Assert.Equal(ContainerHealthStatus.Unavailable, minimal.HealthStatus);
        Assert.Equal(ContainerDiagnosticsState.Partial, minimal.ParsedState);
        Assert.Contains("Health", minimal.MissingFields);
    }

    [Fact]
    public void HealthSummary_IsSafeAndNeverContainsOutputOrCommandText()
    {
        var d = WslcCli.ParseContainerInspectDetails(FullHealthyJson).Diagnostics;
        var summary = ContainerDiagnosticsFormat.HealthSummary(d);
        Assert.Contains("退出码 0", summary);
        Assert.Contains("通过", summary);
        Assert.Contains("输出原文已隐藏", summary);
        Assert.DoesNotContain("HEALTH_OUTPUT_SENTINEL", summary);
        Assert.DoesNotContain("HEALTH_COMMAND_SECRET_SENTINEL", summary);

        var unhealthy = WslcCli.ParseContainerInspectDetails(
            FullHealthyJson.Replace("\"Status\":\"healthy\"", "\"Status\":\"unhealthy\"")
                .Replace("\"ExitCode\":0,\"Output\"", "\"ExitCode\":1,\"Output\"")).Diagnostics;
        var badSummary = ContainerDiagnosticsFormat.HealthSummary(unhealthy);
        Assert.Contains("退出码 1", badSummary);
        Assert.Contains("失败", badSummary);
        Assert.DoesNotContain("HEALTH_OUTPUT_SENTINEL", badSummary);
    }

    [Fact]
    public void StoppedAbnormalExit_ParsesExitCodeTimesRestartsAndState()
    {
        var json = FullHealthyJson
            .Replace("\"Status\": \"running\"", "\"Status\": \"exited\"")
            .Replace("\"Running\": true", "\"Running\": false")
            .Replace("\"ExitCode\": 0,", "\"ExitCode\": 137,")
            .Replace("\"FinishedAt\": \"0001-01-01T00:00:00Z\"", "\"FinishedAt\": \"2026-12-22T11:00:00+08:00\"")
            .Replace("\"RestartCount\": 0", "\"RestartCount\": 2")
            .Replace("\"Status\":\"healthy\"", "\"Status\":\"unhealthy\"")
            .Replace("\"FailingStreak\":0", "\"FailingStreak\":3")
            .Replace("\"ExitCode\":0,\"Output\"", "\"ExitCode\":1,\"Output\"");
        var d = WslcCli.ParseContainerInspectDetails(json).Diagnostics;
        Assert.False(d.IsRunning);
        Assert.Equal(137, d.ExitCode);
        Assert.Equal(2, d.RestartCount);
        Assert.Equal(ContainerHealthStatus.Unhealthy, d.HealthStatus);
        Assert.Equal(3, d.HealthFailingStreak);
        Assert.Equal(DiagnosticFieldAvailability.Available, d.FinishedAtAvailability);
        Assert.Equal("异常退出（退出码 137）", ContainerDiagnosticsFormat.StateStatusText(d, false));
        Assert.Equal(ContainerDiagnosticsState.Success, d.ParsedState);
    }

    [Fact]
    public void StoppedZeroFinishedAt_IsUnavailableNotYearOne()
    {
        var json = FullHealthyJson
            .Replace("\"Status\": \"running\"", "\"Status\": \"exited\"")
            .Replace("\"Running\": true", "\"Running\": false");
        var d = WslcCli.ParseContainerInspectDetails(json).Diagnostics;
        Assert.Equal(DiagnosticFieldAvailability.Unavailable, d.FinishedAtAvailability);
        Assert.Null(d.FinishedAt);
        Assert.Contains("FinishedAt", d.MissingFields);
        Assert.Equal(ContainerDiagnosticsState.Partial, d.ParsedState);
    }

    [Fact]
    public void WhitelistModel_ExcludesEnvironmentTokensCommandsLabelsHealthOutputAndErrors()
    {
        var d = WslcCli.ParseContainerInspectDetails(FullHealthyJson).Diagnostics;
        var serialized = JsonSerializer.Serialize(d);
        string[] forbidden =
        {
            "TOKEN_SECRET_SENTINEL", "CMD_SECRET_SENTINEL", "LABEL_SECRET_SENTINEL",
            "HEALTH_OUTPUT_SENTINEL", "HEALTH_COMMAND_SECRET_SENTINEL", "ERROR_SECRET_SENTINEL",
        };
        foreach (var sentinel in forbidden)
            Assert.DoesNotContain(sentinel, serialized);
        Assert.DoesNotContain("PRIVATE_PATH_SENTINEL", string.Join("\n", d.MountSummaries));
        Assert.DoesNotContain("PRIVATE_PATH_SENTINEL", ContainerDiagnosticsFormat.HealthSummary(d));
        // 旧 Mounts 关联仍保留原有 Source 字段（兼容卷页/挂载页），但诊断摘要不展示它。
        Assert.Contains(d.Mounts, m => m.Source.Contains("PRIVATE_PATH_SENTINEL"));
    }

    [Fact]
    public void PathsAndTextAreBounded_AndControlCharsAreSanitized()
    {
        var longName = new string('a', 5000);
        var json = FullHealthyJson.Replace("nginx:latest", longName);
        var d = WslcCli.ParseContainerInspectDetails(json).Diagnostics;
        Assert.NotNull(d.Image);
        Assert.True(d.Image!.Length <= 256);
        Assert.All(d.MountSummaries, s => Assert.DoesNotContain("\n", s));
    }

    [Fact]
    public void PortVariants_NullEmptyInvalidAndBindings()
    {
        var json = FullHealthyJson.Replace(
            "\"Ports\": {\"80/tcp\":[{\"HostIp\":\"127.0.0.1\",\"HostPort\":\"8080\"}],\"443/tcp\":null}",
            "\"Ports\": {\"80/tcp\":[{\"HostIp\":\"127.0.0.1\",\"HostPort\":\"8080\"}],\"53/udp\":[{\"HostIp\":\"0.0.0.0\",\"HostPort\":\"5353\"}],\"443/tcp\":null,\"bad\":[{\"HostPort\":\"99999\"}]}");
        var d = WslcCli.ParseContainerInspectDetails(json).Diagnostics;
        Assert.True(d.PortsAvailable);
        Assert.Contains(d.Ports, p => p.Display == "0.0.0.0:5353 → 53/udp");
        Assert.Contains("Ports", d.InvalidFields);
        Assert.Equal(ContainerDiagnosticsState.Partial, d.ParsedState);
    }

    /// <summary>
    /// 静态线索（wslc 3.1.0.0 二进制字段名）提示容器 inspect 可能把 Ports 放在顶层；
    /// 这是合成兼容夹具，仅证明回退路径，不代表真实容器输出已验证。
    /// </summary>
    [Fact]
    public void TopLevelPorts_Fallback_WhenNetworkSettingsHasNoPorts()
    {
        const string json = """
            [{
              "Id": "0f1e2d3c4b5a6789abcdef0123456789abcdef0123456789abcdef0123456789",
              "Name": "/web",
              "State": {"Status":"running","Running":true,"ExitCode":0},
              "Ports": {"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"8080"}],"443/tcp":null},
              "Mounts": []
            }]
            """;
        var d = WslcCli.ParseContainerInspectDetails(json).Diagnostics;
        Assert.True(d.PortsAvailable);
        Assert.Equal(2, d.Ports.Count);
        Assert.Contains(d.Ports, p => p.Display == "127.0.0.1:8080 → 80/tcp");
        Assert.Contains(d.Ports, p => p.Display == "443/tcp（未发布到宿主）");
        Assert.DoesNotContain("Ports", d.InvalidFields);
    }

    /// <summary>
    /// 静态线索提示 HostConfig 可能携带 Healthcheck；Config.Healthcheck 缺失时回退。
    /// 合成夹具，真实结构待授权隔离环境验证。
    /// </summary>
    [Fact]
    public void HostConfigHealthcheck_Fallback_WhenConfigHasNoHealthcheck()
    {
        const string configured = """
            [{
              "Id": "0f1e2d3c4b5a6789abcdef0123456789abcdef0123456789abcdef0123456789",
              "Name": "/web",
              "State": {"Status":"running","Running":true,"ExitCode":0},
              "Config": {"Image":"nginx:latest"},
              "HostConfig": {"Healthcheck":{"Test":["CMD-SHELL","true"]}},
              "Mounts": []
            }]
            """;
        var d = WslcCli.ParseContainerInspectDetails(configured).Diagnostics;
        Assert.Equal(ContainerHealthStatus.Unknown, d.HealthStatus);
        Assert.NotEqual(ContainerHealthStatus.NotConfigured, d.HealthStatus);

        const string disabled = """
            [{
              "Id": "0f1e2d3c4b5a6789abcdef0123456789abcdef0123456789abcdef0123456789",
              "Name": "/web",
              "State": {"Status":"running","Running":true,"ExitCode":0},
              "Config": {"Image":"nginx:latest"},
              "HostConfig": {"Healthcheck":{"Test":["NONE"]}},
              "Mounts": []
            }]
            """;
        var d2 = WslcCli.ParseContainerInspectDetails(disabled).Diagnostics;
        Assert.Equal(ContainerHealthStatus.NotConfigured, d2.HealthStatus);
    }
}
