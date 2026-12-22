using System.Text;
using wslcUI.Models;
using wslcUI.Services;
using Xunit;

namespace wslcUI.Tests.Services;

public class ContainerTemplateStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "wslcui-template-tests-" + Guid.NewGuid().ToString("N"));
    private int _tick;

    private DateTimeOffset Clock() =>
        new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.FromHours(8)).AddMinutes(_tick++);

    private ContainerTemplateStore Store() => new(_dir, Clock);

    private static ContainerTemplate NewTemplate(string name, string? id = null) => new()
    {
        Id = id ?? Guid.NewGuid().ToString("N"),
        Name = name,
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
        ContainerName = "template-web",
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
        RestartPolicy = "on-failure",
        RestartMaxRetries = "3",
        PullPolicy = "never",
        Command = "echo FREE-TEXT-SENTINEL",
        CommandArguments = new() { "ARG-SENTINEL" },
        Entrypoint = "/bin/ENTRY-SENTINEL",
        Labels = new() { "label=LABEL-SENTINEL" },
        HealthCheckCommand = "curl HEALTH-SENTINEL",
        HealthInterval = "30s",
        IncludeFreeText = false,
    };

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch { /* best effort cleanup */ }
    }

    [Fact]
    public void SaveLoadRenameDelete_AndNameValidation_Work()
    {
        var store = Store();
        var created = store.Create(NewTemplate("Web 基础"));
        Assert.True(created.Success, created.Error);
        Assert.NotNull(created.Template);
        Assert.True(File.Exists(Path.Combine(_dir, created.Template!.Id + ".json")));

        var loaded = store.LoadAll();
        Assert.Empty(loaded.Issues);
        var one = Assert.Single(loaded.Templates);
        Assert.Equal("Web 基础", one.Name);
        Assert.Equal("template-web", one.ContainerName);
        Assert.Equal("18080", Assert.Single(one.PortMappings).HostPort);
        Assert.Equal("data-vol", Assert.Single(one.VolumeMappings).Source);
        Assert.Equal(2, one.EnvironmentKeys.Count);
        Assert.Equal("0.5", one.CpuLimit);
        Assert.Equal("256", one.MemoryAmount);

        var duplicate = store.Create(NewTemplate(" web 基础 "));
        Assert.False(duplicate.Success);
        Assert.Contains("已存在", duplicate.Error);
        Assert.Single(store.LoadAll().Templates);

        foreach (var bad in new[] { "", "   ", new string('a', 65), "bad/name", "bad:name", "bad*name", "bad\nname" })
        {
            var result = store.Create(NewTemplate(bad));
            Assert.False(result.Success);
            Assert.NotEmpty(result.Error);
        }
        Assert.Single(store.LoadAll().Templates);

        var second = store.Create(NewTemplate("第二模板"));
        Assert.True(second.Success);
        var renameDuplicate = store.Rename(created.Template.Id, "第二模板");
        Assert.False(renameDuplicate.Success);
        Assert.Contains("已存在", renameDuplicate.Error);
        Assert.Equal("Web 基础", store.LoadAll().Templates.Single(t => t.Id == created.Template.Id).Name);

        var renameInvalid = store.Rename(created.Template.Id, "");
        Assert.False(renameInvalid.Success);
        var renamed = store.Rename(created.Template.Id, "Web 生产");
        Assert.True(renamed.Success, renamed.Error);
        Assert.Equal("Web 生产", renamed.Template!.Name);
        Assert.Equal("Web 生产", store.LoadAll().Templates.Single(t => t.Id == created.Template.Id).Name);

        var deleted = store.Delete(created.Template.Id);
        Assert.True(deleted.Success, deleted.Error);
        Assert.DoesNotContain(store.LoadAll().Templates, t => t.Id == created.Template.Id);
        Assert.False(store.Delete(created.Template.Id).Success);
    }

    [Fact]
    public void TemplateFile_NeverContainsEnvironmentValues_AndFreeTextOnlyWhenExplicitlyIncluded()
    {
        var store = Store();
        var omitted = NewTemplate("默认不保存自由文本");
        var created = store.Create(omitted);
        Assert.True(created.Success, created.Error);
        var path = Path.Combine(_dir, created.Template!.Id + ".json");
        var json = File.ReadAllText(path, Encoding.UTF8);
        Assert.DoesNotContain("FREE-TEXT-SENTINEL", json);
        Assert.DoesNotContain("ARG-SENTINEL", json);
        Assert.DoesNotContain("ENTRY-SENTINEL", json);
        Assert.DoesNotContain("LABEL-SENTINEL", json);
        Assert.DoesNotContain("HEALTH-SENTINEL", json);
        Assert.Contains("TOKEN", json);
        Assert.Contains("APP_MODE", json);
        Assert.DoesNotContain("ENV-VALUE-SENTINEL", json);
        Assert.DoesNotContain("\"value\"", json);

        var included = NewTemplate("显式包含自由文本");
        included.IncludeFreeText = true;
        var includedResult = store.Create(included);
        Assert.True(includedResult.Success, includedResult.Error);
        var includedJson = File.ReadAllText(
            Path.Combine(_dir, includedResult.Template!.Id + ".json"), Encoding.UTF8);
        Assert.Contains("FREE-TEXT-SENTINEL", includedJson);
        Assert.Contains("ARG-SENTINEL", includedJson);
        Assert.Contains("ENTRY-SENTINEL", includedJson);
        Assert.Contains("LABEL-SENTINEL", includedJson);
        Assert.Contains("HEALTH-SENTINEL", includedJson);
        Assert.DoesNotContain("\"value\"", includedJson);

        var loaded = store.LoadAll().Templates.Single(t => t.Id == created.Template.Id);
        Assert.False(loaded.IncludeFreeText);
        Assert.Equal("", loaded.Command);
        Assert.Empty(loaded.CommandArguments);
        Assert.Equal("", loaded.Entrypoint);
        Assert.Empty(loaded.Labels);
        Assert.Equal("", loaded.HealthCheckCommand);
        Assert.Equal(2, loaded.EnvironmentKeys.Count);
    }

    [Fact]
    public void LegacyV0_MigratesAndDropsEnvironmentValues_AndUnknownFieldsSurviveRename()
    {
        Directory.CreateDirectory(_dir);
        var id = Guid.NewGuid().ToString("N");
        var legacyPath = Path.Combine(_dir, id + ".json");
        File.WriteAllText(legacyPath, """
        {
          "name": "Legacy",
          "imageReference": "nginx:latest",
          "environmentVariables": [
            { "key": "TOKEN", "value": "LEGACY-ENV-SENTINEL", "isSensitive": true }
          ],
          "customFutureField": { "keep": "legacy-keep-me" }
        }
        """, Encoding.UTF8);

        var store = Store();
        var load = store.LoadAll();
        Assert.Empty(load.Issues);
        var template = Assert.Single(load.Templates);
        Assert.Equal(id, template.Id);
        Assert.Equal(1, template.SchemaVersion);
        Assert.Equal("nginx:latest", template.Image!.Reference);
        Assert.Equal("nginx", template.Image.Repository);
        Assert.Equal("latest", template.Image.Tag);
        Assert.Equal(ImageSourceKind.CliDefaultSession, template.Image.SourceKind);
        var env = Assert.Single(template.EnvironmentKeys);
        Assert.Equal("TOKEN", env.Key);
        Assert.True(env.IsSensitive);
        Assert.False(template.IncludeFreeText);

        var renamed = store.Rename(id, "Legacy Renamed");
        Assert.True(renamed.Success, renamed.Error);
        var rewritten = File.ReadAllText(legacyPath, Encoding.UTF8);
        Assert.Contains("\"schemaVersion\": 1", rewritten);
        Assert.Contains("legacy-keep-me", rewritten);
        Assert.DoesNotContain("LEGACY-ENV-SENTINEL", rewritten);
        Assert.DoesNotContain("environmentVariables", rewritten);
        Assert.DoesNotContain("\"value\"", rewritten);
        Assert.Contains("\"image\"", rewritten);
        Assert.Contains("\"environmentKeys\"", rewritten);
    }

    [Fact]
    public void CorruptUnsupportedAndDuplicateFiles_AreIsolatedAndNeverOverwritten()
    {
        var store = Store();
        var created = store.Create(NewTemplate("有效模板"));
        Assert.True(created.Success, created.Error);
        var validPath = Path.Combine(_dir, created.Template!.Id + ".json");
        var validBefore = File.ReadAllBytes(validPath);

        var corruptPath = Path.Combine(_dir, "corrupt.json");
        var corruptBefore = "{ not-json"u8.ToArray();
        File.WriteAllBytes(corruptPath, corruptBefore);

        var futureId = Guid.NewGuid().ToString("N");
        var futurePath = Path.Combine(_dir, "future.json");
        var futureText = $$"""
        { "schemaVersion": 99, "id": "{{futureId}}", "name": "来自未来" }
        """;
        File.WriteAllText(futurePath, futureText, Encoding.UTF8);
        var futureBefore = File.ReadAllBytes(futurePath);

        var badNamePath = Path.Combine(_dir, "badname.json");
        var badNameText = $$"""
        { "schemaVersion": 1, "id": "{{Guid.NewGuid():N}}", "name": "bad/name" }
        """;
        File.WriteAllText(badNamePath, badNameText, Encoding.UTF8);
        var badNameBefore = File.ReadAllBytes(badNamePath);

        var duplicatePath = Path.Combine(_dir, "duplicate.json");
        var duplicateText = $$"""
        { "schemaVersion": 1, "id": "{{Guid.NewGuid():N}}", "name": "有效模板" }
        """;
        File.WriteAllText(duplicatePath, duplicateText, Encoding.UTF8);
        var duplicateBefore = File.ReadAllBytes(duplicatePath);

        var load = store.LoadAll();
        var only = Assert.Single(load.Templates);
        Assert.Equal("有效模板", only.Name);
        Assert.Equal(4, load.Issues.Count);
        Assert.Contains(load.Issues, i => i.FileName == "future.json" && i.Message.Contains("高于当前支持"));

        Assert.Equal(corruptBefore, File.ReadAllBytes(corruptPath));
        Assert.Equal(futureBefore, File.ReadAllBytes(futurePath));
        Assert.Equal(badNameBefore, File.ReadAllBytes(badNamePath));
        Assert.Equal(duplicateBefore, File.ReadAllBytes(duplicatePath));
        Assert.Equal(validBefore, File.ReadAllBytes(validPath));
        Assert.False(store.Delete(futureId).Success);
        Assert.Equal(futureBefore, File.ReadAllBytes(futurePath));

        var another = store.Create(NewTemplate("第二个有效模板"));
        Assert.True(another.Success, another.Error);
        Assert.Equal(2, store.LoadAll().Templates.Count);
        Assert.Equal(corruptBefore, File.ReadAllBytes(corruptPath));
        Assert.Equal(futureBefore, File.ReadAllBytes(futurePath));
        Assert.Equal(validBefore, File.ReadAllBytes(validPath));
    }

    [Fact]
    public void MissingDirectory_IsEmpty_AndWriteFailurePreservesExistingFileAndCleansTemp()
    {
        var missing = Path.Combine(_dir, "does-not-exist");
        var empty = new ContainerTemplateStore(missing).LoadAll();
        Assert.Empty(empty.Templates);
        Assert.Empty(empty.Issues);

        var store = Store();
        var created = store.Create(NewTemplate("写入失败保护"));
        Assert.True(created.Success, created.Error);
        var path = Path.Combine(_dir, created.Template!.Id + ".json");
        var original = File.ReadAllBytes(path);

        using (var lockStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = store.Rename(created.Template.Id, "不应覆盖");
            Assert.False(failed.Success);
            Assert.Contains("写入模板失败", failed.Error);
        }

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Equal("写入失败保护", Assert.Single(store.LoadAll().Templates).Name);
        var retry = store.Rename(created.Template.Id, "恢复后重命名");
        Assert.True(retry.Success, retry.Error);
        Assert.Equal("恢复后重命名", Assert.Single(store.LoadAll().Templates).Name);

        // 新建失败（目标路径被目录占用）时也不留下临时文件，且不影响已有模板。
        var blockedId = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(_dir, blockedId + ".json"));
        var blocked = store.Create(NewTemplate("无法写入", blockedId));
        Assert.False(blocked.Success);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Single(store.LoadAll().Templates);
    }
}
