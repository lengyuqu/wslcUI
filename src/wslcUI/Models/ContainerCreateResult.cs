namespace wslcUI.Models;

public enum ContainerCreateOutcome
{
    /// <summary>创建并启动成功，容器处于运行中。</summary>
    Succeeded = 0,
    /// <summary>仅创建成功（未要求启动）。</summary>
    CreatedOnly = 1,
    /// <summary>容器已创建，但启动失败或仍处于 Created 状态。</summary>
    CreatedButStartFailed = 2,
    /// <summary>已启动，但在状态核对时已经退出。</summary>
    StartedButExited = 3,
    Failed = 4,
    Canceled = 5,
    /// <summary>CLI 结果或后续状态无法确认；不得自动重复创建。</summary>
    OutcomeUnknown = 6,
    ValidationFailed = 7,
}

/// <summary>创建/运行结果。Created 表示已获得可信容器身份（cidfile 或精确 ID 核对）。</summary>
public sealed class ContainerCreateResult
{
    public ContainerCreateOutcome Outcome { get; init; }
    public bool Created { get; init; }
    public bool Started { get; init; }
    public bool ExitedImmediately { get; init; }
    /// <summary>结果不确定或后续刷新失败，需要用户手动刷新核实；绝不自动重试。</summary>
    public bool RequiresReconciliation { get; init; }
    public string ContainerId { get; init; } = "";
    public string ContainerName { get; init; } = "";
    public string ImageReference { get; init; } = "";
    public string Message { get; init; } = "";
    public string Error { get; init; } = "";
    public string CommandPreview { get; init; } = "";

    public bool IsSuccess => Outcome is ContainerCreateOutcome.Succeeded
        or ContainerCreateOutcome.CreatedOnly
        or ContainerCreateOutcome.CreatedButStartFailed
        or ContainerCreateOutcome.StartedButExited;
    public bool IsPartialSuccess => Outcome is ContainerCreateOutcome.CreatedButStartFailed
        or ContainerCreateOutcome.StartedButExited;
}

/// <summary>创建后的资源刷新与定位报告；刷新失败不改变“创建是否成功”的结论。</summary>
public sealed record ContainerCreationRefreshReport(
    bool Located,
    string? ContainerName,
    IReadOnlyList<string> Warnings);
