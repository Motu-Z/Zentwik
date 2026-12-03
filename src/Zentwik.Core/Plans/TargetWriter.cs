using System.Globalization;
using Zentwik.Domain.Ownership;
using Zentwik.Domain.Plans;
using Zentwik.Platform;

namespace Zentwik.Core.Plans;

/// <summary>
/// 设备级目标的唯一写入口：取所有权 → 写 → 回读 → 记账。界面直写与方案应用共用这一条路径，
/// 差别只在记账方式（直写记 User，方案记 Scene/Plan）。
/// </summary>
internal sealed class TargetWriter(PlanContext ctx, PowerLimitBaselineStore powerLimits)
{
    public static readonly Func<string, string, bool> FMaxEquivalent = FMaxTolerance.Within;

    public static readonly Func<string, string, bool> IntelEquivalent = IntelVoltageTolerance.Within;

    /// <summary>方案目标：所有权由账本判定，回读一致才记 Applied。</summary>
    public TargetOutcome Apply(
        string target,
        string planId,
        string source,
        int priority,
        string? current,
        string desired,
        Func<string?> write,
        Func<string?> readBack,
        Func<string, string, bool>? equivalent = null)
    {
        var acquired = ctx.Ledger.Acquire(target, source, priority, current, desired, planId, PlanContext.OwnerFor(source));
        if (acquired == AcquireOutcome.DeniedUserOwned)
        {
            return new TargetOutcome(target, current, desired, current, LedgerStatus.Skipped, "用户已接管。");
        }

        if (acquired == AcquireOutcome.DeniedLowerPriority)
        {
            return new TargetOutcome(target, current, desired, current, LedgerStatus.Skipped, "更高优先级场景持有。");
        }

        if (string.Equals(current, desired, StringComparison.Ordinal))
        {
            ctx.Ledger.Commit(target, desired);
            return new TargetOutcome(target, current, desired, desired, LedgerStatus.Applied, null);
        }

        var writeError = write();
        if (writeError is not null)
        {
            ctx.Ledger.Fail(target, writeError);
            return new TargetOutcome(target, current, desired, null, LedgerStatus.Failed, writeError);
        }

        var actual = readBack();
        if (actual is null)
        {
            ctx.Ledger.Fail(target, "回读失败。");
            return new TargetOutcome(target, current, desired, null, LedgerStatus.Failed, "回读失败。");
        }

        ctx.Ledger.Commit(target, actual, equivalent);
        return Matches(actual, desired, equivalent)
            ? new TargetOutcome(target, current, desired, actual, LedgerStatus.Applied, null)
            : new TargetOutcome(target, current, desired, actual, LedgerStatus.Failed,
                $"回读值 {actual} 与期望 {desired} 不一致。");
    }

    /// <summary>
    /// 界面直写：写前记实际值，回读一致记 Owner=User 且不可回退；不一致记 Failed 但保留读到的值。
    /// 直写不参与方案回退，只用于展示「改前/改后」以及挡住场景覆盖。
    /// </summary>
    public TargetOutcome ApplyDirect(
        string target,
        string? previous,
        string desired,
        Func<string?> write,
        Func<string?> readBack,
        Func<string, string, bool>? equivalent = null)
    {
        var writeError = write();
        if (writeError is not null)
        {
            ctx.Ledger.MarkUserDirectWrite(target, previous, previous ?? string.Empty);
            ctx.Ledger.Fail(target, writeError);
            return new TargetOutcome(target, previous, desired, previous, LedgerStatus.Failed, writeError);
        }

        return CommitDirect(target, previous, desired, readBack(), equivalent);
    }

    /// <summary>
    /// 批量写入后的逐项裁决：一次回读覆盖多个目标时复用这一条，避免每项再读一遍硬件。
    /// </summary>
    public TargetOutcome CommitDirect(
        string target,
        string? previous,
        string desired,
        string? actual,
        Func<string, string, bool>? equivalent = null)
    {
        if (actual is null)
        {
            ctx.Ledger.MarkUserDirectWrite(target, previous, previous ?? string.Empty);
            ctx.Ledger.MarkUnknown(target, "写入后读不到回读，无法确认是否生效。");
            return new TargetOutcome(target, previous, desired, null, LedgerStatus.Unknown, "写入后读不到回读，无法确认是否生效。");
        }

        ctx.Ledger.MarkUserDirectWrite(target, previous, actual);
        if (!Matches(actual, desired, equivalent))
        {
            var reason = $"回读 {actual} 与写入 {desired} 不一致（固件钳回或拒绝）。";
            ctx.Ledger.Fail(target, reason);
            return new TargetOutcome(target, previous, desired, actual, LedgerStatus.Failed, reason);
        }

        return new TargetOutcome(target, previous, desired, actual, LedgerStatus.Applied, null);
    }

    /// <summary>把一个仍归自己持有的账本项写回前值。</summary>
    public (string? Actual, string? Error) Restore(LedgerEntry entry)
    {
        if (entry.PreviousValue is null)
        {
            return (null, "缺少前值，无法回退。");
        }

        if (string.Equals(entry.Target, "cpu.intel.voltage", StringComparison.Ordinal))
        {
            if (ctx.Intel is null)
            {
                return (null, "未装配 Intel MSR 调校通道。");
            }

            if (!int.TryParse(entry.PreviousValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prevMv))
            {
                return (null, "前值不是整数电压偏移。");
            }

            if (!ctx.Intel.TryWriteVoltageOffset(prevMv, out var error))
            {
                return (null, error);
            }

            return ctx.Intel.TryRead(out var actual, out _)
                ? (actual.VoltageOffsetMillivolts.ToString(CultureInfo.InvariantCulture), null)
                : (null, "回读失败。");
        }

        if (string.Equals(entry.Target, "cpu.fmax", StringComparison.Ordinal))
        {
            if (ctx.Tuning is not IFMaxTuningProvider fmax)
            {
                return (null, "当前调校通道不支持 FMax 回退。");
            }

            if (!int.TryParse(entry.PreviousValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prevMhz))
            {
                return (null, "前值不是整数频率。");
            }

            if (fmax.TryWriteFMax(prevMhz, out var error) != FMaxWriteResult.Applied)
            {
                return (null, error);
            }

            return fmax.TryReadFMax(out var actual, out _)
                ? (actual.ToString(CultureInfo.InvariantCulture), null)
                : (null, "回读失败。");
        }

        if (TryParseCurveShaperTarget(entry.Target, out var csTier))
        {
            if (!TryParseCurveShaperTriple(entry.PreviousValue, out var csLow, out var csMedium, out var csHigh))
            {
                return (null, "Curve Shaper 前值格式非法。");
            }

            if (ctx.Tuning is not ICurveShaperProvider csProvider)
            {
                return (null, "当前调校通道不支持 Curve Shaper。");
            }

            return csProvider.TryWriteCurveShaperTier(csTier, csLow, csMedium, csHigh, out var csError)
                ? (entry.PreviousValue, null)
                : (null, csError);
        }

        if (entry.Target.StartsWith("cpu.co.", StringComparison.Ordinal))
        {
            if (!int.TryParse(entry.Target["cpu.co.".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var core)
                || !int.TryParse(entry.PreviousValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milli))
            {
                return (null, "目标格式非法。");
            }

            return ctx.Tuning.TryWriteOffset(core, milli, out var error)
                ? (ReadCoreOffset(core), null)
                : (null, error);
        }

        if (PowerLimitBaselineStore.TryParseTarget(entry.Target, out var limitField))
        {
            if (!int.TryParse(entry.PreviousValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prevLimit))
            {
                return (null, "功耗墙前值未知，无法回退。");
            }

            // TDC/EDC 没有回读通道：写一次基线值就结束，结果由调用方按「未确认」记账。
            return PowerLimitBaselineStore.IsUnverified(entry.Target)
                ? powerLimits.RestoreUnconfirmed(limitField, prevLimit)
                : powerLimits.Restore(limitField, prevLimit);
        }

        if (string.Equals(entry.Target, "power.active", StringComparison.Ordinal))
        {
            if (!Guid.TryParse(entry.PreviousValue, out var scheme))
            {
                return (null, "前值不是方案 GUID。");
            }

            return ctx.Power.TrySetActiveScheme(scheme, out var error)
                ? (ctx.Power.GetActiveScheme()?.Guid.ToString("D"), null)
                : (null, error);
        }

        if (TryParsePowerTarget(entry.Target, out var schemeId, out var subGroup, out var setting, out var ac))
        {
            if (!uint.TryParse(entry.PreviousValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return (null, "前值不是整数。");
            }

            if (!ctx.Power.TryWriteValue(schemeId, subGroup, setting, ac, value, out var error))
            {
                return (null, error);
            }

            return ctx.Power.TryReadValue(schemeId, subGroup, setting, ac, out var actual, out _)
                ? (actual.ToString(CultureInfo.InvariantCulture), null)
                : (null, "回读失败。");
        }

        return (null, "未知目标类型。");
    }

    /// <summary>读当前实际值，用于重启核对与漂移检测。读不到返回 null（不冒充失败）。</summary>
    public string? Read(string target, IReadOnlyList<CoreOffset>? offsets)
    {
        if (string.Equals(target, "cpu.intel.voltage", StringComparison.Ordinal))
        {
            return ctx.Intel is not null && ctx.Intel.TryRead(out var actual, out _)
                ? actual.VoltageOffsetMillivolts.ToString(CultureInfo.InvariantCulture)
                : null;
        }

        if (string.Equals(target, "cpu.fmax", StringComparison.Ordinal))
        {
            return ctx.Tuning is IFMaxTuningProvider fmax && fmax.TryReadFMax(out var actual, out _)
                ? actual.ToString(CultureInfo.InvariantCulture)
                : null;
        }

        if (target.StartsWith("cpu.co.", StringComparison.Ordinal))
        {
            if (offsets is null
                || !int.TryParse(target["cpu.co.".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var core))
            {
                return null;
            }

            var match = offsets.FirstOrDefault(offset => offset.Core == core);
            return match is null ? null : match.Offset.ToString(CultureInfo.InvariantCulture);
        }

        if (TryParseCurveShaperTarget(target, out var csTier))
        {
            // 与写入/回退同一格式 "低,中,高"：重启核对与漂移检测据此比对 DesiredValue/ActualValue。
            return ctx.Tuning is ICurveShaperProvider csProvider
                   && csProvider.TryProbeCurveShaper(out var csValues, out _)
                ? FormatCurveShaperTriple(csValues, csTier)
                : null;
        }

        if (PowerLimitBaselineStore.TryParseTarget(target, out var limitField))
        {
            return powerLimits.Read(limitField);
        }

        if (string.Equals(target, "power.active", StringComparison.Ordinal))
        {
            return ctx.Power.GetActiveScheme()?.Guid.ToString("D");
        }

        if (TryParsePowerTarget(target, out var scheme, out var subGroup, out var setting, out var ac))
        {
            return ctx.Power.TryReadValue(scheme, subGroup, setting, ac, out var value, out _)
                ? value.ToString(CultureInfo.InvariantCulture)
                : null;
        }

        return null;
    }

    /// <summary>重放一个仍应生效的期望值（重启核对用）。</summary>
    public (string? Actual, string? Error) Reapply(string target, string desired)
    {
        // CS 的期望值是 "低,中,高" 三元组，不是整数：必须在整数解析之前处理。
        if (TryParseCurveShaperTarget(target, out var tier))
        {
            if (ctx.Tuning is not ICurveShaperProvider csProvider
                || !TryParseCurveShaperTriple(desired, out var csLow, out var csMedium, out var csHigh))
            {
                return (null, "Curve Shaper 目标无法重放。");
            }

            return csProvider.TryWriteCurveShaperTier(tier, csLow, csMedium, csHigh, out var csError)
                ? (desired, null)
                : (null, csError);
        }

        if (!int.TryParse(desired, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return (null, "期望值不是整数。");
        }

        if (PowerLimitBaselineStore.TryParseTarget(target, out var limitField))
        {
            return powerLimits.Restore(limitField, value);
        }

        if (target.StartsWith("cpu.co.", StringComparison.Ordinal))
        {
            if (!int.TryParse(target["cpu.co.".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var core))
            {
                return (null, "目标格式非法。");
            }

            return ctx.Tuning.TryWriteOffset(core, value, out var error)
                ? (ReadCoreOffset(core), null)
                : (null, error);
        }

        if (string.Equals(target, "cpu.fmax", StringComparison.Ordinal))
        {
            if (ctx.Tuning is not IFMaxTuningProvider fmax)
            {
                return (null, "当前调校通道不支持 FMax 写入。");
            }

            return fmax.TryWriteFMax(value, out var error) == FMaxWriteResult.Applied
                   && fmax.TryReadFMax(out var actual, out _)
                ? (actual.ToString(CultureInfo.InvariantCulture), null)
                : (null, error ?? "FMax 写入未被接受。");
        }

        if (string.Equals(target, "cpu.intel.voltage", StringComparison.Ordinal))
        {
            if (ctx.Intel is null)
            {
                return (null, "未装配 Intel MSR 调校通道。");
            }

            return ctx.Intel.TryWriteVoltageOffset(value, out var error) && ctx.Intel.TryRead(out var actual, out _)
                ? (actual.VoltageOffsetMillivolts.ToString(CultureInfo.InvariantCulture), null)
                : (null, error ?? "Intel 电压偏移写入未被接受。");
        }

        return (null, "未知目标类型。");
    }

    public static bool IsResumeTarget(string target) =>
        target.StartsWith("cpu.co.", StringComparison.Ordinal)
        || string.Equals(target, "cpu.fmax", StringComparison.Ordinal)
        || target.StartsWith("cs.tier.", StringComparison.Ordinal)
        || string.Equals(target, "cpu.intel.voltage", StringComparison.Ordinal)
        || target.StartsWith("cpu.power.limit.", StringComparison.Ordinal);

    // 回读有量化误差的通道必须给容差，否则重启核对会把 1 mV 的定点舍入当成外部改动。
    public static Func<string, string, bool>? EquivalentFor(string target) => target switch
    {
        "cpu.fmax" => FMaxEquivalent,
        "cpu.intel.voltage" => IntelEquivalent,
        _ => null,
    };

    public static bool Matches(string actual, string desired, Func<string, string, bool>? equivalent) =>
        equivalent is null
            ? string.Equals(actual, desired, StringComparison.Ordinal)
            : equivalent(actual, desired);

    public string? ReadCoreOffset(int core)
    {
        if (!ctx.Tuning.TryReadOffsets(out var offsets, out _))
        {
            return null;
        }

        var match = offsets.FirstOrDefault(offset => offset.Core == core);
        return match is null ? null : match.Offset.ToString(CultureInfo.InvariantCulture);
    }

    public static bool TryParseCurveShaperTarget(string target, out int tier)
    {
        tier = 0;
        return target.StartsWith("cs.tier.", StringComparison.Ordinal)
            && int.TryParse(target["cs.tier.".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out tier);
    }

    public static bool TryParseCurveShaperTriple(string? text, out int low, out int medium, out int high)
    {
        low = medium = high = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Split(',');
        return parts.Length == 3
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out low)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out medium)
            && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out high);
    }

    /// <summary>Curve Shaper 单个频段的账本格式 "低,中,高"，写入/回读/核对三处必须一致。</summary>
    public static string FormatCurveShaperTriple(CurveShaperValues values, int tier) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{values[tier, 0]},{values[tier, 1]},{values[tier, 2]}");

    /// <summary>回读值与期望值按数值比较：写入方可能返回不同位宽的十六进制文本。</summary>
    public static bool SameMask(string? actual, string? desired) =>
        TryParseHexMask(actual, out var a) && TryParseHexMask(desired, out var d) && a == d;

    public static bool TryParseHexMask(string? text, out ulong value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            span = span[2..];
        }

        return ulong.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    public static string TargetName(Guid scheme, Guid subGroup, Guid setting, bool ac) =>
        $"power.setting.{scheme:D}.{subGroup:D}.{setting:D}.{(ac ? "ac" : "dc")}";

    public static bool TryParsePowerTarget(
        string target,
        out Guid scheme,
        out Guid subGroup,
        out Guid setting,
        out bool ac)
    {
        scheme = Guid.Empty;
        subGroup = Guid.Empty;
        setting = Guid.Empty;
        ac = true;

        if (!target.StartsWith("power.setting.", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = target["power.setting.".Length..].Split('.');
        if (parts.Length != 4
            || parts[3] is not ("ac" or "dc")
            || !Guid.TryParse(parts[0], out scheme)
            || !Guid.TryParse(parts[1], out subGroup)
            || !Guid.TryParse(parts[2], out setting))
        {
            return false;
        }

        ac = parts[3] == "ac";
        return true;
    }
}
