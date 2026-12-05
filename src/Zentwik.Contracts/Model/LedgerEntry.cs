namespace Zentwik.Contracts.Model;

public enum LedgerStatus
{
    Applied,
    Reverted,
    Failed,
    Skipped,

    /// <summary>写入了但无法确认实际值（如休眠恢复后读取失败），不得当作成功或失败。</summary>
    Unknown,
}

/// <summary>
/// 一条已下发的写入记录。语义只有一句话：<b>最后一次写入生效</b>。
///
/// 不记「所有权」也不记「优先级」：旧版的跨来源仲裁（用户 &gt; 场景 &gt; 方案 &gt; 系统）
/// 换来的是「我改了却没反应」和一大块没人能完整说清的状态机。
/// 这里只保留三件事：
/// <list type="bullet">
/// <item><see cref="PreviousValue"/>：场景退出/回退时要写回的值；</item>
/// <item><see cref="DesiredValue"/> 与 <see cref="ActualValue"/>：当前读取值与方案值不一致时的对比提示；</item>
/// <item><see cref="Source"/>：这笔写入是谁下的（<c>scene:&lt;id&gt;</c> / <c>plan:&lt;id&gt;</c> / <c>user</c>），
/// 回退时按它筛选，不做优先级比较。</item>
/// </list>
/// </summary>
public sealed record LedgerEntry
{
    public required string Target { get; init; }

    public string? PlanId { get; init; }

    /// <summary>写入前的实际值。没有可回退基线时为 null。</summary>
    public string? PreviousValue { get; init; }

    /// <summary>方案要求的值。</summary>
    public string? DesiredValue { get; init; }

    /// <summary>最近一次读到的实际值。</summary>
    public string? ActualValue { get; init; }

    public required string Source { get; init; }

    public LedgerStatus Status { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>能否写回 <see cref="PreviousValue"/>。无回读通道的项写回后无法确认，仍为 true。</summary>
    public bool Restorable { get; init; }

    public string? Failure { get; init; }

    /// <summary>实际值与方案值不一致（外部改动或固件折算），供界面提示，不影响回退。</summary>
    public bool Drifted => DesiredValue is { } desired
                           && ActualValue is { } actual
                           && !string.Equals(desired, actual, StringComparison.Ordinal);
}
