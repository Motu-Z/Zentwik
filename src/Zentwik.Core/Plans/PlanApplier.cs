using System.Globalization;
using Zentwik.Contracts.Protocol;
using Zentwik.Domain.Ownership;
using Zentwik.Domain.Plans;
using Zentwik.Domain.Power;
using Zentwik.Platform;

namespace Zentwik.Core.Plans;

/// <summary>
/// 方案应用：按方案类型把期望值写到硬件并记账。所有设备级写入都经 <see cref="TargetWriter"/>，
/// 进程调度转交 <see cref="SchedulingEnforcer"/>。
/// </summary>
internal sealed class PlanApplier(PlanContext ctx, TargetWriter writer, PowerLimitBaselineStore powerLimits, SchedulingEnforcer scheduling)
{
    private TargetWriter Writer => writer;

    private PowerLimitBaselineStore PowerLimits => powerLimits;

    /// <summary>方案是否带 Intel 调校（新复合字段或旧的单值字段）。</summary>
    private static bool HasIntelTuning(CpuTuningPlan plan) =>
        plan.Intel is not null || plan.IntelVoltageOffsetMillivolts is not null;

    public (IReadOnlyList<TargetOutcome> Targets, string? Error) Apply(
        Plan plan,
        string source,
        int priority,
        bool allowRaise) => plan switch
    {
        CpuTuningPlan cpu => ApplyCpu(cpu, source, priority, allowRaise),
        PowerPlan power => ApplyPower(power, source, priority),
        SchedulingPlan sched => ApplyScheduling(sched, source, priority),
        _ => (Array.Empty<TargetOutcome>(), "未知方案类型。"),
    };
    private (IReadOnlyList<TargetOutcome> Targets, string? Error) ApplyScheduling(
        SchedulingPlan plan,
        string source,
        int priority)
    {
        var outcomes = scheduling.ApplyPlan(plan, source, priority);
        return (outcomes, outcomes.Count == 0 ? "方案没有调度规则。" : null);
    }

    private (IReadOnlyList<TargetOutcome> Targets, string? Error) ApplyCpu(
        CpuTuningPlan plan,
        string source,
        int priority,
        bool allowRaise)
    {
        var outcomes = new List<TargetOutcome>();
        var hasCo = CurveOptimizerConfig.HasAnyCo(plan);
        var hasOc = plan.Oc is { } ocConfig && !ocConfig.IsEmpty;
        var hasIntel = HasIntelTuning(plan);
        var needsAmd = hasCo || plan.FMaxLimitMhz is not null || plan.CurveShaper is not null || hasOc;
        if (needsAmd)
        {
            var status = ctx.Tuning.Query();
            if (status.Availability != HardwareAvailability.Available)
            {
                if (!hasIntel)
                {
                    return (Array.Empty<TargetOutcome>(), status.Detail ?? status.Availability.ToString());
                }

                outcomes.Add(new TargetOutcome(
                    "cpu.amd",
                    null,
                    null,
                    null,
                    LedgerStatus.Skipped,
                    status.Detail ?? status.Availability.ToString()));
                needsAmd = false;
            }
            else if (!string.IsNullOrWhiteSpace(plan.PlatformId)
                     && !string.IsNullOrWhiteSpace(status.Platform)
                     && !string.Equals(plan.PlatformId, status.Platform, StringComparison.OrdinalIgnoreCase))
            {
                var mismatch = $"方案绑定平台 {plan.PlatformId} 与当前平台 {status.Platform} 不匹配，已安全跳过 AMD 调校。";
                if (!hasIntel)
                {
                    return (new[] { new TargetOutcome("cpu.amd", null, plan.PlatformId, status.Platform, LedgerStatus.Skipped, mismatch) }, mismatch);
                }

                outcomes.Add(new TargetOutcome(
                    "cpu.amd",
                    null,
                    plan.PlatformId,
                    status.Platform,
                    LedgerStatus.Skipped,
                    mismatch));
                needsAmd = false;
            }
        }

        if (needsAmd && hasCo)
        {
            if (!ctx.Tuning.TryReadOffsets(out var offsets, out var readError))
            {
                if (plan.FMaxLimitMhz is null && !hasIntel)
                {
                    return (Array.Empty<TargetOutcome>(), readError ?? "读取当前偏移失败。");
                }

                outcomes.Add(new TargetOutcome(
                    "cpu.co",
                    null,
                    null,
                    null,
                    LedgerStatus.Skipped,
                    readError ?? "读取当前偏移失败，已跳过 CO 写入。"));
            }
            else
            {
                // 自动回退：CO 与 CS 只能有一个生效。写 CO 前先回退持有的 Curve Shaper 频段，
                // 与 ApplyCurveShaper 里回退 cpu.co.* 对称；否则先应用 CS 再应用 CO 会两边同时留在硬件上。
                var releasedCs = ReleaseTargets(static entry => entry.Target.StartsWith("cs.tier.", StringComparison.Ordinal));
                if (releasedCs.Count > 0)
                {
                    outcomes.Add(new TargetOutcome(
                        "cpu.co.release-cs",
                        null,
                        null,
                        null,
                        LedgerStatus.Applied,
                        $"已回退 {releasedCs.Count} 个 Curve Shaper 频段后写入 Curve Optimizer。"));
                }

                var byCore = offsets.ToDictionary(static offset => offset.Core, static offset => offset.Offset);
                var hasLayerDefaults = plan.DefaultOffset is not null || plan.CcdOffsets is { Count: > 0 };
                var candidateCores = hasLayerDefaults
                    ? byCore.Keys.Concat(plan.Cores.Select(static c => c.CoreIndex)).Distinct().Order().ToArray()
                    : plan.Cores.Select(static c => c.CoreIndex).Distinct().Order().ToArray();

                var topology = ctx.Tuning as ICpuCcdTopologyProvider;
                var resolved = CurveOptimizerConfig.Resolve(
                    plan,
                    candidateCores,
                    core => topology is not null && topology.TryGetCoreCcd(core, out var ccd) ? ccd : null);

                if (plan.CcdOffsets is { Count: > 0 })
                {
                    foreach (var ccdPair in plan.CcdOffsets.OrderBy(static p => p.Key))
                    {
                        if (!resolved.Any(r => r.CcdIndex == ccdPair.Key))
                        {
                            outcomes.Add(new TargetOutcome(
                                $"cpu.co.ccd.{ccdPair.Key}",
                                null,
                                ccdPair.Value.ToString(CultureInfo.InvariantCulture),
                                null,
                                LedgerStatus.Skipped,
                                topology is null
                                    ? $"当前调校通道不支持 CCD 拓扑映射，已跳过 CCD {ccdPair.Key} 配置。"
                                    : $"当前平台未映射 CCD {ccdPair.Key} 核心，已跳过该 CCD 配置。"));
                        }
                    }
                }

                // 全核快速路径：只有「纯 DefaultOffset、无 CCD/单核覆盖、无 AutoOverride」才走 0x07。
                // 任何一处差异都必须回到逐核 0x06，否则会把保留核刷成 def。
                var allCoreOffset = plan.DefaultOffset is { } def
                    && plan.CcdOffsets is not { Count: > 0 }
                    && plan.Cores.Count == 0
                    && resolved.All(static item => item.Source != CoValueSource.AutoOverride)
                        ? def
                        : (int?)null;

                var handledByAllCore = false;
                if (allCoreOffset is { } offset && ctx.Tuning is IAmdAllCoreCoProvider)
                {
                    // null = 有核被占用，0x07 不能部分写，交回逐核 0x06。
                    if (ApplyAllCoreCo(offset, byCore, plan.Id, source, priority) is { } allCoreOutcomes)
                    {
                        outcomes.AddRange(allCoreOutcomes);
                        handledByAllCore = true;
                    }
                }

                foreach (var item in resolved)
                {
                    if (handledByAllCore)
                    {
                        continue;
                    }

                    var target = $"cpu.co.{item.CoreIndex}";
                    if (item.Source == CoValueSource.AutoOverride)
                    {
                        outcomes.Add(new TargetOutcome(
                            target,
                            null,
                            "auto",
                            null,
                            LedgerStatus.Skipped,
                            "该核已显式设为 auto，跳过写入以保留默认/当前行为。"));
                        continue;
                    }

                    if (item.EffectiveOffset is not { } desired)
                    {
                        continue;
                    }

                    if (!CurveOptimizerBounds.IsWithinL2(desired))
                    {
                        outcomes.Add(new TargetOutcome(
                            target,
                            null,
                            desired.ToString(CultureInfo.InvariantCulture),
                            null,
                            LedgerStatus.Skipped,
                            CurveOptimizerBounds.FormatL2Rejection(desired)));
                        continue;
                    }

                    if (!byCore.TryGetValue(item.CoreIndex, out var current))
                    {
                        outcomes.Add(new TargetOutcome(
                            target,
                            null,
                            desired.ToString(CultureInfo.InvariantCulture),
                            null,
                            LedgerStatus.Skipped,
                            "读取该核当前偏移失败，未写入。"));
                        continue;
                    }

                    outcomes.Add(Writer.Apply(
                        target,
                        plan.Id,
                        source,
                        priority,
                        current.ToString(CultureInfo.InvariantCulture),
                        desired.ToString(CultureInfo.InvariantCulture),
                        () => ctx.Tuning.TryWriteOffset(item.CoreIndex, desired, out var writeError) ? null : writeError,
                        () => Writer.ReadCoreOffset(item.CoreIndex)));
                }
            }
        }

        if (needsAmd && plan.CurveShaper is { } curveShaper)
        {
            outcomes.AddRange(ApplyCurveShaper(curveShaper, plan.Id, source, priority));
        }

        if (needsAmd && plan.FMaxLimitMhz is { } desiredFMax)
        {
            // FMax 与运行时 OC 互斥：两者都在改频率上限，同时留在硬件上会互相覆盖。
            // 写 FMax 前先释放本方案持有的 OC 目标，与 ApplyRuntimeOc 里回退 cpu.fmax 对称。
            var releasedOc = ReleaseTargets(static entry => entry.Target.StartsWith("cpu.oc.", StringComparison.Ordinal));
            if (releasedOc.Count > 0)
            {
                outcomes.Add(new TargetOutcome(
                    "cpu.fmax.release-oc",
                    null,
                    null,
                    null,
                    LedgerStatus.Applied,
                    $"已回退 {releasedOc.Count} 个运行时 OC 目标后写入 FMax。"));
            }

            // 用户给的是绝对频率；越界钳到支持范围后再写，账本记钳制后的期望值与回读的真实值。
            // 不再钳制：用户写多少就发多少，越界由固件裁决，回读给出真实值（2026-11-28 决策）。
            var effectiveFMax = desiredFMax;
            if (ctx.Tuning is not IFMaxTuningProvider fmax)
            {
                outcomes.Add(new TargetOutcome(
                    "cpu.fmax",
                    null,
                    effectiveFMax.ToString(CultureInfo.InvariantCulture),
                    null,
                    LedgerStatus.Skipped,
                    "当前调校通道不支持 FMax 读写。"));
            }
            else if (!fmax.TryReadFMax(out var currentFMax, out var fmaxReadError))
            {
                outcomes.Add(new TargetOutcome(
                    "cpu.fmax",
                    null,
                    effectiveFMax.ToString(CultureInfo.InvariantCulture),
                    null,
                    LedgerStatus.Skipped,
                    fmaxReadError ?? "读取当前 FMax 失败，未写入。"));
            }
            else
            {
                var writeResult = FMaxWriteResult.Failed;
                var outcome = Writer.Apply(
                    "cpu.fmax",
                    plan.Id,
                    source,
                    priority,
                    currentFMax.ToString(CultureInfo.InvariantCulture),
                    effectiveFMax.ToString(CultureInfo.InvariantCulture),
                    () =>
                    {
                        writeResult = fmax.TryWriteFMax(effectiveFMax, out var writeError);
                        return writeResult == FMaxWriteResult.Applied ? null : writeError;
                    },
                    () => fmax.TryReadFMax(out var actualFMax, out _)
                        ? actualFMax.ToString(CultureInfo.InvariantCulture)
                        : null,
                    FMaxTolerance.Within);

                // 平台未配置写命令属于能力缺失，按 Skipped 安全降级，不阻断同方案内其他核配置。
                if (writeResult == FMaxWriteResult.Unsupported)
                {
                    ctx.Ledger.Skip("cpu.fmax", outcome.Failure ?? "平台未实现 Boost Limit 消息。");
                    outcome = outcome with { Status = LedgerStatus.Skipped };
                }

                outcomes.Add(outcome);
            }
        }

        if (plan.Intel is { } intelConfig)
        {
            outcomes.AddRange(ApplyIntel(intelConfig, plan.Id, source, priority));
        }
        else if (plan.IntelVoltageOffsetMillivolts is { } desiredMv)
        {
            if (!IntelVoltageOffsetBounds.IsWithinRange(desiredMv))
            {
                outcomes.Add(new TargetOutcome(
                    "cpu.intel.voltage",
                    null,
                    desiredMv.ToString(CultureInfo.InvariantCulture),
                    null,
                    LedgerStatus.Skipped,
                    IntelVoltageOffsetBounds.FormatRejection(desiredMv)));
            }
            else if (ctx.Intel is null)
            {
                outcomes.Add(new TargetOutcome(
                    "cpu.intel.voltage",
                    null,
                    desiredMv.ToString(CultureInfo.InvariantCulture),
                    null,
                    LedgerStatus.Skipped,
                    "未装配 Intel MSR 调校通道。"));
            }
            else
            {
                var intelStatus = ctx.Intel.Query();
                if (intelStatus.Availability != HardwareAvailability.Available)
                {
                    if (outcomes.Count == 0)
                    {
                        return (Array.Empty<TargetOutcome>(), intelStatus.Detail ?? intelStatus.Availability.ToString());
                    }

                    outcomes.Add(new TargetOutcome(
                        "cpu.intel.voltage",
                        null,
                        desiredMv.ToString(CultureInfo.InvariantCulture),
                        null,
                        LedgerStatus.Failed,
                        intelStatus.Detail ?? intelStatus.Availability.ToString()));
                }
                else if (!ctx.Intel.TryRead(out var intelState, out var intelReadError))
                {
                    outcomes.Add(new TargetOutcome(
                        "cpu.intel.voltage",
                        null,
                        desiredMv.ToString(CultureInfo.InvariantCulture),
                        null,
                        LedgerStatus.Skipped,
                        intelReadError ?? "读取 Intel MSR 失败，未写入。"));
                }
                else
                {
                    outcomes.Add(Writer.Apply(
                        "cpu.intel.voltage",
                        plan.Id,
                        source,
                        priority,
                        intelState.VoltageOffsetMillivolts.ToString(CultureInfo.InvariantCulture),
                        desiredMv.ToString(CultureInfo.InvariantCulture),
                        () => ctx.Intel.TryWriteVoltageOffset(desiredMv, out var writeError) ? null : writeError,
                        () => ctx.Intel.TryRead(out var actual, out _)
                            ? actual.VoltageOffsetMillivolts.ToString(CultureInfo.InvariantCulture)
                            : null));
                }
            }
        }

        if (plan.Oc is { } ocConfig2 && !ocConfig2.IsEmpty)
        {
            outcomes.AddRange(ApplyRuntimeOc(ocConfig2, plan.Id, source, priority));
        }

        if (plan.PowerLimits is { } powerLimits)
        {
            outcomes.AddRange(PowerLimits.ApplyLimits(plan, powerLimits, source, priority, allowRaise));
        }

        return (outcomes, outcomes.Count == 0 ? "方案没有核、FMax、Curve Shaper、运行时 OC、Intel 电压偏移或功耗墙配置。" : null);
    }

    private (IReadOnlyList<TargetOutcome> Targets, string? Error) ApplyPower(
        PowerPlan plan,
        string source,
        int priority)
    {
        var outcomes = new List<TargetOutcome>();
        var active = ctx.Power.GetActiveScheme();
        var scheme = plan.BaseSchemeGuid ?? active?.Guid;

        if (scheme is null)
        {
            return (Array.Empty<TargetOutcome>(), "无法确定目标电源方案。");
        }

        var schemeId = scheme.Value;

        // 指定 BaseSchemeGuid 只表示「改哪个方案」，不隐含「切过去」。
        // 自动切换会把用户当前的电源方案换掉——笔记本上就是风扇、亮度、待机策略当场变，
        // 而且切到隐藏方案时会把它顶进枚举，用户会误以为它变成永久可见。
        foreach (var setting in plan.Settings)
        {
            if (!Guid.TryParse(setting.SettingId, out var settingId))
            {
                outcomes.Add(InvalidTarget($"power.setting.{setting.SettingId}", "设置项 ID 不是 GUID。"));
                continue;
            }

            var subGroup = Guid.Empty;
            if (!string.IsNullOrWhiteSpace(setting.SubGroupId))
            {
                if (!Guid.TryParse(setting.SubGroupId, out subGroup))
                {
                    outcomes.Add(InvalidTarget($"power.setting.{setting.SettingId}", "子组 ID 不是 GUID。"));
                    continue;
                }
            }

            foreach (var ac in new[] { true, false })
            {
                var text = ac ? setting.AcValue : setting.DcValue;
                if (text is null)
                {
                    continue;
                }

                if (!uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var desired))
                {
                    outcomes.Add(InvalidTarget(
                        TargetWriter.TargetName(schemeId, subGroup, settingId, ac),
                        $"电源值不是整数：{text}。"));
                    continue;
                }

                var targetName = TargetWriter.TargetName(schemeId, subGroup, settingId, ac);
                if (!ctx.Power.TryReadValue(schemeId, subGroup, settingId, ac, out var current, out var readError))
                {
                    outcomes.Add(new TargetOutcome(
                        targetName,
                        null,
                        desired.ToString(CultureInfo.InvariantCulture),
                        null,
                        LedgerStatus.Skipped,
                        readError ?? "读取当前电源值失败，未写入。"));
                    continue;
                }

                outcomes.Add(Writer.Apply(
                    targetName,
                    plan.Id,
                    source,
                    priority,
                    current.ToString(CultureInfo.InvariantCulture),
                    desired.ToString(CultureInfo.InvariantCulture),
                    () => ctx.Power.TryWriteValue(schemeId, subGroup, settingId, ac, desired, out var error) ? null : error,
                    () => ctx.Power.TryReadValue(schemeId, subGroup, settingId, ac, out var value, out _)
                        ? value.ToString(CultureInfo.InvariantCulture)
                        : null));
            }
        }

        // 写值后要重新激活一次才刷新生效；但只在目标本来就是活动方案时做。
        // 目标不是活动方案时激活等于替用户切方案，改动留在那个方案里，等它被（用户）激活时生效。
        string? activateError = null;
        if (schemeId == active?.Guid
            && outcomes.Any(static outcome => outcome.Status == LedgerStatus.Applied)
            && !ctx.Power.TrySetActiveScheme(schemeId, out var setError))
        {
            activateError = setError ?? "重新激活电源方案失败，部分设置可能未立即生效。";
        }

        return (outcomes, activateError);
    }

    private IReadOnlyList<TargetOutcome>? ApplyAllCoreCo(
        int offset,
        IReadOnlyDictionary<int, int> previous,
        string planId,
        string source,
        int priority)
    {
        var desired = offset.ToString(CultureInfo.InvariantCulture);

        // 先按逐核口径取所有权，再动硬件：写完再取就已经覆盖掉了别人的值。
        var acquired = new Dictionary<int, AcquireOutcome>(previous.Count);
        foreach (var core in previous.Keys.Order())
        {
            acquired[core] = ctx.Ledger.Acquire(
                $"cpu.co.{core}",
                source,
                priority,
                previous[core].ToString(CultureInfo.InvariantCulture),
                desired,
                planId,
                PlanContext.OwnerFor(source));
        }

        if (acquired.Values.Any(static outcome => outcome is AcquireOutcome.DeniedUserOwned or AcquireOutcome.DeniedLowerPriority))
        {
            return null;
        }

        var outcomes = new List<TargetOutcome>();
        var provider = (IAmdAllCoreCoProvider)ctx.Tuning;

        if (!provider.TryWriteAllCoreOffset(offset, out var writeError))
        {
            foreach (var core in previous.Keys.Order())
            {
                ctx.Ledger.Fail($"cpu.co.{core}", writeError ?? "全核 CO 写入失败。");
            }

            outcomes.Add(new TargetOutcome(
                "cpu.co.all",
                null,
                desired,
                null,
                LedgerStatus.Failed,
                writeError ?? "全核 CO 写入失败。"));
            return outcomes;
        }

        if (!ctx.Tuning.TryReadOffsets(out var after, out var readError))
        {
            // 0x07 已经发出去了但读不回来：每个核都必须落 Unknown，
            // 否则 plans.revert 找不到可回退条目，用户会被卡在「写过了却退不掉」。
            foreach (var core in previous.Keys.Order())
            {
                ctx.Ledger.MarkUnknown($"cpu.co.{core}", readError ?? "全核 CO 写入后读不到回读，无法确认是否生效。");
            }

            outcomes.Add(new TargetOutcome(
                "cpu.co.all",
                null,
                desired,
                null,
                LedgerStatus.Unknown,
                readError ?? "全核 CO 写入后读不到回读，无法确认是否生效。"));
            return outcomes;
        }

        var actual = after.ToDictionary(static item => item.Core, static item => item.Offset);
        foreach (var core in previous.Keys.Order())
        {
            var target = $"cpu.co.{core}";
            var prev = previous[core].ToString(CultureInfo.InvariantCulture);

            if (!actual.TryGetValue(core, out var got))
            {
                ctx.Ledger.MarkUnknown(target, "回读缺少该核。");
                outcomes.Add(new TargetOutcome(target, prev, desired, null, LedgerStatus.Unknown, "回读缺少该核。"));
                continue;
            }

            var actualText = got.ToString(CultureInfo.InvariantCulture);
            if (got == offset)
            {
                ctx.Ledger.Commit(target, actualText);
                outcomes.Add(new TargetOutcome(target, prev, desired, actualText, LedgerStatus.Applied, null));
            }
            else
            {
                ctx.Ledger.Fail(target, $"回读 {actualText} 与期望 {desired} 不一致。");
                outcomes.Add(new TargetOutcome(target, prev, desired, actualText, LedgerStatus.Failed, "回读与期望不一致。"));
            }
        }

        return outcomes;
    }

    private IReadOnlyList<TargetOutcome> ApplyIntel(
        IntelTuningConfig config,
        string planId,
        string source,
        int priority)
    {
        var outcomes = new List<TargetOutcome>();

        if (ctx.Intel is null)
        {
            outcomes.Add(new TargetOutcome(
                "cpu.intel", null, null, null, LedgerStatus.Skipped, "未装配 Intel MSR 调校通道。"));
            return outcomes;
        }

        var status = ctx.Intel.Query();
        if (status.Availability != HardwareAvailability.Available)
        {
            outcomes.Add(new TargetOutcome(
                "cpu.intel", null, null, null, LedgerStatus.Skipped, status.Detail ?? status.Availability.ToString()));
            return outcomes;
        }

        if (!ctx.Intel.TryRead(out var before, out var readError))
        {
            outcomes.Add(new TargetOutcome(
                "cpu.intel", null, null, null, LedgerStatus.Skipped, readError ?? "读取 Intel MSR 失败，未写入。"));
            return outcomes;
        }

        // 平面位与 IntelMsrBits 同值：核心 0 / 核显 0x100 / 缓存 0x200。
        var planes = new (int Plane, int? Desired, string Target, int Current)[]
        {
            (0, config.CoreMilliVolts, "cpu.intel.voltage", before.VoltageOffsetMillivolts),
            (1 << 8, config.GraphicsMilliVolts, "cpu.intel.gt", before.GraphicsVoltageOffsetMillivolts),
            (1 << 9, config.CacheMilliVolts, "cpu.intel.cache", before.CacheVoltageOffsetMillivolts),
        };

        foreach (var (plane, desired, target, current) in planes)
        {
            if (desired is not { } millivolts)
            {
                continue;
            }

            var currentText = current.ToString(CultureInfo.InvariantCulture);
            var desiredText = millivolts.ToString(CultureInfo.InvariantCulture);

            if (!IntelVoltageOffsetBounds.IsWithinRange(millivolts))
            {
                outcomes.Add(new TargetOutcome(
                    target, currentText, desiredText, null, LedgerStatus.Skipped,
                    IntelVoltageOffsetBounds.FormatRejection(millivolts)));
                continue;
            }

            outcomes.Add(Writer.Apply(
                target,
                planId,
                source,
                priority,
                currentText,
                desiredText,
                () => ctx.Intel.TryWriteVoltagePlane(plane, millivolts, out var writeError) ? null : writeError,
                () => ctx.Intel.TryRead(out var after, out _)
                    ? (plane switch
                    {
                        0 => after.VoltageOffsetMillivolts,
                        1 << 8 => after.GraphicsVoltageOffsetMillivolts,
                        _ => after.CacheVoltageOffsetMillivolts,
                    }).ToString(CultureInfo.InvariantCulture)
                    : null));
        }

        if (config.Ratios is { Count: > 0 } ratios)
        {
            if (ratios.Count > IntelTuningConfig.RatioSlots)
            {
                outcomes.Add(new TargetOutcome(
                    "cpu.intel.turbo", null, null, null, LedgerStatus.Skipped,
                    $"睿频倍频最多 {IntelTuningConfig.RatioSlots} 档，收到 {ratios.Count} 档。"));
                return outcomes;
            }

            var desired = string.Join(",", ratios.Select(static r => r.ToString(CultureInfo.InvariantCulture)));
            var current = before.TurboRatios is { Count: > 0 } beforeRatios
                ? string.Join(",", beforeRatios.Select(static r => r.ToString(CultureInfo.InvariantCulture)))
                : null;

            outcomes.Add(Writer.Apply(
                "cpu.intel.turbo",
                planId,
                source,
                priority,
                current,
                desired,
                () => ctx.Intel.TryWriteTurboRatios(ratios, out var turboError) ? null : turboError,
                () => ctx.Intel.TryRead(out var after, out _) && after.TurboRatios is { Count: > 0 } afterRatios
                    ? string.Join(",", afterRatios.Select(static r => r.ToString(CultureInfo.InvariantCulture)))
                    : null));
        }

        return outcomes;
    }

    private IReadOnlyList<TargetOutcome> ApplyRuntimeOc(
        RuntimeOcConfig config,
        string planId,
        string source,
        int priority)
    {
        var outcomes = new List<TargetOutcome>();

        if (ctx.Tuning is not IAmdOcProvider oc)
        {
            outcomes.Add(new TargetOutcome(
                "cpu.oc", null, null, null, LedgerStatus.Skipped, "当前调校通道不支持运行时 OC。"));
            return outcomes;
        }

        var releasedFMax = ReleaseTargets(static entry => string.Equals(entry.Target, "cpu.fmax", StringComparison.Ordinal));
        if (releasedFMax.Count > 0)
        {
            outcomes.Add(new TargetOutcome(
                "cpu.oc.release-fmax",
                null,
                null,
                null,
                LedgerStatus.Applied,
                $"已回退 FMax 后写入运行时 OC。"));
        }

        if (config.AllCoreMhz is { } allMhz)
        {
            outcomes.Add(ApplyWriteOnly(
                "cpu.oc.freq.all",
                planId,
                source,
                priority,
                allMhz.ToString(CultureInfo.InvariantCulture),
                () => oc.TrySetAllCoreFrequency(allMhz, out var error) ? null : error,
                "全核频率：SMU 已接受命令，无回读，数值无法确认。"));
        }

        if (config.CpuMilliVolts is { } millivolts)
        {
            outcomes.Add(ApplyWriteOnly(
                "cpu.oc.voltage",
                planId,
                source,
                priority,
                millivolts.ToString(CultureInfo.InvariantCulture),
                () => oc.TrySetCpuVid(millivolts, out var error) ? null : error,
                "CPU 电压：SMU 已接受命令，无回读，数值无法确认。"));
        }

        if (config.PboScalar is { } scalar)
        {
            // PBO Scalar 是唯一有回读的 OC 项（0x6D，×100）。
            var current = oc.TryReadPboScalar(out var beforeScalar, out _)
                ? beforeScalar.ToString(CultureInfo.InvariantCulture)
                : null;

            outcomes.Add(Writer.Apply(
                "cpu.oc.pbo",
                planId,
                source,
                priority,
                current,
                scalar.ToString(CultureInfo.InvariantCulture),
                () => oc.TrySetPboScalar(scalar, out var error) ? null : error,
                () => oc.TryReadPboScalar(out var afterScalar, out _)
                    ? afterScalar.ToString(CultureInfo.InvariantCulture)
                    : null));
        }

        return outcomes;
    }

    private TargetOutcome ApplyWriteOnly(
        string target,
        string planId,
        string source,
        int priority,
        string desired,
        Func<string?> write,
        string note)
    {
        var acquired = ctx.Ledger.Acquire(target, source, priority, null, desired, planId, PlanContext.OwnerFor(source));
        if (acquired is AcquireOutcome.DeniedUserOwned or AcquireOutcome.DeniedLowerPriority)
        {
            return new TargetOutcome(target, null, desired, null, LedgerStatus.Skipped, DenialReason(acquired));
        }

        var writeError = write();
        if (writeError is not null)
        {
            ctx.Ledger.Fail(target, writeError);
            return new TargetOutcome(target, null, desired, null, LedgerStatus.Failed, writeError);
        }

        ctx.Ledger.MarkUnknown(target, note);
        return new TargetOutcome(target, null, desired, null, LedgerStatus.Unknown, note);
    }

    private IReadOnlyList<TargetOutcome> ApplyCurveShaper(
        CurveShaperConfig config,
        string planId,
        string source,
        int priority)
    {
        var outcomes = new List<TargetOutcome>();

        if (ctx.Tuning is not ICurveShaperProvider provider)
        {
            outcomes.Add(new TargetOutcome(
                "cpu.cs",
                null,
                null,
                null,
                LedgerStatus.Skipped,
                "当前调校通道不支持 Curve Shaper。"));
            return outcomes;
        }

        if (!provider.TryProbeCurveShaper(out var current, out var probeError))
        {
            // 87/1359/31 都是平台能力边界：跳过本项，不影响同方案的 FMax 与功耗墙。
            outcomes.Add(new TargetOutcome("cpu.cs", null, null, null, LedgerStatus.Skipped, probeError ?? "Curve Shaper 不可用。"));
            return outcomes;
        }

        // 自动回退：CO 与 CS 只能有一个生效。
        var released = ReleaseTargets(entry => entry.Target.StartsWith("cpu.co.", StringComparison.Ordinal));
        if (released.Count > 0)
        {
            outcomes.Add(new TargetOutcome(
                "cpu.cs.release-co",
                null,
                null,
                null,
                LedgerStatus.Applied,
                $"已回退 {released.Count} 个 Curve Optimizer 目标后写入 Curve Shaper。"));
        }

        for (var tier = 0; tier < CurveShaperConfig.TierCount; tier++)
        {
            var target = $"cs.tier.{tier}";
            var low = config[tier, 0];
            var medium = config[tier, 1];
            var high = config[tier, 2];
            var desired = string.Create(CultureInfo.InvariantCulture, $"{low},{medium},{high}");
            var previous = TargetWriter.FormatCurveShaperTriple(current, tier);

            if (string.Equals(previous, desired, StringComparison.Ordinal))
            {
                // 值相同也要过所有权：用户接管或被更高优先级场景持有时，账本不能被本方案改写。
                var acquired = ctx.Ledger.Acquire(target, source, priority, previous, desired, planId, PlanContext.OwnerFor(source));
                if (acquired is AcquireOutcome.DeniedUserOwned or AcquireOutcome.DeniedLowerPriority)
                {
                    outcomes.Add(new TargetOutcome(target, previous, desired, previous, LedgerStatus.Skipped, DenialReason(acquired)));
                    continue;
                }

                ctx.Ledger.Commit(target, desired);
                outcomes.Add(new TargetOutcome(target, previous, desired, desired, LedgerStatus.Applied, null));
                continue;
            }

            outcomes.Add(Writer.Apply(
                target,
                planId,
                source,
                priority,
                previous,
                desired,
                () => provider.TryWriteCurveShaperTier(tier, low, medium, high, out var error) ? null : error,
                () =>
                {
                    if (!provider.TryProbeCurveShaper(out var after, out _))
                    {
                        return null;
                    }

                    return TargetWriter.FormatCurveShaperTriple(after, tier);
                },
                static (actual, wanted) => string.Equals(actual, wanted, StringComparison.Ordinal)));
        }

        return outcomes;
    }

    /// <summary>按条件回退账本条目（用于互斥项：CO ↔ CS、FMax ↔ OC）。返回成功回退的目标名。</summary>
    private static TargetOutcome InvalidTarget(string target, string reason) =>
        new(target, null, null, null, LedgerStatus.Skipped, reason);

    private static string DenialReason(AcquireOutcome outcome) => outcome switch
    {
        AcquireOutcome.DeniedUserOwned => "用户已接管。",
        AcquireOutcome.DeniedLowerPriority => "更高优先级场景持有。",
        _ => "调度目标不可用。",
    };

    private List<string> ReleaseTargets(Func<LedgerEntry, bool> match)
    {
        var released = new List<string>();
        foreach (var entry in ctx.Ledger.Entries.Where(match).ToArray())
        {
            if (!StateLedger.IsHeld(entry))
            {
                continue;
            }

            var (actual, error) = Writer.Restore(entry);
            if (error is null)
            {
                ctx.Ledger.MarkReverted(entry.Target, actual ?? entry.PreviousValue ?? string.Empty, success: true);
                released.Add(entry.Target);
            }
            else
            {
                ctx.Ledger.MarkReverted(entry.Target, entry.PreviousValue ?? string.Empty, success: false, error);
            }
        }

        return released;
    }
}
