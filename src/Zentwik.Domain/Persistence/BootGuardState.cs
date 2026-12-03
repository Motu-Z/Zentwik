namespace Zentwik.Domain.Persistence;

/// <summary>
/// 启动护栏的持久化状态（<c>boot-guard.json</c>）。与 <c>state.json</c> 分开：护栏必须在读状态文件之前就能用。
/// </summary>
public sealed record BootGuardState
{
    /// <summary>上次启动进了写入窗口却没走出来。只有蓝屏/断电/卡死才会留下它。</summary>
    public bool Pending { get; init; }

    /// <summary>连续多少次启动留了未清的 <see cref="Pending"/>。</summary>
    public int Failures { get; init; }

    public DateTimeOffset? LastAttemptAt { get; init; }

    public DateTimeOffset? BlockedAt { get; init; }
}
