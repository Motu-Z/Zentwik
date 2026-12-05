using System.Globalization;
using Zentwik.Contracts.Model;
using Zentwik.Platform;

namespace Zentwik.Core.Plans;

/// <summary>
/// TDC/EDC 的影子基线（请求值）、拉高判定与功耗墙写入。与账本分开存：
/// 基线既不是前值也不是账本事实，跨整机重启后固件已复位，旧基线不再有效。
/// </summary>
public sealed partial class PlanService
{
    private static readonly TimeSpan BootTolerance = TimeSpan.FromMinutes(2);

    private PowerLimitBaseline? _baseline;

    /// <summary>当前有效的 TDC/EDC 影子基线（请求值）；跨开机周期或未声明时为 null。</summary>
    public PowerLimitBaseline? PowerBaseline => CurrentPowerBaseline();

    /// <summary>落盘用的原始值：即使已跨开机周期失效也照原样保存，避免把清空当成用户操作。</summary>
    public PowerLimitBaseline? RawPowerBaseline => _baseline;

    /// <summary>
    /// 声明 TDC/EDC 的基线。声明的是<b>请求值</b>：无回读通道，固件是否折算/钳制无法确认，
    /// 所以不能表述为「当前生效值」。两项都为 null 即清空。
    /// </summary>
    public async Task<PowerLimitBaseline?> DeclarePowerBaselineAsync(int? tdcAmps, int? edcAmps, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var baseline = new PowerLimitBaseline(tdcAmps, edcAmps, _boot?.BootTimeUtc ?? DateTimeOffset.UtcNow);
            _baseline = baseline.IsEmpty ? null : baseline;
            await PersistLedgerAsync(ct).ConfigureAwait(false);

            _log.Info(
                $"声明 TDC/EDC 基线：TDC {FormatInt(tdcAmps) ?? "-"} A，EDC {FormatInt(edcAmps) ?? "-"} A（请求值，非回读值）。");
            return _baseline;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 启动时清理上一开机周期的影子基线。必须在场景恢复之前调用：恢复会覆写 LastBootTimeUtc，
    /// 之后再比对就永远相等。这里比的是基线自带的开机时间，不依赖那个字段。
    /// </summary>
    public async Task<bool> ClearStalePowerBaselineAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_baseline is not { } baseline || _boot is null)
            {
                return false;
            }

            if ((baseline.BootTimeUtc - _boot.BootTimeUtc).Duration() <= BootTolerance)
            {
                return false;
            }

            _baseline = null;
            await PersistLedgerAsync(ct).ConfigureAwait(false);
            _log.Info("检测到整机重启：TDC/EDC 影子基线已清空（固件已复位，旧基线不再有效）。");
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// TDC/EDC 拉高判定：影子基线 → 出厂熔断（仅 TDC 有）→ 无基准。
    /// 拉低与持平直接放行；拉高或无法判断基准时需要调用方显式确认。
    /// </summary>
    /// <remarks>
    /// 基准是「我们认为当前是多少」，不是安全线：熔断值是芯片硬件上限，声明基线是用户自己填的。
    /// 判定只拦「明显是往上加」的情况，不能替代供电与散热裕量评估。
    /// </remarks>
    public PowerLimitRaiseCheck CheckPowerLimitRaise(PowerLimitRequest limits)
    {
        FusedPowerLimits? fused = null;
        var fusedRead = false;

        if (limits.TdcAmps is int tdc)
        {
            if (CurrentPowerBaseline()?.TdcAmps is int shadowTdc)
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
                    fused = _powerLimitProvider is not null && _powerLimitProvider.TryReadFusedPowerLimits(out var read, out _)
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
            if (CurrentPowerBaseline()?.EdcAmps is int shadowEdc)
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
    /// 开关关闭、平台不支持、读不到基线一律 Skipped——这是能力缺失，不是方案失败。
    /// 写入后的四态由 provider 给出：Applied 才记成功；Diverged 是固件折算，按未生效记；
    /// Accepted 表示该项没有回读通道，只能记 Unknown，不得冒充成功。
    /// </remarks>
    private IReadOnlyList<TargetOutcome> ApplyPowerLimits(
        CpuTuningPlan plan,
        PowerLimitRequest limits,
        string source,
        bool allowRaise)
    {
        if (limits.IsEmpty)
        {
            return [];
        }

        if (_powerLimitProvider is null)
        {
            return [Skipped("未装配硬件功耗墙通道。")];
        }

        if (_powerLimitsEnabled is not null && !_powerLimitsEnabled())
        {
            return [Skipped("硬件功耗墙开关未开启。")];
        }

        var (availability, availabilityDetail) = _powerLimitProvider.ProbePowerLimit();
        if (availability != HardwareAvailability.Available)
        {
            return [Skipped(availabilityDetail ?? availability.ToString())];
        }

        if (PowerLimitBounds.Validate(limits) is { } invalid)
        {
            return [Skipped(invalid)];
        }

        if (!_powerLimitProvider.TryReadCurrentPowerLimits(out var before, out var readError))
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
        var shadow = CurrentPowerBaseline();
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

        foreach (var item in wanted)
        {
            _ledger.Begin(item.Target, source, item.Previous, FormatInt(item.Value)!, plan.Id);
        }

        var applied = _powerLimitProvider.ApplyPowerLimits(limits);
        if (applied.RejectedReason is { } rejected)
        {
            foreach (var item in wanted)
            {
                _ledger.Fail(item.Target, rejected);
                outcomes.Add(OutcomeFromLedger(item.Target));
            }

            return outcomes;
        }

        var byKey = applied.Items.ToDictionary(static item => item.Item, StringComparer.OrdinalIgnoreCase);
        foreach (var item in wanted)
        {
            if (!byKey.TryGetValue(item.Key, out var write))
            {
                _ledger.MarkUnknown(item.Target, "提供者没有回报该项结果。");
                outcomes.Add(OutcomeFromLedger(item.Target));
                continue;
            }

            var detail = write.Detail ?? $"请求 {write.Requested}，回读 {(write.Actual is { } actual ? actual.ToString(CultureInfo.InvariantCulture) : "无")}。";
            switch (write.State)
            {
                case PowerLimitWriteState.Applied when write.Actual is { } value:
                    _ledger.Commit(item.Target, FormatInt(value)!);
                    break;
                case PowerLimitWriteState.Diverged when write.Actual is { } diverged:
                    // 固件按自身比例折算：写下去的值确实变了，但没到请求值。
                    // 这不是失败（硬件改了），也不是成功（没到期望），按「结果未知」持有，才回退得回去。
                    _ledger.Commit(item.Target, FormatInt(diverged)!);
                    _ledger.MarkUnknown(item.Target, $"固件折算：{detail}");
                    break;
                case PowerLimitWriteState.Accepted:
                    _ledger.MarkUnknown(item.Target, $"该通道无回读，SMU 已接受请求：{detail}");
                    break;
                default:
                    _ledger.Fail(item.Target, detail);
                    break;
            }

            if (item.Previous is null)
            {
                // 没有声明基线：可以写，但没有可回退的起点，不能让 revert 假装能恢复。
                var accepted = (write.Detail ?? "写入已接受").TrimEnd('。', '.');
                _ledger.MarkNotRestorable(item.Target, $"{accepted}；该项没有可回退的基线读数。");
            }
            else if (IsUnverifiedPowerLimit(item.Target) && write.State != PowerLimitWriteState.Rejected)
            {
                // 有基线且写下去了：影子推进到本次请求值。PreviousValue 不动，否则 revert 会把本次写入当基线。
                AdvancePowerBaseline(item.Key, item.Value);
            }

            outcomes.Add(OutcomeFromLedger(item.Target));
        }

        return outcomes;
    }

    private void AdvancePowerBaseline(string field, int value)
    {
        var current = _baseline ?? new PowerLimitBaseline(null, null, _boot?.BootTimeUtc ?? DateTimeOffset.UtcNow);
        _baseline = field switch
        {
            "tdc" => current with { TdcAmps = value },
            "edc" => current with { EdcAmps = value },
            _ => current,
        };
    }

    /// <summary>
    /// 把某一项写回目标值。目标值是 PM 表里的读数，而写入接口吃的是请求值：
    /// 固件会按自身比例折算（本机实测请求 125 W 回读 100 W），直接把回读值当请求写会欠写。
    /// 所以按本次观测到的比例反推下一次请求，最多 3 次，收敛不了就如实报失败。
    /// </summary>
    private (string? Actual, string? Error) RestorePowerLimit(string field, int target)
    {
        if (!PowerLimitAvailable(out var error))
        {
            return (null, error);
        }

        var request = target;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var result = _powerLimitProvider!.ApplyPowerLimits(RequestFor(field, request));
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
    private (string? Actual, string? Error) RestorePowerLimitUnconfirmed(string field, int value)
    {
        if (!PowerLimitAvailable(out var error))
        {
            return (null, error);
        }

        var result = _powerLimitProvider!.ApplyPowerLimits(RequestFor(field, value));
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
        AdvancePowerBaseline(field, value);
        return (null, null);
    }

    /// <summary>读取 FAST/SLOW 当前值。TDC/EDC 没有 PM 表读数，返回 null 让核对跳过。</summary>
    private string? ReadPowerLimit(string field)
    {
        if (_powerLimitProvider is null || !_powerLimitProvider.TryReadCurrentPowerLimits(out var current, out _))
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

    private static bool IsUnverifiedPowerLimit(string target) =>
        string.Equals(target, "cpu.power.limit.tdc", StringComparison.Ordinal)
        || string.Equals(target, "cpu.power.limit.edc", StringComparison.Ordinal);

    /// <summary>功耗墙目标名 → 单项。返回 false 表示不是功耗墙目标。</summary>
    private static bool TryParsePowerLimitTarget(string target, out string field)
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

    private static string? FormatInt(int? value) => value?.ToString(CultureInfo.InvariantCulture);

    private bool PowerLimitAvailable(out string? error)
    {
        error = null;
        if (_powerLimitProvider is null)
        {
            error = "未装配硬件功耗墙通道。";
            return false;
        }

        if (_powerLimitsEnabled is not null && !_powerLimitsEnabled())
        {
            error = "硬件功耗墙开关未开启。";
            return false;
        }

        return true;
    }

    private PowerLimitBaseline? CurrentPowerBaseline()
    {
        if (_baseline is not { } baseline || baseline.IsEmpty)
        {
            return null;
        }

        if (_boot is not null && (baseline.BootTimeUtc - _boot.BootTimeUtc).Duration() > BootTolerance)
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
        var check = CheckPowerLimitRaise(single);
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

    private TargetOutcome OutcomeFromLedger(string target)
    {
        var entry = _ledger.Get(target);
        return entry is null
            ? new TargetOutcome(target, null, null, null, LedgerStatus.Skipped, "账本缺少记录。")
            : new TargetOutcome(target, entry.PreviousValue, entry.DesiredValue, entry.ActualValue, entry.Status, entry.Failure);
    }
}

/// <summary>
/// TDC/EDC 拉高判定结果。<c>Reason</c> 给 CLI/日志；界面用结构字段拼三语文案。
/// <c>ReferenceSource</c>：shadow（声明基线）/ fused（出厂熔断）/ none（无基准）。
/// </summary>
public sealed record PowerLimitRaiseCheck(
    bool Allowed,
    string? Field,
    int? Requested,
    int? Reference,
    string? ReferenceSource,
    string? Reason);
