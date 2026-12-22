using wslcUI.Models;
using wslcUI.Services;
using wslcUI.ViewModels;
using wslcUI.Tests.ViewModels;
using Xunit;

namespace wslcUI.Tests.Services;

/// <summary>Fake 诊断场景、目标替换、日志/模板回归与验收环境钩子（全部为内存合成数据）。</summary>
public class FakeDiagnosticsTests
{
    [Fact]
    public async Task DefaultAndControlledScenarios_AreDistinctAndSynthetic()
    {
        var client = new FakeWslcClient();
        var containers = await client.ListContainersAsync();
        var web = containers.Single(c => c.Name == "web");
        var db = containers.Single(c => c.Name == "db");

        var webDiag = (await client.InspectContainerDetailsAsync(web.Id)).Diagnostics;
        Assert.Equal(ContainerDiagnosticsState.Success, webDiag.ParsedState);
        Assert.True(webDiag.IsRunning);
        Assert.Equal(ContainerHealthStatus.Healthy, webDiag.HealthStatus);
        Assert.Contains(webDiag.Mounts, m => m.Name == "web-data");
        Assert.Equal(web.Id, Assert.Single(client.DiagnosticQueries));

        var dbDiag = (await client.InspectContainerDetailsAsync(db.Id)).Diagnostics;
        Assert.Equal(ContainerDiagnosticsState.NotConfigured, dbDiag.ParsedState);
        Assert.False(dbDiag.IsRunning);
        Assert.Equal(0, dbDiag.ExitCode);
        Assert.Equal(ContainerHealthStatus.NotConfigured, dbDiag.HealthStatus);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.UnhealthyRunning);
        var unhealthy = (await client.InspectContainerDetailsAsync(web.Id)).Diagnostics;
        Assert.Equal(ContainerHealthStatus.Unhealthy, unhealthy.HealthStatus);
        Assert.Equal(1, unhealthy.LastHealthExitCode);
        Assert.Equal(2, unhealthy.HealthFailingStreak);
        Assert.DoesNotContain("HEALTH_OUTPUT", System.Text.Json.JsonSerializer.Serialize(unhealthy));

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.AbnormalExit);
        var abnormal = (await client.InspectContainerDetailsAsync(web.Id)).Diagnostics;
        Assert.False(abnormal.IsRunning);
        Assert.Equal(137, abnormal.ExitCode);
        Assert.Equal(2, abnormal.RestartCount);
        Assert.Equal(ContainerHealthStatus.Unhealthy, abnormal.HealthStatus);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.MissingFields);
        var missing = (await client.InspectContainerDetailsAsync(web.Id)).Diagnostics;
        Assert.Equal(ContainerDiagnosticsState.Partial, missing.ParsedState);
        Assert.False(missing.MountsAvailable);
        Assert.Null(missing.Image);

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.QueryFailed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.InspectContainerDetailsAsync(web.Id));

        client.SetFakeDiagnosticsScenario(web.Id, FakeDiagnosticScenario.Unsupported);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.InspectContainerDetailsAsync(web.Id));
    }

    [Fact]
    public async Task ReplaceOnNextDiagnostic_SimulatesSameNameTargetReplacement()
    {
        var client = new FakeWslcClient();
        var oldWeb = (await client.ListContainersAsync()).Single(c => c.Name == "web");
        client.ReplaceOnNextDiagnostic = true;
        var snapshot = await client.InspectContainerDetailsAsync(oldWeb.Id);
        Assert.Equal(oldWeb.Id, snapshot.Diagnostics.TargetId);

        var after = await client.ListContainersAsync();
        var newWeb = Assert.Single(after, c => c.Name == "web");
        Assert.NotEqual(oldWeb.Id, newWeb.Id);
        Assert.Equal(oldWeb.Name, newWeb.Name);
        Assert.Throws<InvalidOperationException>(() =>
            client.InspectContainerDetailsAsync(oldWeb.Id).GetAwaiter().GetResult());
        var newSnapshot = await client.InspectContainerDetailsAsync(newWeb.Id);
        Assert.Equal(newWeb.Id, newSnapshot.Diagnostics.TargetId);
    }

    [Fact]
    public async Task DiagnosticsInspection_DoesNotInterruptLogHistoryOrFollow()
    {
        var client = new FakeWslcClient();
        var scheduler = new ManualLogUiScheduler();
        using var logs = new LogsViewModel(client, scheduler);
        var web = (await client.ListContainersAsync()).Single(c => c.Name == "web");

        await logs.OpenTargetAsync(web);
        Assert.Equal(LogConnectionState.Ready, logs.ConnectionState);
        var diag = await client.InspectContainerDetailsAsync(web.Id);
        Assert.Equal(ContainerDiagnosticsState.Success, diag.Diagnostics.ParsedState);

        await logs.StartFollowCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => logs.ConnectionState == LogConnectionState.Following, "日志实时跟踪");
        client.AppendFakeLog(web.Id, "v180-log-regression-line");
        await WaitForFlushAsync(scheduler);
        Assert.Contains(logs.VisibleLines, l => l.Text == "v180-log-regression-line");
        Assert.True(client.CompleteFakeLogStream(web.Id, 0));
        await WaitUntilAsync(() => logs.ConnectionState == LogConnectionState.Completed, "日志流正常结束");
        Assert.Equal(0, client.ActiveLogFollowerCount);
    }

    [Fact]
    public void TemplateStoreCreateLoad_StillWorksAlongsideDiagnosticsTypes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wslcui-v170-regression-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ContainerTemplateStore(dir);
            var template = new ContainerTemplate
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "v1.7 regression",
                Image = new ContainerTemplateImageSnapshot
                {
                    Reference = "nginx:latest",
                    Repository = "nginx",
                    Tag = "latest",
                    SourceKind = ImageSourceKind.CliDefaultSession,
                    Session = "default",
                    Id = new string('a', 64),
                    Digest = "sha256:" + new string('b', 64),
                },
                ContainerName = "template-regression",
                EnvironmentKeys = new() { new() { Key = "TOKEN", IsSensitive = true } },
                IncludeFreeText = false,
            };
            var created = store.Create(template);
            Assert.True(created.Success, created.Error);
            var loaded = store.LoadAll();
            Assert.Empty(loaded.Issues);
            var one = Assert.Single(loaded.Templates);
            Assert.Equal("v1.7 regression", one.Name);
            Assert.DoesNotContain("SECRET", File.ReadAllText(Path.Combine(dir, one.Id + ".json")));
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task EnvironmentScenarioHooks_ApplyOnlyToFake()
    {
        var keys = new[]
        {
            "WSLCUI_FAKE_DIAGNOSTIC_SCENARIO", "WSLCUI_FAKE_DIAGNOSTIC_DB_SCENARIO",
            "WSLCUI_FAKE_DIAGNOSTIC_UNSUPPORTED",
        };
        var old = keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("WSLCUI_FAKE_DIAGNOSTIC_SCENARIO", "UnhealthyRunning");
            Environment.SetEnvironmentVariable("WSLCUI_FAKE_DIAGNOSTIC_DB_SCENARIO", "AbnormalExit");
            Environment.SetEnvironmentVariable("WSLCUI_FAKE_DIAGNOSTIC_UNSUPPORTED", null);
            var client = new FakeWslcClient();
            var containers = await client.ListContainersAsync();
            var web = containers.Single(c => c.Name == "web");
            var db = containers.Single(c => c.Name == "db");
            Assert.Equal(ContainerHealthStatus.Unhealthy,
                (await client.InspectContainerDetailsAsync(web.Id)).Diagnostics.HealthStatus);
            Assert.Equal(137, (await client.InspectContainerDetailsAsync(db.Id)).Diagnostics.ExitCode);

            Environment.SetEnvironmentVariable("WSLCUI_FAKE_DIAGNOSTIC_UNSUPPORTED", "1");
            var unsupported = new FakeWslcClient();
            var unsupportedWeb = (await unsupported.ListContainersAsync()).Single(c => c.Name == "web");
            await Assert.ThrowsAsync<NotSupportedException>(() => unsupported.InspectContainerDetailsAsync(unsupportedWeb.Id));
        }
        finally
        {
            foreach (var pair in old) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, double seconds = 5)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("等待超时：" + what);
    }

    private static async Task WaitForFlushAsync(ManualLogUiScheduler scheduler)
    {
        await Task.Delay(140);
        scheduler.DrainFlushes();
        await Task.Delay(25);
    }
}
