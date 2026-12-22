using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// 镜像的完整业务身份：来源 + 会话 + 仓库/标签 + 内容 ID/摘要。
/// 业务键同时包含这些字段；短 ID 只作为展示/兼容校验，从不单独作为唯一键。
/// </summary>
public sealed record ImageIdentity(
    ImageSourceKind SourceKind,
    string Session,
    string Id,
    string Digest,
    string Repository,
    string Tag,
    string Reference)
{
    public bool IsKnownSource => SourceKind is ImageSourceKind.CliDefaultSession or ImageSourceKind.SdkSession;
    public bool IsCliDefault => SourceKind == ImageSourceKind.CliDefaultSession;

    public string NormalizedId => NormalizeId(Id);
    public string NormalizedDigest => NormalizeDigest(Digest);

    /// <summary>
    /// 列表选中保持与批量操作使用的业务键。来源未知的旧测试对象退化为 Reference，
    /// 真实后端返回的镜像始终带明确来源，因此不会发生跨命名空间误合并。
    /// </summary>
    public string BusinessKey => SourceKind == ImageSourceKind.Unknown
        ? Reference
        : string.Join("|",
            SourceKind.ToString(),
            Session.Trim().ToLowerInvariant(),
            NormalizedId,
            NormalizedDigest,
            Repository,
            Tag,
            Reference);

    public static ImageIdentity From(ImageInfo image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new ImageIdentity(
            image.SourceKind,
            image.Session ?? "",
            image.Id ?? "",
            image.Digest ?? "",
            image.Repository ?? "",
            image.Tag ?? "",
            image.Reference ?? "");
    }

    /// <summary>用户手动输入引用时按 CLI 默认会话处理；没有内容 ID 时操作前无法做内容复验。</summary>
    public static ImageIdentity ManualCli(string reference)
    {
        var (repo, tag) = SplitReference(reference.Trim());
        return new ImageIdentity(ImageSourceKind.CliDefaultSession, "default", "", "", repo, tag, reference.Trim());
    }

    /// <summary>
    /// 刷新后重新关联同一镜像。只有来源、会话、引用和可获得的内容身份都相容才返回 true。
    /// 不允许把同 repo:tag 的 SDK 镜像与 CLI 镜像关联，也不允许仅凭短 ID 前缀合并。
    /// </summary>
    public bool Matches(ImageInfo other) => other is not null && Matches(From(other));

    public bool Matches(ImageIdentity other)
    {
        if (other is null) return false;
        if (SourceKind != other.SourceKind) return false;
        if (!string.Equals(Session ?? "", other.Session ?? "", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(Repository, other.Repository, StringComparison.Ordinal)) return false;
        if (!string.Equals(Tag, other.Tag, StringComparison.Ordinal)) return false;
        if (!string.Equals(Reference, other.Reference, StringComparison.Ordinal)) return false;

        if (!ContentMatches(other, requireFullId: false)) return false;
        return true;
    }

    /// <summary>
    /// 破坏性/创建操作前的严格复验。要求来源明确、引用完全一致，并具备可信内容身份：
    /// 完整 ID 相等；若任一侧只有短 ID，则必须同时有相等的完整 Digest 才接受。
    /// </summary>
    public bool MatchesStrict(ImageInfo other) => other is not null && MatchesStrict(From(other));

    public bool MatchesStrict(ImageIdentity other)
    {
        if (other is null || SourceKind == ImageSourceKind.Unknown) return false;
        if (SourceKind != other.SourceKind) return false;
        if (!string.Equals(Session ?? "", other.Session ?? "", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(Repository, other.Repository, StringComparison.Ordinal)) return false;
        if (!string.Equals(Tag, other.Tag, StringComparison.Ordinal)) return false;
        if (!string.Equals(Reference, other.Reference, StringComparison.Ordinal)) return false;
        return ContentMatches(other, requireFullId: true);
    }

    private bool ContentMatches(ImageIdentity other, bool requireFullId)
    {
        var leftId = NormalizedId;
        var rightId = other.NormalizedId;
        var leftDigest = NormalizedDigest;
        var rightDigest = other.NormalizedDigest;

        if (leftDigest.Length > 0 && rightDigest.Length > 0 &&
            !string.Equals(leftDigest, rightDigest, StringComparison.OrdinalIgnoreCase))
            return false;
        // 一侧有摘要、另一侧没有：不能证明是同一内容（不能把未知当作相同）。
        if ((leftDigest.Length == 0) != (rightDigest.Length == 0) && requireFullId)
            return false;

        if (leftId.Length == 0 || rightId.Length == 0)
        {
            if (requireFullId) return false;
            return leftDigest.Length > 0 && string.Equals(leftDigest, rightDigest, StringComparison.OrdinalIgnoreCase);
        }

        var leftFull = leftId.Length == 64;
        var rightFull = rightId.Length == 64;
        if (leftFull && rightFull)
            return string.Equals(leftId, rightId, StringComparison.OrdinalIgnoreCase);

        if (requireFullId)
        {
            // 旧输出只有短 ID 时，必须由完整 Digest 补足内容身份；不允许纯短前缀匹配。
            if (leftDigest.Length == 0 || rightDigest.Length == 0) return false;
            return IdPrefixCompatible(leftId, rightId) &&
                   string.Equals(leftDigest, rightDigest, StringComparison.OrdinalIgnoreCase);
        }

        // 展示关联：短 ID 必须至少 12 位且前缀相容，同时有相等的 Digest 或另一侧为完整 ID 前缀。
        if (!IdPrefixCompatible(leftId, rightId)) return false;
        if (leftDigest.Length > 0 && rightDigest.Length > 0)
            return string.Equals(leftDigest, rightDigest, StringComparison.OrdinalIgnoreCase);
        return leftFull || rightFull;
    }

    private static bool IdPrefixCompatible(string left, string right)
    {
        var min = Math.Min(left.Length, right.Length);
        if (min < 12) return false;
        return left.AsSpan(0, min).Equals(right.AsSpan(0, min), StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeId(string? id)
    {
        var value = (id ?? "").Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) value = value[7..];
        return value.ToLowerInvariant();
    }

    public static string NormalizeDigest(string? digest)
    {
        var value = (digest ?? "").Trim();
        if (value.Length == 0 || value == "<none>" || value == "N/A") return "";
        return value.ToLowerInvariant();
    }

    /// <summary>
    /// 仅拆「最后一个 / 之后的冒号」为 tag，保留带端口的仓库地址（localhost:5000/app）。
    /// </summary>
    public static (string Repository, string Tag) SplitReference(string reference)
    {
        var value = (reference ?? "").Trim();
        if (value.Length == 0) return ("", "");
        var slash = value.LastIndexOf('/');
        var colon = value.LastIndexOf(':');
        if (colon > slash)
            return (value[..colon], value[(colon + 1)..]);
        return (value, "latest");
    }
}
