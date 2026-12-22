using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using wslcUI.Models;

namespace wslcUI.Services;

public sealed record ContainerTemplateLoadIssue(string FileName, string Message);

public sealed record ContainerTemplateLoadResult(
    IReadOnlyList<ContainerTemplate> Templates,
    IReadOnlyList<ContainerTemplateLoadIssue> Issues);

public sealed record ContainerTemplateOperationResult(
    bool Success,
    string Error,
    ContainerTemplate? Template = null);

/// <summary>
/// 容器模板持久化服务：每个模板一个 JSON 文件，位于
/// <c>%LOCALAPPDATA%\wslcUI\templates</c>（可用 <c>WSLCUI_TEMPLATES_DIR</c> 覆盖）。
/// 采用临时文件 + Flush(true) + 同目录 Move 的原子/等效可靠写入；损坏或不支持版本的文件只跳过、
/// 不删除也不覆盖。写入失败时保留原有效文件。构造时可注入目录，测试不触碰真实用户目录。
/// </summary>
public sealed class ContainerTemplateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Func<DateTimeOffset> _clock;

    public string DirectoryPath { get; }

    public ContainerTemplateStore(string? directoryPath = null, Func<DateTimeOffset>? clock = null)
    {
        DirectoryPath = string.IsNullOrWhiteSpace(directoryPath)
            ? ResolveDefaultDirectory()
            : Path.GetFullPath(directoryPath);
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    public static string ResolveDefaultDirectory()
    {
        var overrideDir = Environment.GetEnvironmentVariable("WSLCUI_TEMPLATES_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir)) return Path.GetFullPath(overrideDir.Trim());
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "wslcUI", "templates");
    }

    public static ContainerTemplateStore CreateDefault() => new(ResolveDefaultDirectory());

    public ContainerTemplateLoadResult LoadAll()
    {
        var templates = new List<ContainerTemplate>();
        var issues = new List<ContainerTemplateLoadIssue>();
        string[] files;
        try
        {
            if (!Directory.Exists(DirectoryPath))
                return new ContainerTemplateLoadResult(templates, issues);
            files = Directory.GetFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (IsExpectedIoException(ex))
        {
            issues.Add(new ContainerTemplateLoadIssue("", $"无法读取模板目录：{ex.Message}"));
            return new ContainerTemplateLoadResult(templates, issues);
        }

        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            try
            {
                var text = File.ReadAllText(file, Encoding.UTF8);
                if (!TryParseDocument(text, Path.GetFileNameWithoutExtension(file), out var template, out var error) ||
                    template is null)
                {
                    issues.Add(new ContainerTemplateLoadIssue(fileName, error));
                    continue;
                }
                if (!names.Add(template.Name))
                {
                    issues.Add(new ContainerTemplateLoadIssue(fileName,
                        $"模板名称「{template.Name}」与其他模板重复，已跳过该文件（未覆盖原文件）。"));
                    continue;
                }
                templates.Add(template);
            }
            catch (Exception ex) when (IsExpectedIoException(ex) || ex is JsonException)
            {
                issues.Add(new ContainerTemplateLoadIssue(fileName, "模板文件损坏或无法读取，已跳过（未修改原文件）。"));
            }
        }
        templates.Sort((a, b) =>
        {
            var byName = StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name);
            return byName != 0 ? byName : StringComparer.Ordinal.Compare(a.Id, b.Id);
        });
        return new ContainerTemplateLoadResult(templates, issues);
    }

    public ContainerTemplateOperationResult Create(ContainerTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        try
        {
            var existing = LoadAll();
            var nameError = ContainerTemplateNameValidator.Validate(
                template.Name, out var normalizedName, existing.Templates, excludingId: null);
            if (nameError.Length > 0)
                return new ContainerTemplateOperationResult(false, nameError);
            template.Name = normalizedName;

            if (!Guid.TryParse(template.Id, out var parsedId) || parsedId == Guid.Empty)
                template.Id = Guid.NewGuid().ToString("N");
            else
                template.Id = parsedId.ToString("N");

            var target = GetTemplatePath(template.Id);
            if (File.Exists(target))
                return new ContainerTemplateOperationResult(false, "模板已存在，未覆盖原有文件。");

            var now = _clock();
            if (template.CreatedAt == default) template.CreatedAt = now;
            template.UpdatedAt = now;
            template.SchemaVersion = ContainerTemplateSchemaMigrator.CurrentVersion;
            NormalizeTemplate(template);

            if (!TryWriteAtomic(target, template, overwrite: false, out var error))
                return new ContainerTemplateOperationResult(false, error);
            return new ContainerTemplateOperationResult(true, "", template);
        }
        catch (Exception ex) when (IsExpectedIoException(ex))
        {
            return new ContainerTemplateOperationResult(false, $"保存模板失败：{ex.Message}");
        }
    }

    public ContainerTemplateOperationResult Rename(string id, string newName)
    {
        try
        {
            var existing = LoadAll();
            var template = existing.Templates.FirstOrDefault(t =>
                string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
            if (template is null)
                return new ContainerTemplateOperationResult(false, "模板不存在或文件已损坏，无法重命名。");

            var nameError = ContainerTemplateNameValidator.Validate(
                newName, out var normalizedName, existing.Templates, excludingId: template.Id);
            if (nameError.Length > 0)
                return new ContainerTemplateOperationResult(false, nameError);

            template.Name = normalizedName;
            template.UpdatedAt = _clock();
            template.SchemaVersion = ContainerTemplateSchemaMigrator.CurrentVersion;
            NormalizeTemplate(template);
            var target = GetTemplatePath(template.Id);
            if (!TryWriteAtomic(target, template, overwrite: true, out var error))
                return new ContainerTemplateOperationResult(false, error);
            return new ContainerTemplateOperationResult(true, "", template);
        }
        catch (Exception ex) when (IsExpectedIoException(ex))
        {
            return new ContainerTemplateOperationResult(false, $"重命名模板失败：{ex.Message}");
        }
    }

    public ContainerTemplateOperationResult Delete(string id)
    {
        try
        {
            var path = GetTemplatePath(id);
            if (!File.Exists(path))
                return new ContainerTemplateOperationResult(false, "模板不存在或已被移除。");
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (!TryParseDocument(text, Path.GetFileNameWithoutExtension(path), out _, out _))
                return new ContainerTemplateOperationResult(false,
                    "模板文件无法读取或版本不受支持，已保留原文件未删除。");
            File.Delete(path);
            return new ContainerTemplateOperationResult(true, "");
        }
        catch (Exception ex) when (IsExpectedIoException(ex))
        {
            return new ContainerTemplateOperationResult(false, $"删除模板失败：{ex.Message}");
        }
    }

    private string GetTemplatePath(string id)
    {
        if (!Guid.TryParse(id, out var guid) || guid == Guid.Empty)
            throw new InvalidOperationException("模板 ID 无效。");
        return Path.Combine(DirectoryPath, guid.ToString("N") + ".json");
    }

    private static bool TryParseDocument(string json, string fileNameStem, out ContainerTemplate? template, out string error)
    {
        template = null;
        error = "";
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            }) as JsonObject;
        }
        catch (JsonException)
        {
            error = "模板文件不是有效的 JSON，已跳过（未修改原文件）。";
            return false;
        }
        if (root is null)
        {
            error = "模板文件根节点不是对象，已跳过（未修改原文件）。";
            return false;
        }
        if (!ContainerTemplateSchemaMigrator.TryMigrateToCurrent(root, fileNameStem, out error))
            return false;

        ContainerTemplate? parsed;
        try
        {
            parsed = root.Deserialize<ContainerTemplate>(JsonOptions);
        }
        catch (JsonException)
        {
            error = "模板文件字段无效，已跳过（未修改原文件）。";
            return false;
        }
        if (parsed is null)
        {
            error = "模板文件为空，已跳过（未修改原文件）。";
            return false;
        }

        var id = (parsed.Id ?? "").Trim();
        if (!Guid.TryParse(id, out var guid) || guid == Guid.Empty)
        {
            error = "模板缺少有效 ID，已跳过（未修改原文件）。";
            return false;
        }
        parsed.Id = guid.ToString("N");
        var nameError = ContainerTemplateNameValidator.ValidateBasic(parsed.Name, out var normalizedName);
        if (nameError.Length > 0)
        {
            error = "模板名称无效，已跳过（未修改原文件）。";
            return false;
        }
        parsed.Name = normalizedName;
        parsed.SchemaVersion = ContainerTemplateSchemaMigrator.CurrentVersion;
        NormalizeTemplate(parsed);
        template = parsed;
        return true;
    }

    private static void NormalizeTemplate(ContainerTemplate template)
    {
        template.Image ??= null;
        if (template.Image is not null)
        {
            template.Image.Reference = template.Image.Reference?.Trim() ?? "";
            if (template.Image.Reference.Length == 0) template.Image = null;
        }
        template.ContainerName ??= "";
        template.Hostname ??= "";
        template.WorkingDirectory ??= "";
        template.User ??= "";
        template.Command ??= "";
        template.Entrypoint ??= "";
        template.Network ??= "";
        template.StaticIPv4 ??= "";
        template.EnvironmentFile ??= "";
        template.CpuLimit ??= "";
        template.MemoryAmount ??= "";
        template.MemoryUnit = string.IsNullOrWhiteSpace(template.MemoryUnit) ? "M" : template.MemoryUnit.Trim().ToUpperInvariant();
        template.ShmAmount ??= "";
        template.ShmUnit = string.IsNullOrWhiteSpace(template.ShmUnit) ? "M" : template.ShmUnit.Trim().ToUpperInvariant();
        template.GpuDevices ??= "";
        template.RestartPolicy = string.IsNullOrWhiteSpace(template.RestartPolicy) ? "no" : template.RestartPolicy.Trim().ToLowerInvariant();
        template.RestartMaxRetries ??= "";
        template.StopTimeout ??= "";
        template.PullPolicy = string.IsNullOrWhiteSpace(template.PullPolicy) ? "missing" : template.PullPolicy.Trim().ToLowerInvariant();
        template.HealthCheckCommand ??= "";
        template.HealthInterval ??= "";
        template.HealthTimeout ??= "";
        template.HealthRetries ??= "";
        template.HealthStartPeriod ??= "";
        template.CommandArguments ??= new();
        template.NetworkAliases ??= new();
        template.PortMappings ??= new();
        template.VolumeMappings ??= new();
        template.TmpfsMounts ??= new();
        template.EnvironmentKeys ??= new();
        template.Labels ??= new();
        template.DnsServers ??= new();

        template.EnvironmentKeys = template.EnvironmentKeys
            .Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Key))
            .Select(e => new ContainerTemplateEnvironmentKey
            {
                Key = e.Key.Trim(),
                IsSensitive = e.IsSensitive,
                ExtensionData = e.ExtensionData,
            })
            .ToList();
        template.PortMappings = template.PortMappings
            .Where(p => p is not null)
            .Select(p => new ContainerTemplatePortMapping
            {
                HostAddress = p.HostAddress ?? "",
                HostPort = p.HostPort ?? "",
                ContainerPort = p.ContainerPort ?? "",
                Protocol = p.Protocol ?? "tcp",
                ExtensionData = p.ExtensionData,
            })
            .ToList();
        template.VolumeMappings = template.VolumeMappings
            .Where(v => v is not null)
            .Select(v => new ContainerTemplateVolumeMapping
            {
                Kind = v.Kind ?? ContainerVolumeMapping.NamedVolumeKind,
                Source = v.Source ?? "",
                Target = v.Target ?? "",
                ReadOnly = v.ReadOnly,
                ExtensionData = v.ExtensionData,
            })
            .ToList();
        if (!template.IncludeFreeText)
        {
            template.Command = "";
            template.CommandArguments = new();
            template.Entrypoint = "";
            template.Labels = new();
            template.HealthCheckCommand = "";
            template.HealthInterval = "";
            template.HealthTimeout = "";
            template.HealthRetries = "";
            template.HealthStartPeriod = "";
        }
    }

    private bool TryWriteAtomic(string targetPath, ContainerTemplate template, bool overwrite, out string error)
    {
        error = "";
        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var json = JsonSerializer.Serialize(template, JsonOptions);
            tempPath = Path.Combine(DirectoryPath, $".{template.Id}.{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            if (!overwrite && File.Exists(targetPath))
            {
                error = "模板已存在，未覆盖原有文件。";
                return false;
            }
            File.Move(tempPath, targetPath, overwrite);
            tempPath = null;
            return true;
        }
        catch (Exception ex) when (IsExpectedIoException(ex))
        {
            error = $"写入模板失败：{ex.Message}";
            return false;
        }
        finally
        {
            if (tempPath is not null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best effort */ }
            }
        }
    }

    private static bool IsExpectedIoException(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;
}
