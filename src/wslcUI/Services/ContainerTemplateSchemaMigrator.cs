using System.Text.Json.Nodes;

namespace wslcUI.Services;

/// <summary>
/// 模板文件 schemaVersion 迁移。v0 为未版本化的早期原型格式：缺少 schemaVersion，
/// 镜像可能以 imageReference 字符串保存，环境变量可能以 environmentVariables 数组保存值。
/// 迁移到 v1 时只保留环境变量键名与敏感标记，丢弃任何旧值；未知版本保持原文件不动。
/// </summary>
public static class ContainerTemplateSchemaMigrator
{
    public const int CurrentVersion = 1;

    public static bool TryMigrateToCurrent(JsonObject root, string? fileNameStem, out string error)
    {
        ArgumentNullException.ThrowIfNull(root);
        error = "";
        var versionNode = root["schemaVersion"];
        var version = 0;
        if (versionNode is not null)
        {
            if (versionNode is not JsonValue value || !value.TryGetValue<int>(out version))
            {
                error = "模板版本字段无效，已跳过（未修改原文件）。";
                return false;
            }
        }
        if (version < 0)
        {
            error = "模板版本无效，已跳过（未修改原文件）。";
            return false;
        }
        if (version > CurrentVersion)
        {
            error = $"模板版本 {version} 高于当前支持的版本 {CurrentVersion}，已保留原文件未覆盖。";
            return false;
        }

        if (version == 0)
        {
            MigrateV0ToV1(root, fileNameStem);
        }
        root["schemaVersion"] = CurrentVersion;
        return true;
    }

    private static void MigrateV0ToV1(JsonObject root, string? fileNameStem)
    {
        // v0 缺少 id 时，允许从文件名（模板文件名即 id）恢复。
        if (string.IsNullOrWhiteSpace(GetString(root["id"])) &&
            Guid.TryParse(fileNameStem, out var fileGuid))
        {
            root["id"] = fileGuid.ToString("N");
        }

        // v0 可能把镜像保存为 imageReference 字符串；迁移为快照对象，来源按 CLI 默认会话记录。
        if (root["image"] is null or JsonValue)
        {
            var reference = GetString(root["imageReference"])
                ?? GetString(root["image"])
                ?? "";
            reference = reference.Trim();
            if (reference.Length > 0)
            {
                var (repo, tag) = ImageIdentity.SplitReference(reference);
                root["image"] = new JsonObject
                {
                    ["reference"] = reference,
                    ["repository"] = repo,
                    ["tag"] = tag,
                    ["sourceKind"] = "CliDefaultSession",
                    ["session"] = "default",
                    ["id"] = "",
                    ["digest"] = "",
                };
            }
        }
        root.Remove("imageReference");

        // v0 的 environmentVariables 可能包含值；迁移为 environmentKeys 并丢弃 value。
        if (root["environmentVariables"] is JsonArray oldEnv)
        {
            var keys = new JsonArray();
            foreach (var item in oldEnv)
            {
                if (item is not JsonObject env) continue;
                var key = GetString(env["key"])?.Trim() ?? "";
                if (key.Length == 0) continue;
                var sensitive = env["isSensitive"] is JsonValue s && s.TryGetValue<bool>(out var flag) && flag;
                keys.Add(new JsonObject { ["key"] = key, ["isSensitive"] = sensitive });
            }
            if (root["environmentKeys"] is null)
                root["environmentKeys"] = keys;
            root.Remove("environmentVariables");
        }

        if (root["includeFreeText"] is null)
            root["includeFreeText"] = false;
    }

    private static string? GetString(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return text;
        return null;
    }
}
