using Zentwik.Domain.Ownership;
using Zentwik.Domain.Plans;
using Zentwik.Domain.Power;
using Zentwik.Domain.Processes;
using Zentwik.Domain.Scenes;
using Zentwik.Domain.Settings;

namespace Zentwik.Domain.Persistence;

/// <summary>版本高于当前支持时拒绝加载并保留原文件，不做尽力解析。</summary>
public sealed record StateDocument
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public string? OwnerSid { get; init; }

    public UserSettings Settings { get; init; } = new();

    public IReadOnlyList<Plan> Plans { get; init; } = [];

    public IReadOnlyList<Scene> Scenes { get; init; } = [];

    public IReadOnlyList<LedgerEntry> Ledger { get; init; } = [];

    /// <summary>自定义核心掩码库。调度规则用 <c>MaskId</c> 引用，快照另存在规则上。</summary>
    public IReadOnlyList<CpuMask> Masks { get; init; } = [];

    /// <summary>显式启用的可选模块。非可选模块不受此列表影响，永远视为启用。</summary>
    public IReadOnlyList<string> EnabledOptionalModules { get; init; } = [];

    public DateTimeOffset? LastBootTimeUtc { get; init; }

    /// <summary>
    /// TDC/EDC 的影子基线（无硬件回读通道，只能记请求值）。旧 state.json 没有该字段，反序列化为 null。
    /// 跨整机重启后由 PlanCoordinator 比对 BootTimeUtc 清空。
    /// </summary>
    public PowerLimitBaseline? PowerLimitBaseline { get; init; }
}
