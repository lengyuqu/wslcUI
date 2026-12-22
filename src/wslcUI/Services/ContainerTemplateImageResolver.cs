using wslcUI.Models;

namespace wslcUI.Services;

public enum ContainerTemplateImageResolutionStatus
{
    NoImage,
    Matched,
    NotFound,
    SourceUnavailable,
    IdentityChanged,
    Ambiguous,
    RefreshFailed,
}

public sealed record ContainerTemplateImageResolution(
    ContainerTemplateImageResolutionStatus Status,
    ImageInfo? CurrentImage,
    string Message)
{
    public bool IsUsable => Status == ContainerTemplateImageResolutionStatus.Matched && CurrentImage is not null;
}

/// <summary>
/// 模板镜像快照与当前镜像列表的复验纯逻辑。历史 ID/摘要只作为比较依据，绝不直接作为当前身份；
/// 必须匹配当前 CLI 默认会话中唯一且严格身份一致的镜像；查询失败不等同于资源不存在。
/// </summary>
public static class ContainerTemplateImageResolver
{
    public static ContainerTemplateImageResolution Resolve(
        ContainerTemplateImageSnapshot? snapshot,
        IReadOnlyList<ImageInfo>? currentImages,
        bool refreshFailed = false,
        string? refreshError = null)
    {
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Reference))
            return new(ContainerTemplateImageResolutionStatus.NoImage, null, "模板未保存镜像引用，请选择镜像。");
        if (refreshFailed)
        {
            var detail = string.IsNullOrWhiteSpace(refreshError) ? "未知错误" : refreshError.Trim();
            return new(ContainerTemplateImageResolutionStatus.RefreshFailed, null,
                $"无法查询当前镜像来源（刷新失败：{detail}）。不能把查询失败当作镜像不存在；请点击“刷新资源”重试或重新选择镜像。");
        }

        var reference = snapshot.Reference.Trim();
        var images = currentImages ?? Array.Empty<ImageInfo>();
        var cli = images.Where(i =>
            i.SourceKind == ImageSourceKind.CliDefaultSession &&
            string.Equals(i.Reference, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        var sdk = images.Where(i =>
            i.SourceKind == ImageSourceKind.SdkSession &&
            string.Equals(i.Reference, reference, StringComparison.OrdinalIgnoreCase)).ToList();

        if (snapshot.SourceKind == ImageSourceKind.SdkSession)
        {
            return new(ContainerTemplateImageResolutionStatus.SourceUnavailable, null,
                "模板保存的镜像来自 SDK 会话；SDK 会话镜像不能直接创建持久化容器。请重新选择 CLI 默认会话镜像，或先在镜像页重新拉取。");
        }
        if (snapshot.SourceKind == ImageSourceKind.Unknown)
        {
            return new(ContainerTemplateImageResolutionStatus.SourceUnavailable, null,
                "模板保存的镜像来源未知；请重新选择当前 CLI 默认会话镜像。");
        }

        var savedIdentity = snapshot.ToIdentity();
        var hasContentIdentity = savedIdentity.NormalizedId.Length > 0 || savedIdentity.NormalizedDigest.Length > 0;
        if (!hasContentIdentity)
        {
            if (cli.Count == 1)
            {
                return new(ContainerTemplateImageResolutionStatus.Matched, cli[0],
                    "模板仅保存了镜像引用；已匹配当前 CLI 默认会话中的唯一同引用镜像，请确认。");
            }
            if (cli.Count > 1)
            {
                return new(ContainerTemplateImageResolutionStatus.Ambiguous, null,
                    "当前存在多个同引用镜像，无法确认模板目标；请明确重新选择镜像。");
            }
            return NoCurrentImage(reference, sdk.Count);
        }

        var strictMatches = cli.Where(i => savedIdentity.MatchesStrict(i)).ToList();
        if (strictMatches.Count == 1 && cli.Count == 1)
        {
            return new(ContainerTemplateImageResolutionStatus.Matched, strictMatches[0],
                "已匹配当前 CLI 默认会话镜像（完整 ID/摘要一致）。");
        }
        if (cli.Count == 0)
            return NoCurrentImage(reference, sdk.Count);
        if (strictMatches.Count == 1 && cli.Count > 1)
        {
            return new(ContainerTemplateImageResolutionStatus.Ambiguous, null,
                "当前存在多个同引用镜像，无法确认模板目标；请明确重新选择镜像。");
        }
        if (cli.Count == 1)
        {
            return new(ContainerTemplateImageResolutionStatus.IdentityChanged, cli[0],
                $"镜像「{reference}」的当前内容身份与模板保存时不一致（可能已被替换或重新拉取）；请重新选择当前镜像或确认使用当前镜像。");
        }
        return new(ContainerTemplateImageResolutionStatus.Ambiguous, null,
            "当前存在多个同引用镜像，无法确认模板目标；请明确重新选择镜像。");
    }

    private static ContainerTemplateImageResolution NoCurrentImage(string reference, int sdkCount)
    {
        if (sdkCount > 0)
        {
            return new(ContainerTemplateImageResolutionStatus.SourceUnavailable, null,
                $"模板引用的镜像「{reference}」当前仅存在于 SDK 会话，不能直接用于持久化创建；请重新拉取到 CLI 默认会话或重新选择镜像。");
        }
        return new(ContainerTemplateImageResolutionStatus.NotFound, null,
            $"当前未找到模板引用的镜像「{reference}」（CLI 默认会话）；请先拉取或重新选择镜像。");
    }
}
