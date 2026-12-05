using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Protocol;
using Zentwik.Core.Diagnostics;
using Zentwik.Platform;

namespace Zentwik.Core.Power;

/// <summary>
/// 一项电源策略的静态定义。<c>Min</c>/<c>Max</c> 是本工具的允许窗口，不是系统的合法区间：
/// 系统允许把「最大处理器状态」设到 0，那等于把机器变成上网本，恢复还得另找一台机器。
/// </summary>
public sealed record PowerPolicyDefinition(
    string Item,
    Guid SubGroup,
    Guid Setting,
    int Min,
    int Max,
    string Label);

/// <summary>
/// AC/DC 详细电源策略的读写。
/// </summary>
/// <remarks>
/// 三件事在这一层被固定下来：
/// <list type="number">
/// <item>GUID 是契约，名字只给人看。按名字模糊匹配会在中英文系统、不同 BIOS 上匹到不同的项 ——
/// 一个「最大处理器状态」被读成「最小处理器状态」的 bug 从功耗曲线上看不出来。</item>
/// <item>每项都有 AC 与 DC 两份值。台式机没有电池，DC 侧通常整列读不到，这是正常状态，不是故障；
/// 因此两侧各自带 <c>Supported</c> 与 <c>Error</c>，不做「任一失败即整体失败」的折叠。</item>
/// <item><c>PowerWriteValueIndex</c> 只改方案里的存储值，系统不会立刻按新值调度。写完必须对同一个
/// 方案再激活一次，否则用户看到「界面显示已改、功耗曲线没变」，重启后才生效。</item>
/// </list>
/// </remarks>
public sealed class PowerPolicyService(IPowerPolicyService power, DiagnosticLog? log = null)
{
    public static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");

    public static readonly Guid SubPciExpress = new("501a4d13-42af-4429-9fd1-a8218c268e20");

    /// <summary>能效偏好（EPP），0-100。数值越大越偏省电。</summary>
    public static readonly PowerPolicyDefinition Epp =
        new("epp", SubProcessor, new Guid("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"), 0, 100, "能效偏好（EPP）");

    /// <summary>升频模式（Boost），0-4。部分主板只认 0/1，写 2-4 会由系统返回错误码。</summary>
    public static readonly PowerPolicyDefinition BoostMode =
        new("boostMode", SubProcessor, new Guid("be337238-0d82-4146-a960-4f3749d470c7"), 0, 4, "升频模式（Boost）");

    /// <summary>最大处理器状态，50-100。</summary>
    public static readonly PowerPolicyDefinition MaxProcessorState =
        new("maxProcessorState", SubProcessor, new Guid("bc5038f7-23e0-4960-96da-33abaf5935ec"), 50, 100, "最大处理器状态");

    /// <summary>最小处理器状态，0-100。</summary>
    public static readonly PowerPolicyDefinition MinProcessorState =
        new("minProcessorState", SubProcessor, new Guid("893dee8e-2bef-41e0-89c6-b55d0929964c"), 0, 100, "最小处理器状态");

    /// <summary>系统散热方式：0 = 被动（先降频），1 = 主动（先加风扇）。</summary>
    public static readonly PowerPolicyDefinition CoolingPolicy =
        new("coolingPolicy", SubProcessor, new Guid("94d3a615-a899-4ac5-ae2b-e4d8f634367f"), 0, 1, "系统散热方式");

    /// <summary>核心停泊最小核心数（CPMINCORES），0-100。100 = 不停泊。</summary>
    public static readonly PowerPolicyDefinition CoreParkingMin =
        new("coreParkingMin", SubProcessor, new Guid("0cc5b647-c1df-4637-891a-dec35c318583"), 0, 100, "核心停泊最小核心数（CPMINCORES）");

    /// <summary>空闲禁用（C-State）：1 = 禁用空闲，0 = 允许空闲。沿用系统语义，不做取反。</summary>
    public static readonly PowerPolicyDefinition IdleDisable =
        new("idleDisable", SubProcessor, new Guid("5d76a2ca-e8c0-402f-a133-2158492d58ad"), 0, 1, "空闲禁用（C-State）");

    /// <summary>PCIe 链路电源管理（ASPM），0-2。</summary>
    public static readonly PowerPolicyDefinition Aspm =
        new("aspm", SubPciExpress, new Guid("ee12f906-d277-404b-b6da-e5fa1a576df5"), 0, 2, "ASPM");

    public static readonly IReadOnlyList<PowerPolicyDefinition> Definitions =
        [Epp, BoostMode, MaxProcessorState, MinProcessorState, CoolingPolicy, CoreParkingMin, IdleDisable, Aspm];

    public const string NoActiveSchemeMessage = "无法读取当前电源方案";

    /// <summary>值已写入但重新激活失败：用户该做的是重启，而不是重试。</summary>
    public const string ReactivateFailedMessage = "激活失败，请重启系统后生效";

    /// <summary>
    /// 读一份完整快照。永不返回 null：取不到活动方案时各项都带错误，
    /// 让「读失败」与「读到 0」在界面上长得不一样。
    /// </summary>
    public PowerPolicyDto Read()
    {
        var active = power.GetActiveScheme();
        if (active is null)
        {
            return new PowerPolicyDto(
                Guid.Empty,
                string.Empty,
                [.. Definitions.Select(static definition => new PowerPolicyItemDto(
                    definition.Item,
                    false,
                    null,
                    NoActiveSchemeMessage,
                    false,
                    null,
                    NoActiveSchemeMessage))]);
        }

        var scheme = active.Guid;
        var name = string.IsNullOrWhiteSpace(active.FriendlyName)
            ? power.ListAllSchemes().FirstOrDefault(entry => entry.Guid == scheme)?.FriendlyName ?? string.Empty
            : active.FriendlyName;

        var items = new List<PowerPolicyItemDto>(Definitions.Count);
        foreach (var definition in Definitions)
        {
            var (acSupported, ac, acError) = ReadSide(scheme, definition, ac: true);
            var (dcSupported, dc, dcError) = ReadSide(scheme, definition, ac: false);
            items.Add(new PowerPolicyItemDto(definition.Item, acSupported, ac, acError, dcSupported, dc, dcError));
        }

        return new PowerPolicyDto(scheme, name, items);
    }

    /// <summary>
    /// 批量写入。任何一项非法都在本地拒绝、整条请求不写 —— 半份生效的电源策略比完全没生效更难排查。
    /// </summary>
    /// <exception cref="CoreException">项名未知、值越界或没有活动方案。</exception>
    public PowerPolicyApplyDto Apply(PowerPolicyApplyRequest request)
    {
        if (request.Changes.Count == 0)
        {
            throw new CoreException(ErrorCodes.PayloadInvalid, "没有要修改的项。");
        }

        var resolved = new List<(PowerPolicyDefinition Definition, PowerPolicyChange Change)>(request.Changes.Count);
        foreach (var change in request.Changes)
        {
            var definition = Definitions.FirstOrDefault(candidate =>
                string.Equals(candidate.Item, change.Item, StringComparison.OrdinalIgnoreCase))
                ?? throw new CoreException(
                    ErrorCodes.PowerPolicyUnknownItem,
                    $"未知的电源策略项：{change.Item}（可用：{string.Join(",", Definitions.Select(static d => d.Item))}）。");

            if (change.Value < definition.Min || change.Value > definition.Max)
            {
                throw new CoreException(
                    ErrorCodes.PowerPolicyInvalid,
                    $"{definition.Label}超出允许范围（{definition.Min}-{definition.Max}），收到 {change.Value}。");
            }

            if (!change.Ac && !change.Dc)
            {
                throw new CoreException(
                    ErrorCodes.PowerPolicyInvalid,
                    $"{definition.Label}没有指定要写哪一侧（ac / dc 至少选一个）。");
            }

            resolved.Add((definition, change));
        }

        var active = power.GetActiveScheme();
        if (active is null)
        {
            throw new CoreException(ErrorCodes.HardwareUnavailable, NoActiveSchemeMessage);
        }

        var scheme = active.Guid;
        var writes = new List<PowerPolicyWriteDto>(resolved.Count * 2);

        foreach (var (definition, change) in resolved)
        {
            if (change.Ac)
            {
                writes.Add(WriteSide(scheme, definition, ac: true, change.Value));
            }

            if (change.Dc)
            {
                writes.Add(WriteSide(scheme, definition, ac: false, change.Value));
            }
        }

        // 存储值已改但系统仍按旧值调度：必须重新激活同一个方案。
        var reactivated = power.TrySetActiveScheme(scheme, out var reactivateError);
        if (!reactivated)
        {
            log?.Warn($"电源策略已写入方案 {scheme}，但重新激活失败：{reactivateError}");
        }

        log?.Info(
            $"电源策略写入：{string.Join("，", writes.Select(static write =>
                $"{write.Item}/{write.Side}={(write.Success ? write.Value?.ToString() : "失败")}"))}；"
            + $"重新激活={(reactivated ? "成功" : "失败")}。");

        return new PowerPolicyApplyDto(
            writes,
            reactivated,
            reactivated ? null : reactivateError ?? ReactivateFailedMessage);
    }

    private (bool Supported, int? Value, string? Error) ReadSide(
        Guid scheme, PowerPolicyDefinition definition, bool ac)
    {
        if (power.TryReadValue(scheme, definition.SubGroup, definition.Setting, ac, out var value, out var error))
        {
            return (true, (int)value, null);
        }

        return (false, null, DescribeReadFailure(definition, ac, error));
    }

    private PowerPolicyWriteDto WriteSide(
        Guid scheme, PowerPolicyDefinition definition, bool ac, int value)
    {
        var ok = power.TryWriteValue(scheme, definition.SubGroup, definition.Setting, ac, (uint)value, out var error);
        return new PowerPolicyWriteDto(
            definition.Item,
            ac ? "ac" : "dc",
            ok,
            ok ? value : null,
            ok ? null : error ?? $"{ScopeLabel(definition.Label, ac)}写入失败");
    }

    /// <summary>
    /// 读失败的原样文案。带上前缀的原因：不加前缀时电池那一套读失败会报成插电那套出了问题。
    /// </summary>
    private static string DescribeReadFailure(PowerPolicyDefinition definition, bool ac, string? error) =>
        error is null or ""
            ? $"{ScopeLabel(definition.Label, ac)}读取失败"
            : $"{ScopeLabel(definition.Label, ac)}读取失败：{error}";

    private static string ScopeLabel(string label, bool ac) => ac ? label : $"电池{label}";
}
