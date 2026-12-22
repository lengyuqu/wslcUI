namespace wslcUI.Models;

/// <summary>一次镜像列表查询的结果：可用来源的镜像 + 查询失败的来源说明。</summary>
public sealed class ImageListResult
{
    public IReadOnlyList<ImageInfo> Images { get; init; } = Array.Empty<ImageInfo>();
    public IReadOnlyList<ImageSourceWarning> Warnings { get; init; } = Array.Empty<ImageSourceWarning>();
}

/// <summary>某一镜像来源查询失败的提示；失败不等于资源不存在。</summary>
public sealed record ImageSourceWarning(ImageSourceKind SourceKind, string Session, string Message);

/// <summary>可选后端能力：按来源查询镜像，并在单个来源失败时保留其他来源结果。</summary>
public interface IImageSourceAwareClient
{
    Task<ImageListResult> ListImagesDetailedAsync(CancellationToken ct = default);
}
