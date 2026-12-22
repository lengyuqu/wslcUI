using wslcUI.Services;

namespace wslcUI.Models;

/// <summary>UI-facing projection of a wslc image, including its storage namespace.</summary>
public class ImageInfo
{
    public string Id { get; set; } = "";
    public string Repository { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Size { get; set; } = "";

    /// <summary>完整 sha256 摘要（CLI 用 <c>images --no-trunc --digests</c>，SDK 用 Sha256）。</summary>
    public string Digest { get; set; } = "";

    /// <summary>镜像所在命名空间；真实后端必须填写，Unknown 仅兼容旧调用/测试对象。</summary>
    public ImageSourceKind SourceKind { get; set; } = ImageSourceKind.Unknown;

    /// <summary>所属会话（CLI 默认会话为 default；SDK 为 wslcUI）。</summary>
    public string Session { get; set; } = "";

    public string Reference =>
        string.IsNullOrWhiteSpace(Tag) ? Repository : $"{Repository}:{Tag}";

    public string NormalizedId
    {
        get
        {
            var value = (Id ?? "").Trim();
            if (value.StartsWith("sha256:", System.StringComparison.OrdinalIgnoreCase)) value = value[7..];
            return value.ToLowerInvariant();
        }
    }

    public string ShortId => NormalizedId.Length <= 12 ? NormalizedId : NormalizedId[..12];

    public ImageIdentity Identity => ImageIdentity.From(this);

    /// <summary>列表选中保持/批量操作业务键；真实来源镜像不会被短 ID 合并。</summary>
    public string BusinessKey => Identity.BusinessKey;

    public bool IsSourceKnown => SourceKind != ImageSourceKind.Unknown;
    public bool IsCliSource => SourceKind == ImageSourceKind.CliDefaultSession;
    public bool IsSdkSource => SourceKind == ImageSourceKind.SdkSession;

    public string SourceBadge => SourceKind switch
    {
        ImageSourceKind.CliDefaultSession => "CLI",
        ImageSourceKind.SdkSession => "SDK",
        _ => "?",
    };

    public string SourceLabel => SourceKind switch
    {
        ImageSourceKind.CliDefaultSession => "CLI 默认会话",
        ImageSourceKind.SdkSession => "SDK 会话",
        _ => "来源未知",
    };

    public string SourceDetail => string.IsNullOrWhiteSpace(Session)
        ? SourceLabel
        : $"{SourceLabel} · 会话 {Session}";

    public string ChoiceLabel => $"[{SourceBadge}] {Reference} · {ShortId}";

    /// <summary>默认会话镜像才能被本版本的持久化创建流程直接使用。</summary>
    public bool IsRunnable => IsCliSource && !string.IsNullOrWhiteSpace(Reference)
        && !Repository.StartsWith("<none>", System.StringComparison.OrdinalIgnoreCase);

    public string RunUnavailableReason
    {
        get
        {
            if (IsRunnable) return "";
            if (IsSdkSource)
                return "该镜像仅存在于 SDK 会话，不能直接在默认会话创建持久化容器；请先在默认会话重新拉取。";
            if (SourceKind == ImageSourceKind.Unknown)
                return "镜像来源未知；请刷新镜像列表后重新选择。";
            return "缺少可用的镜像引用。";
        }
    }

    public bool CanPushOrTag => !IsSdkSource;
    public string PushUnavailableReason => IsSdkSource
        ? "SDK 会话镜像不能直接推送/打标签到 CLI 默认会话；请先在默认会话重新拉取。"
        : "";

    public bool NeedsDefaultPull => IsSdkSource && !string.IsNullOrWhiteSpace(Reference);

    /// <summary>详情面板显示用摘要（完整值见 DigestFullDisplay）。</summary>
    public string DigestDisplay =>
        string.IsNullOrWhiteSpace(Digest) ? "—"
        : Digest.Length <= 19 ? Digest
        : Digest[..19] + "…";

    public string DigestFullDisplay => string.IsNullOrWhiteSpace(Digest) ? "—" : Digest;

    public string IdDisplay => string.IsNullOrWhiteSpace(Id) ? "—" : Id;

    public string RunnableDisplay => IsRunnable ? "可以直接创建容器" : RunUnavailableReason;
}
