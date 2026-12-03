using System.Globalization;
using Zentwik.Contracts.Protocol;
using Zentwik.Domain.Ownership;
using Zentwik.Domain.Plans;
using Zentwik.Domain.Power;
using Zentwik.Platform;

namespace Zentwik.Core.Plans;

/// <summary>
/// TDC/EDC 的影子基线（请求值）、拉高判定与功耗墙写入。与账本分开存：
/// 基线既不是前值也不是账本事实，跨整机重启后固件已复位，旧基线不再有效。
/// </summary>
internal sealed class PowerLimitBaselineStore(PlanContext ctx)
{
    private static readonly TimeSpan BootTolerance = TimeSpan.FromMinutes(2);

    private PowerLimitBaseline? _baseline = ctx.Store.Current.PowerLimitBaseline;

    /// <summary>当前有效的 TDC/EDC 影子基线（请求值）；跨开机周期或未声明时为 null。</summary>
    public PowerLimitBaseline? Current => CurrentBaseline();

    /// <summary>落盘用的原始值：即使已跨开机周期失效也照原样保存，避免把清空当成用户操作。</summary>
    public PowerLimitBaseline? Raw => _baseline;

    public void Advance(string field, int value)
    {
        var current = _baseline ?? new PowerLimitBaseline(null, null, ctx.Boot?.BootTimeUtc ?? DateTimeOffset.UtcNow);
        _baseline = field switch
        {
            "tdc" => current with { TdcAmps = value },
            "edc" => current with { EdcAmps = value },
            _ => current,
        };
    }

    /// <summary>
    /// 声明 TDC/EDC 的基线。声明的是<b>请求值</b>：无回读通道，固件是否折算/钳制无法确认，
    /// 所以不能表述为「当前生效值」。两项都为 null 即清空。
    /// </summary>
    public async Task<PowerLimitBaseline?> DeclareAsync(int? tdcAmps, int? edcAmps, CancellationToken ct)
    {
        var baseline = new PowerLimitBaseline(tdcAmps, edcAmps, ctx.Boot?.BootTimeUtc ?? DateTimeOffset.UtcNow);
        _baseline = baseline.IsEmpty ? null : baseline;
        await PersistAsync(ct).ConfigureAwait(false);

        ctx.Log.Info(
            $"声明 TDC/EDC 基线：TDC {FormatInt(tdcAmps) ?? "-"} A，EDC {FormatInt(edcAmps) ?? "-"} A（请求值，非回读值）。");
        return _baseline;
    }

    /// <summary>
    /// 启动时清理上一开机周期的影子基线。必须在场景恢复之前调用：恢复会覆写 LastBootTimeUtc，
    /// 之后再比对就永远相等。这里比的是基线自带的开机时间，不依赖那个字段。
    /// </summary>
    public async Task<bool> ClearStaleAsync(CancellationToken ct)
    {
        if (_baseline is not { } baseline || ctx.Boot is null)
        {
            return false;
        }

        if ((baseline.BootTimeUtc - ctx.Boot.BootTimeUtc).Duration() <= BootTolerance)
        {
            return false;
        }

        _baseline = null;
        await PersistAsync(ct).ConfigureAwait(false);
        ctx.Log.Info("检测到整机重启：TDC/EDC 影子基线已清空（固件已复位，旧基线不再有效）。");
        return true;
    }

    /// <summary>
    /// TDC/EDC 拉高判定：影子基线 → 出厂熔断（仅 TDC 有）→ 无基准。
    /// 拉低与持平直接放行；拉高或无法判断基准时需要调用方显式确认。
    /// </summary>
    /// <remarks>
    /// 基准是「我们认为当前是多少」，不是安全线：熔断值是芯片硬件上限，声明基线是用户自己填的。
    /// 判定只拦「明显是往上加」的情况，不能替代供电与散热裕量评估。
    /// </remarks>
    public PowerLimitRaiseCheck CheckRaise(PowerLimitRequest limits)
    {
        FusedPowerLimits? fused = null;
        var fusedRead = false;

        if (limits.TdcAmps is int tdc)
        {
            if (CurrentBaseline()?.TdcAmps is int shadowTdc)
            {
                if (tdc > shadowTdc)
                {
                    return new PowerLimitRaiseCheck(false, "tdc", tdc, shadowTdc, "shadow",
                        $"请求 TDC {tdc} A 高于声明基线 {shadowTdc} A。");
                }
            }
            else
            {
                if (!fusedRead)
                {
                    fusedRead = true;
                    fused = ctx.PowerLimits is not null && ctx.PowerLimits.TryReadFusedPowerLimits(out var read, out _)
                        ? read
                        : null;
                }

                if (fused?.TdcAmps is int fusedTdc)
                {
                    if (tdc > fusedTdc)
                    {
                        return new PowerLimitRaiseCheck(false, "tdc", tdc, fusedTdc, "fused",
                            $"请求 TDC {tdc} A 高于出厂熔断 {fusedTdc} A（熔断值是芯片硬件上限，不是散热安全线）。");
                    }
                }
                else
                {
                    return new PowerLimitRaiseCheck(false, "tdc", tdc, null, "none",
                        $"未声明 TDC 基线且读不到熔断值，无法判断 {tdc} A 是否属于拉高。");
                }
            }
        }

        if (limits.EdcAmps is int edc)
        {
            if (CurrentBaseline()?.EdcAmps is int shadowEdc)
            {
                if (edc > shadowEdc)
                {
                    return new PowerLimitRaiseCheck(false, "edc", edc, shadowEdc, "shadow",
                        $"请求 EDC {edc} A 高于声明基线 {shadowEdc} A。");
                }
            }
            else
            {
                // 0xD9 是 SOC TDC、0xDB 是 VDD TDC，没有 VDD EDC 熔断命令：EDC 只能靠声明基线。
                return new PowerLimitRaiseCheck(false, "edc", edc, null, "none",
                    $"未声明 EDC 基线（该平台没有 EDC 熔断读数），无法判断 {edc} A 是否属于拉高。");
            }
        }

        return new PowerLimitRaiseCheck(true, null, null, null, null, null);
    }

    /// <summary>
    /// 硬件功耗墙写入。逐项记账、一次下发：provider 的写入是整表命令，但账本按项持有，
    /// 回退时才能只写回某一项。
    /// </summary>
    /// <remarks>
    /// 可选模块未启用、平台不支持、读不到基线一律 Skipped——这是能力缺失，不是方案失败。
    /// 写入后的四态由 provider 给出：Applied 才记成功；Diverged 是固件折算，按未生效记；
    /// Accepted 表示该项没有回读通道，只能记 Unknown，不得冒充成功。
    /// </remarks>
    public IReadOnlyList<TargetOutcome> ApplyLimits(
        CpuTuningPlan plan,
        PowerLimitRequest limits,
        string source,
        int priority,
        bool allowRaise)
    {
        if (limits.IsEmpty)
        {
            return [];
        }

        if (ctx.PowerLimits is null)
        {
            return [Skipped("未装配硬件功耗墙通道。")];
        }

        if (ctx.PowerLimitsEnabled is not null && !ctx.PowerLimitsEnabled())
        {
            return [Skipped("可选模块 power-limits 未启用。")];
        }

        var (availability, availabilityDetail) = ctx.PowerLimits.ProbePowerLimit();
        if (availability != HardwareAvailability.Available)
        {
            return [Skipped(availabilityDetail ?? availability.ToString())];
        }

        if (PowerLimitBounds.Validate(limits) is { } invalid)
        {
            return [Skipped(invalid)];
        }

        if (!ctx.PowerLimits.TryReadCurrentPowerLimits(out var before, out var readError))
        {
            return [Skipped(readError ?? "读取当前功耗墙失败，未写入。")];
        }

        var wanted = new List<(string Target, string Key, int Value, string? Previous)>(4);
        if (limits.FastWatts is int fast)
        {
            wanted.Add(("cpu.power.limit.fast", "fast", fast, FormatInt(before.FastWatts)));
        }

        if (limits.SlowWatts is int slow)
        {
            wanted.Add(("cpu.power.limit.slow", "slow", slow, FormatInt(before.SlowWatts)));
        }

        // TDC/EDC 没有 PM 表读数：只有用户声明过基线才有前值，否则账本记 null、回退如实报「无基线」。
        var shadow = CurrentBaseline();
        var skipped = new List<TargetOutcome>(2);

        if (limits.TdcAmps is int tdc)
        {
            if (RaiseBlocked("tdc", tdc, allowRaise) is { } blockedTdc)
            {
                skipped.Add(blockedTdc);
            }
            else
            {
                wanted.Add(("cpu.power.limit.tdc", "tdc", tdc, FormatInt(shadow?.TdcAmps)));
            }
        }

        if (limits.EdcAmps is int edc)
        {
            if (RaiseBlocked("edc", edc, allowRaise) is { } blockedEdc)
            {
                skipped.Add(blockedEdc);
            }
            else
            {
                wanted.Add(("cpu.power.limit.edc", "edc", edc, FormatInt(shadow?.EdcAmps)));
            }
        }

        var outcomes = new List<TargetOutcome>(wanted.Count + skipped.Count);
        outcomes.AddRange(skipped);

        if (wanted.Count == 0)
        {
            return outcomes;
        }

        var acquired = new List<(string Target, string Key, int Value, string? Previous)>(wanted.Count);

        foreach (var item in wanted)
        {
            var desired = FormatInt(item.Value)!;
            var result = ctx.Ledger.Acquire(item.Target, source, priority, item.Previous, desired, plan.Id, PlanContext.OwnerFor(source));
            if (result is AcquireOutcome.DeniedUserOwned or AcquireOutcome.DeniedLowerPriority)
            {
                outcomes.Add(new TargetOutcome(
                    item.Target,
                    item.Previous,
                    desired,
                    item.Previous,
                    LedgerStatus.Skipped,
                    DenialReason(result)));
                continue;
            }

            acquired.Add((item.Target, item.Key, item.Value, item.Previous));
        }

        if (acquired.Count == 0)
        {
            return outcomes;
        }

        var applied = ctx.PowerLimits.ApplyPowerLimits(limits);
        if (applied.RejectedReason is { } rejected)
        {
            foreach (var item in acquired)
            {
                ctx.Ledger.Fail(item.Target, rejected);
                outcomes.Add(OutcomeFromLedger(item.Target));
            }

            return outcomes;
        }

        var byKey = applied.Items.ToDictionary(static item => item.Item, StringComparer.OrdinalIgnoreCase);
        foreach (var item in acquired)
        {
            if (!byKey.TryGetValue(item.Key, out var write))
            {
                ctx.Ledger.MarkUnknown(item.Target, "提供者没有回报该项结果。");
                outcomes.Add(OutcomeFromLedger(item.Target));
                continue;
            }

            var detail = write.Detail ?? $"请求 {write.Requested}，回读 {(write.Actual is { } actual ? actual.ToString(CultureInfo.InvariantCulture) : "无")}。";
            switch (write.State)
            {
                case PowerLimitWriteState.Applied when write.Actual is { } value:
                    ctx.Ledger.Commit(item.Target, FormatInt(value)!);
                    break;
                case PowerLimitWriteState.Diverged when write.Actual is { } diverged:
                    // 固件按自身比例折算：写下去的值确实变了，但没到请求值。
                    // 这不是失败（硬件改了），也不是成功（没到期望），按「结果未知」持有，才回退得回去。
                    ctx.Ledger.Commit(item.Target, FormatInt(diverged)!);
                    ctx.Ledger.MarkUnknown(item.Target, $"固件折算：{detail}");
                    break;
                case PowerLimitWriteState.Accepted:
                    ctx.Ledger.MarkUnknown(item.Target, $"该通道无回读，SMU 已接受请求：{detail}");
                    break;
                default:
                    ctx.Ledger.Fail(item.Target, detail);
                    break;
            }

            if (item.Previous is null)
            {
                // 没有声明基线：可以写，但没有可回退的起点，不能让 revert 假装能恢复。
                var accepted = (write.Detail ?? "写入已接受").TrimEnd('。', '.');
                ctx.Ledger.MarkNotRestorable(item.Target, $"{accepted}；该项没有可回退的基线读数。");
            }
            else if (IsUnverified(item.Target) && write.State != PowerLimitWriteState.Rejected)
            {
                // 有基线且写下去了：影子推进到本次请求值。PreviousValue 不动，否则 revert 会把本次写入当基线。
                Advance(item.Key, item.Value);
            }

            outcomes.Add(OutcomeFromLedger(item.Target));
        }

        return outcomes;
    }

    /// <summary>
    /// 把某一项写回目标值。目标值是 PM 表里的读数，而写入接口吃的是请求值：
    /// 固件会按自身比例折算（本机实测请求 125 W 回读 100 W），直接把回读值当请求写会欠写。
    /// 所以按本次观测到的比例反推下一次请求，最多 3 次，收敛不了就如实报失败。
    /// </summary>
    public (string? Actual, string? Error) Restore(string field, int target)
    {
        if (!Available(out var error))
        {
            return (null, error);
        }

        var request = target;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var result = ctx.PowerLimits!.ApplyPowerLimits(RequestFor(field, request));
            if (result.RejectedReason is { } rejected)
            {
                return (null, rejected);
            }

            var write = result.Items.FirstOrDefault(item => string.Equals(item.Item, field, StringComparison.OrdinalIgnoreCase));
            if (write is null)
            {
                return (null, "提供者没有回报该项结果。");
            }

            if (write.Actual is not { } actual)
            {
                return (null, write.Detail ?? "该通道无回读，无法确认是否恢复。");
            }

            if (actual == target)
            {
                return (FormatInt(actual), null);
            }

            if (request <= 0 || actual <= 0)
            {
                break;
            }

            var next = (int)Math.Round(target * (double)request / actual, MidpointRounding.AwayFromZero);
            if (next == request)
            {
                break;
            }

            request = Math.Clamp(next, PowerLimitBounds.MinWatts, PowerLimitBounds.MaxWatts);
        }

        return (null, $"回退后回读仍不等于 {target}（最后一次请求 {request}）。");
    }

    /// <summary>
    /// 写一次基线值就结束：TDC/EDC 没有回读通道，返回值里没有「实际值」可给。
    /// 未被拒即视为写下去了（由调用方记「未确认」），被拒则如实报错并保留条目等待重试。
    /// </summary>
    public (string? Actual, string? Error) RestoreUnconfirmed(string field, int value)
    {
        if (!Available(out var error))
        {
            return (null, error);
        }

        var result = ctx.PowerLimits!.ApplyPowerLimits(RequestFor(field, value));
        if (result.RejectedReason is { } rejected)
        {
            return (null, rejected);
        }

        var write = result.Items.FirstOrDefault(item => string.Equals(item.Item, field, StringComparison.OrdinalIgnoreCase));
        if (write is null)
        {
            return (null, "提供者没有回报该项结果。");
        }

        if (write.State == PowerLimitWriteState.Rejected)
        {
            return (null, write.Detail ?? "写入被拒。");
        }

        // 写下去了但没有回读：影子基线跟着走，下次 apply 才有前值。
        Advance(field, value);
        return (null, null);
    }

    /// <summary>读取 FAST/SLOW 当前值。TDC/EDC 没有 PM 表读数，返回 null 让核对跳过。</summary>
    public string? Read(string field)
    {
        if (ctx.PowerLimits is null || !ctx.PowerLimits.TryReadCurrentPowerLimits(out var current, out _))
        {
            return null;
        }

        return field switch
        {
            "fast" => FormatInt(current.FastWatts),
            "slow" => FormatInt(current.SlowWatts),
            _ => null,
        };
    }

    public static bool IsUnverified(string target) =>
        string.Equals(target, "cpu.power.limit.tdc", StringComparison.Ordinal)
        || string.Equals(target, "cpu.power.limit.edc", StringComparison.Ordinal);

    /// <summary>功耗墙目标名 → 单项。返回 false 表示不是功耗墙目标。</summary>
    public static bool TryParseTarget(string target, out string field)
    {
        field = string.Empty;
        const string prefix = "cpu.power.limit.";
        if (!target.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = target[prefix.Length..];
        if (candidate is not ("fast" or "slow" or "tdc" or "edc"))
        {
            return false;
        }

        field = candidate;
        return true;
    }

    public static string? FormatInt(int? value) => value?.ToString(CultureInfo.InvariantCulture);

    private bool Available(out string? error)
    {
        error = null;
        if (ctx.PowerLimits is null)
        {
            error = "未装配硬件功耗墙通道。";
            return false;
        }

        if (ctx.PowerLimitsEnabled is not null && !ctx.PowerLimitsEnabled())
        {
            error = "可选模块 power-limits 未启用。";
            return false;
        }

        return true;
    }

    private PowerLimitBaseline? CurrentBaseline()
    {
        if (_baseline is not { } baseline || baseline.IsEmpty)
        {
            return null;
        }

        if (ctx.Boot is not null && (baseline.BootTimeUtc - ctx.Boot.BootTimeUtc).Duration() > BootTolerance)
        {
            return null;
        }

        return baseline;
    }

    /// <summary>被拦时返回一条 Skipped 结果；放行返回 null。</summary>
    private TargetOutcome? RaiseBlocked(string field, int value, bool allowRaise)
    {
        if (allowRaise)
        {
            return null;
        }

        var single = field == "tdc"
            ? new PowerLimitRequest(null, null, value, null)
            : new PowerLimitRequest(null, null, null, value);
        var check = CheckRaise(single);
        if (check.Allowed)
        {
            return null;
        }

        var target = field == "tdc" ? "cpu.power.limit.tdc" : "cpu.power.limit.edc";
        return new TargetOutcome(target, null, FormatInt(value), null, LedgerStatus.Skipped, check.Reason);
    }

    private static TargetOutcome Skipped(string reason) =>
        new("cpu.power.limit", null, null, null, LedgerStatus.Skipped, reason);

    private static PowerLimitRequest RequestFor(string field, int value) => field switch
    {
        "fast" => new PowerLimitRequest(value, null, null, null),
        "slow" => new PowerLimitRequest(null, value, null, null),
        "tdc" => new PowerLimitRequest(null, null, value, null),
        _ => new PowerLimitRequest(null, null, null, value),
    };

    private static string DenialReason(AcquireOutcome outcome) => outcome switch
    {
        AcquireOutcome.DeniedUserOwned => "用户已接管。",
        AcquireOutcome.DeniedLowerPriority => "更高优先级场景持有。",
        _ => "调度目标不可用。",
    };

    private TargetOutcome OutcomeFromLedger(string target)
    {
        var entry = ctx.Ledger.Get(target);
        return entry is null
            ? new TargetOutcome(target, null, null, null, LedgerStatus.Skipped, "账本缺少记录。")
            : new TargetOutcome(target, entry.PreviousValue, entry.DesiredValue, entry.ActualValue, entry.Status, entry.Failure);
    }

    private Task PersistAsync(CancellationToken ct) =>
        ctx.Store.UpdateAsync(document => document with { PowerLimitBaseline = _baseline }, ct);
}
