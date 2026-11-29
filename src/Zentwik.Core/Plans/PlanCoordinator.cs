using System.Diagnostics;
using System.Globalization;
using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Protocol;
using Zentwik.Core.Diagnostics;
using Zentwik.Core.State;
using Zentwik.Domain.Ownership;
using Zentwik.Domain.Plans;
using Zentwik.Domain.Power;
using Zentwik.Platform;

namespace Zentwik.Core.Plans;

public sealed class CoreException(string code, string detail) : Exception(detail)
{
    public string Code { get; } = code;
}

public sealed record TargetOutcome(
    string Target,
    string? Previous,
    string? Desired,
    string? Actual,
    LedgerStatus Status,
    string? Failure);

public sealed record PlanApplyOutcome(
    Plan Plan,
    PlanApplyState State,
    IReadOnlyList<TargetOutcome> Targets,
    string? Error);

/// <summary>
/// 方案应用的唯一写入口。每次写入前记前值、写入后回读，期望值与实际值不一致即判定未生效。
/// </summary>
public sealed class PlanCoordinator
{
    private readonly StateStore _store;
    private readonly ICpuTuningProvider _tuning;
    private readonly IIntelTuningProvider? _intel;
    private readonly IPowerPolicyService _power;
    private readonly IProcessScheduler _scheduler;
    private readonly SchedulingRetryLedger _retry;
    private readonly IPowerStatus? _powerStatus;
    private readonly IPowerLimitProvider? _powerLimits;
    private readonly Func<bool>? _powerLimitsEnabled;
    private readonly IBootInfo? _boot;

    /// <summary>TDC/EDC 的影子基线（请求值）。与账本分开存：它既不是前值也不是账本事实。</summary>
    private PowerLimitBaseline? _powerBaseline;

    private static readonly TimeSpan BootTolerance = TimeSpan.FromMinutes(2);

    /// <summary>无回读通道的回退只能这样表述：写下去了，但确认不了。</summary>
    private const string UnverifiedRevertNote = "已写回基线值，但该项无回读通道，无法确认生效。";
    private readonly DiagnosticLog _log;
    private readonly StateLedger _ledger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _cpuSetsWarned = new(StringComparer.Ordinal);

    // 上次漂移检查的时刻（Environment.TickCount64），用于让轮询方按自己的节奏调用而不必各自计时。
    private long _driftCheckedAt = long.MinValue / 2;

    public PlanCoordinator(
        StateStore store,
        ICpuTuningProvider tuning,
        IPowerPolicyService power,
        IProcessScheduler scheduler,
        DiagnosticLog log,
        IIntelTuningProvider? intel = null,
        IPowerStatus? powerStatus = null,
        IPowerLimitProvider? powerLimits = null,
        Func<bool>? powerLimitsEnabled = null,
        IBootInfo? boot = null,
        TimeProvider? clock = null)
    {
        _store = store;
        _retry = new SchedulingRetryLedger(clock ?? TimeProvider.System);
        _tuning = tuning;
        _intel = intel;
        _power = power;
        _scheduler = scheduler;
        _powerStatus = powerStatus;
        _powerLimits = powerLimits;
        _powerLimitsEnabled = powerLimitsEnabled;
        _boot = boot;
        _powerBaseline = store.Current.PowerLimitBaseline;
        _log = log;
        _ledger = StateLedger.Restore(store.Current.Ledger);
    }

    public StateLedger Ledger => _ledger;

    /// <summary>当前有效的 TDC/EDC 影子基线（请求值）；跨开机周期或未声明时为 null。</summary>
    public PowerLimitBaseline? PowerBaseline => CurrentBaseline();

    /// <summary>
    /// 账本里是否还有需要维持的记录。为空表示当前没有要守住的状态，持续轮询可以降频。
    /// </summary>
    public bool HasHeldEntries
    {
        get
        {
            foreach (var entry in _ledger.Entries)
            {
                if (StateLedger.IsHeld(entry))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public IReadOnlyList<LedgerEntry> Entries => [.. _ledger.Entries.OrderBy(static entry => entry.Target, StringComparer.Ordinal)];

    public async Task<PlanApplyOutcome> ApplyAsync(
        string planId,
        string source,
        int priority,
        CancellationToken ct = default,
        bool allowRaise = false)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var plan = FindPlan(planId);

            // 显式入口（plans.apply）被拦就整条拒绝；场景触发不能弹窗，改由 ApplyCpu 把该项记 Skipped。
            if (plan is CpuTuningPlan { PowerLimits: { } requestedLimits }
                && !allowRaise
                && !source.StartsWith("scene:", StringComparison.Ordinal))
            {
                var raise = CheckPowerLimitRaise(requestedLimits);
                if (!raise.Allowed)
                {
                    throw new CoreException(ErrorCodes.PowerLimitRaiseConfirm, raise.Reason ?? "拉高电流墙需要显式确认。");
                }
            }

            var (targets, error) = plan switch
            {
                CpuTuningPlan cpu => ApplyCpu(cpu, source, priority, allowRaise),
                PowerPlan power => ApplyPower(power, source, priority),
                SchedulingPlan scheduling => ApplyScheduling(scheduling, source, priority),
                _ => (Array.Empty<TargetOutcome>(), "未知方案类型。"),
            };

            var state = Summarize(targets, error);
            var updated = plan with
            {
                LastApply = new PlanApplyRecord
                {
                    State = state,
                    AppliedAt = state == PlanApplyState.NotApplied ? plan.LastApply?.AppliedAt : DateTimeOffset.Now,
                    PersistsAcrossReboot = PersistsAcrossReboot(plan),
                    Outcome = error ?? Describe(state, targets),
                },
            };

            await PersistAsync(updated, ct).ConfigureAwait(false);
            _log.Info($"方案 {plan.Id} 应用：{state}，目标 {targets.Count}，{updated.LastApply?.Outcome}");
            return new PlanApplyOutcome(updated, state, targets, error);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TargetOutcome>> RevertPlanAsync(string planId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entries = _ledger.Entries
                .Where(entry => string.Equals(entry.PlanId, planId, StringComparison.Ordinal))
                .Where(static entry => StateLedger.IsHeld(entry) && entry.Restorable)
                .OrderBy(static entry => entry.Target, StringComparer.Ordinal)
                .ToArray();

            var outcomes = Restore(entries);
            await PersistLedgerAsync(ct).ConfigureAwait(false);

            var plan = _store.Current.Plans.FirstOrDefault(p => p.Id == planId);
            if (plan is not null)
            {
                var remaining = _ledger.Entries.Any(entry =>
                    string.Equals(entry.PlanId, planId, StringComparison.Ordinal)
                    && StateLedger.IsHeld(entry));

                var updated = plan with
                {
                    LastApply = remaining
                        ? plan.LastApply
                        : new PlanApplyRecord
                        {
                            State = PlanApplyState.NotApplied,
                            AppliedAt = plan.LastApply?.AppliedAt,
                            PersistsAcrossReboot = PersistsAcrossReboot(plan),
                            Outcome = "已回退",
                        },
                };
                await PersistPlanAsync(updated, ct).ConfigureAwait(false);
            }

            _log.Info($"方案 {planId} 回退：{outcomes.Count(static o => o.Status == LedgerStatus.Reverted)}/{outcomes.Count}");
            return outcomes;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TargetOutcome>> RevertSourceAsync(string source, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entries = _ledger.PlanRevert(source);
            var outcomes = Restore(entries);
            var affected = entries
                .Select(static entry => entry.PlanId)
                .Where(static id => id is not null)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            await _store.UpdateAsync(
                document => document with
                {
                    Ledger = [.. _ledger.Entries],
                    Plans = document.Plans
                        .Select(plan => affected.Contains(plan.Id, StringComparer.Ordinal)
                                        && !HasAppliedEntries(plan.Id)
                            ? plan with
                            {
                                LastApply = new PlanApplyRecord
                                {
                                    State = PlanApplyState.NotApplied,
                                    AppliedAt = plan.LastApply?.AppliedAt,
                                    PersistsAcrossReboot = PersistsAcrossReboot(plan),
                                    Outcome = "已随场景退出回退",
                                },
                            }
                            : plan)
                        .ToArray(),
                },
                ct).ConfigureAwait(false);

            return outcomes;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 系统恢复后核对 CPU 相关目标：实际值等于期望值记为确认，退回前值视为失效并按期望重写，
    /// 既不是期望值也不是前值视为用户接管（不覆盖），读不到则记为未知。
    /// </summary>
    public async Task<ResumeReconcileResult> ReconcileAfterResumeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var candidates = _ledger.Entries
                .Where(static entry => StateLedger.IsHeld(entry) && IsResumeTarget(entry.Target))
                .ToArray();

            if (candidates.Length == 0)
            {
                return new ResumeReconcileResult(0, 0, 0, 0, []);
            }

            IReadOnlyList<CoreOffset>? offsets = null;
            if (candidates.Any(static entry => entry.Target.StartsWith("cpu.co.", StringComparison.Ordinal)))
            {
                _tuning.TryReadOffsets(out var read, out _);
                offsets = read;
            }

            var verified = 0;
            var reapplied = 0;
            var takenOver = 0;
            var unknown = 0;
            var details = new List<string>();

            foreach (var entry in candidates)
            {
                var equivalent = EquivalentFor(entry.Target);

                // TDC/EDC 没有回读通道：核对只能记未知，不能判失败。
                // 显式挡在这里，避免将来 ReadTarget 返回影子值时悄悄走到「重写失败」。
                if (IsUnverifiedPowerLimit(entry.Target))
                {
                    _ledger.MarkUnknown(entry.Target, "该通道无回读，无法核对是否仍然生效。");
                    unknown++;
                    details.Add($"{entry.Target}: 无回读通道，未核对");
                    continue;
                }

                var actual = ReadTarget(entry.Target, offsets);
                if (actual is null)
                {
                    _ledger.MarkUnknown(entry.Target, "系统恢复后无法读取实际值。");
                    unknown++;
                    details.Add($"{entry.Target}: 无法读取");
                    continue;
                }

                if (entry.DesiredValue is { } desired && Matches(actual, desired, equivalent))
                {
                    _ledger.Commit(entry.Target, actual, equivalent);
                    verified++;
                    continue;
                }

                if (entry.Restorable
                    && entry.PreviousValue is { } previous
                    && string.Equals(actual, previous, StringComparison.Ordinal))
                {
                    var (restored, error) = ReapplyTarget(entry.Target, entry.DesiredValue!);
                    if (error is null && restored is not null)
                    {
                        _ledger.Commit(entry.Target, restored, equivalent);
                        reapplied++;
                        details.Add($"{entry.Target}: 已重写为 {restored}");
                    }
                    else
                    {
                        _ledger.Fail(entry.Target, error ?? "重写后无法回读。");
                        details.Add($"{entry.Target}: 重写失败 {error}");
                    }

                    continue;
                }

                _ledger.MarkUserTakeover(entry.Target, actual);
                takenOver++;
                details.Add($"{entry.Target}: 实际 {actual}，标记为用户接管");
            }

            await PersistLedgerAsync(ct).ConfigureAwait(false);
            _log.Info($"恢复核对：确认 {verified}，重写 {reapplied}，用户接管 {takenOver}，未知 {unknown}。");
            return new ResumeReconcileResult(verified, reapplied, takenOver, unknown, details);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsResumeTarget(string target) =>
        target.StartsWith("cpu.co.", StringComparison.Ordinal)
        || string.Equals(target, "cpu.fmax", StringComparison.Ordinal)
        || target.StartsWith("cs.tier.", StringComparison.Ordinal)
        || string.Equals(target, "cpu.intel.voltage", StringComparison.Ordinal)
        || target.StartsWith("cpu.power.limit.", StringComparison.Ordinal);

    // 回读有量化误差的通道必须给容差，否则重启核对会把 1 mV 的定点舍入当成外部改动。
    private static Func<string, string, bool>? EquivalentFor(string target) => target switch
    {
        "cpu.fmax" => FMaxTolerance.Within,
        "cpu.intel.voltage" => IntelVoltageTolerance.Within,
        _ => null,
    };

    private (string? Actual, string? Error) ReapplyTarget(string target, string desired)
    {
        // CS 的期望值是 "低,中,高" 三元组，不是整数：必须在整数解析之前处理，
        // 否则恢复重放会一律报「期望值不是整数」。
        if (TryParseCurveShaperTarget(target, out var resumeTier))
        {
            if (_tuning is not ICurveShaperProvider csProvider
                || !TryParseCurveShaperTriple(desired, out var csLow, out var csMedium, out var csHigh))
            {
                return (null, "Curve Shaper 目标无法重放。");
            }

            return csProvider.TryWriteCurveShaperTier(resumeTier, csLow, csMedium, csHigh, out var csError)
                ? (desired, null)
                : (null, csError);
        }

        if (!int.TryParse(desired, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return (null, "期望值不是整数。");
        }

        if (TryParsePowerLimitTarget(target, out var limitField))
        {
            return WritePowerLimit(limitField, value);
        }

        if (target.StartsWith("cpu.co.", StringComparison.Ordinal))
        {
            if (!int.TryParse(target["cpu.co.".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var core))
            {
                return (null, "目标格式非法。");
            }

            return _tuning.TryWriteOffset(core, value, out var error)
                ? (ReadCoreOffset(core), null)
                : (null, error);
        }

        if (string.Equals(target, "cpu.fmax", StringComparison.Ordinal))
        {
            if (_tuning is not IFMaxTuningProvider fmax)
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
            if (_intel is null)
            {
                return (null, "未装配 Intel MSR 调校通道。");
            }

            return _intel.TryWriteVoltageOffset(value, out var error) && _intel.TryRead(out var actual, out _)
                ? (actual.VoltageOffsetMillivolts.ToString(CultureInfo.InvariantCulture), null)
                : (null, error ?? "Intel 电压偏移写入未被接受。");
        }

        return (null, "未知目标类型。");
    }

    /// <summary>
    /// 核对账本记录的实际值与期望值，发现外部改动即标记为用户接管。
    /// </summary>
    /// <param name="minInterval">
    /// 最小检查间隔。传入正数时节流，未到期直接返回；<c>null</c> 表示每次调用都检查。
    /// 轮询方应传入间隔：核对 CPU 偏移要逐核读固件，一笔账本就会触发全部核心读取，
    /// 与场景评估同频（2 秒）等于持续空转烧 CPU。
    /// </param>
    public async Task<IReadOnlyList<string>> DetectDriftAsync(
        CancellationToken ct = default,
        TimeSpan? minInterval = null)
    {
        if (minInterval is { } interval && interval > TimeSpan.Zero)
        {
            var now = Environment.TickCount64;
            if (now - Volatile.Read(ref _driftCheckedAt) < (long)interval.TotalMilliseconds)
            {
                return [];
            }

            Volatile.Write(ref _driftCheckedAt, now);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var candidates = _ledger.Entries
                .Where(static entry => entry.Owner is OwnerKind.Scene or OwnerKind.Plan
                                       && entry.Status == LedgerStatus.Applied
                                       && entry.PlanId is not null)
                .ToArray();

            if (candidates.Length == 0)
            {
                return [];
            }

            IReadOnlyList<CoreOffset>? offsets = null;
            if (candidates.Any(static entry => entry.Target.StartsWith("cpu.co.", StringComparison.Ordinal)))
            {
                if (!_tuning.TryReadOffsets(out var read, out _))
                {
                    return [];
                }

                offsets = read;
            }

            var taken = new List<string>();
            foreach (var entry in candidates)
            {
                var actual = ReadTarget(entry.Target, offsets);
                if (actual is null || string.Equals(actual, entry.ActualValue, StringComparison.Ordinal))
                {
                    continue;
                }

                _ledger.MarkUserTakeover(entry.Target, actual);
                taken.Add(entry.Target);
                _log.Warn($"检测到外部改动：{entry.Target} 期望 {entry.ActualValue}，实际 {actual}，标记为用户接管。");
            }

            if (taken.Count > 0)
            {
                await PersistLedgerAsync(ct).ConfigureAwait(false);
            }

            return taken;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EnforceSchedulingAsync(string? activeSceneId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 只计实际执行时间，不含等锁：等锁取决于调用方，不反映这一轮的成本。
            var started = Stopwatch.GetTimestamp();
            var changed = false;

            // 1. 清理已退出（或被同 PID 新进程顶替）的 sched.{pid}.* 账本记录，避免误判所有权。
            var aliveByPid = new Dictionary<int, bool>();
            foreach (var entry in _ledger.Entries.ToArray())
            {
                if (!TryParseSchedulingTarget(entry.Target, out var pid, out _))
                {
                    continue;
                }

                if (!aliveByPid.TryGetValue(pid, out var alive))
                {
                    alive = ProcessStillAlive(pid, entry.ProcessStartTicks);
                    aliveByPid[pid] = alive;
                }

                if (!alive && _ledger.Remove(entry.Target))
                {
                    changed = true;
                }
            }

            // 2. 收集当前活跃的调度方案（活动场景引用的方案 + 手动应用的方案）。
            var activePlans = new List<(SchedulingPlan Plan, string Source, int Priority)>();
            var coveredPlanIds = new HashSet<string>(StringComparer.Ordinal);

            if (activeSceneId is not null)
            {
                var activeScene = _store.Current.Scenes.FirstOrDefault(scene =>
                    string.Equals(scene.Id, activeSceneId, StringComparison.Ordinal));
                if (activeScene is not null)
                {
                    foreach (var action in activeScene.Actions)
                    {
                        var plan = _store.Current.Plans.FirstOrDefault(candidate =>
                            string.Equals(candidate.Id, action.PlanId, StringComparison.Ordinal));
                        if (plan is null)
                        {
                            continue;
                        }

                        if (plan is SchedulingPlan schedPlan)
                        {
                            activePlans.Add((schedPlan, $"scene:{activeSceneId}", activeScene.Priority));
                            coveredPlanIds.Add(schedPlan.Id);
                        }
                    }
                }
            }

            foreach (var plan in _store.Current.Plans)
            {
                if (plan is not SchedulingPlan manualPlan || coveredPlanIds.Contains(manualPlan.Id))
                {
                    continue;
                }

                if (manualPlan.LastApply?.State is not (PlanApplyState.Applied or PlanApplyState.Partial))
                {
                    continue;
                }

                var ownedByScene = _ledger.Entries.Any(entry =>
                    string.Equals(entry.PlanId, manualPlan.Id, StringComparison.Ordinal)
                    && entry.Owner == OwnerKind.Scene
                    && entry.Status is LedgerStatus.Applied or LedgerStatus.Unknown);
                if (!ownedByScene)
                {
                    activePlans.Add((manualPlan, $"plan:{manualPlan.Id}", int.MaxValue - 1));
                }
            }

            // 2.5 配置变更对账：若某活跃来源的规则已被删改或清空字段，回退并清理其遗留接管项。
            var activeSources = activePlans.Select(static p => p.Source).ToHashSet(StringComparer.Ordinal);
            var desiredTargets = new HashSet<(string Source, string Target)>();
            foreach (var (schedPlan, source, _) in activePlans)
            {
                foreach (var rule in schedPlan.Rules)
                {
                    // 禁用规则不产生期望目标：遗留接管项会在下面被回退并移除，
                    // 这正是「关掉规则 = 停止调度并交还控制权」的语义。
                    if (!rule.Enabled)
                    {
                        continue;
                    }

                    foreach (var process in _scheduler.Find(rule.ProcessMatch))
                    {
                        if (rule.CpuMask is not null)
                        {
                            desiredTargets.Add((source, $"sched.{process.ProcessId}.affinity"));
                        }

                        if (rule.Priority is not null)
                        {
                            desiredTargets.Add((source, $"sched.{process.ProcessId}.priority"));
                        }

                        if (rule.CpuSets is not null)
                        {
                            desiredTargets.Add((source, $"sched.{process.ProcessId}.cpusets"));
                        }
                    }
                }
            }

            foreach (var entry in _ledger.Entries.ToArray())
            {
                if (!TryParseSchedulingTarget(entry.Target, out _, out _)
                    || entry.Owner is not (OwnerKind.Scene or OwnerKind.Plan)
                    || entry.Status != LedgerStatus.Applied
                    || !activeSources.Contains(entry.Source)
                    || desiredTargets.Contains((entry.Source, entry.Target)))
                {
                    continue;
                }

                if (entry.Restorable && entry.PreviousValue is not null)
                {
                    var (actual, error) = RestoreTarget(entry);
                    var reverted = error is null && string.Equals(actual, entry.PreviousValue, StringComparison.Ordinal);
                    _ledger.MarkReverted(entry.Target, actual ?? string.Empty, reverted, error);
                }

                if (_ledger.Remove(entry.Target))
                {
                    changed = true;
                }
            }

            // 3. 仅对 Enforce == true 的规则执行新进程绑定与漂移重施加。
            var cpuSetScheduler = _scheduler as IProcessCpuSetScheduler;
            var cpuSetsSupported = cpuSetScheduler is not null && cpuSetScheduler.IsCpuSetsSupported(out _);

            foreach (var (schedPlan, source, priority) in activePlans)
            {
                foreach (var rule in schedPlan.Rules)
                {
                    if (!rule.Enabled || !rule.Enforce)
                    {
                        continue;
                    }

                    string? normalizedCpuSets = null;
                    if (rule.CpuSets is not null && cpuSetsSupported && CpuSetSpec.TryNormalize(rule.CpuSets, out var norm, out _))
                    {
                        normalizedCpuSets = norm;
                    }

                    if (rule.CpuSets is not null && normalizedCpuSets is null)
                    {
                        WarnCpuSetsUnavailable(schedPlan.Id, cpuSetsSupported);
                    }
                    else if (normalizedCpuSets is not null)
                    {
                        _cpuSetsWarned.Remove(schedPlan.Id);
                    }

                    var processes = _scheduler.Find(rule.ProcessMatch);
                    foreach (var process in processes)
                    {
                        var startTicks = StartTicksOf(process);
                        DropStaleSchedulingEntries(process.ProcessId, startTicks);

                        if (!_scheduler.TryRead(process.ProcessId, out var currentMask, out var currentPriority, out _))
                        {
                            continue;
                        }

                        var affinityTarget = $"sched.{process.ProcessId}.affinity";
                        var priorityTarget = $"sched.{process.ProcessId}.priority";
                        var cpuSetsTarget = $"sched.{process.ProcessId}.cpusets";

                        var needMask = PrepareEnforceField(
                            affinityTarget,
                            source,
                            priority,
                            schedPlan.Id,
                            currentMask,
                            rule.CpuMask,
                            startTicks,
                            ref changed);

                        var needPriority = PrepareEnforceField(
                            priorityTarget,
                            source,
                            priority,
                            schedPlan.Id,
                            currentPriority,
                            rule.Priority,
                            startTicks,
                            ref changed);

                        if (needMask && !_retry.ShouldSkip(affinityTarget, startTicks))
                        {
                            ClearOppositeSide(process.ProcessId, rule, writingMask: true, cpuSetScheduler);

                            if (_scheduler.TryApply(process.ProcessId, rule.CpuMask, null, out var applyError))
                            {
                                if (!_scheduler.TryRead(process.ProcessId, out var actualMask, out _, out _))
                                {
                                    // 读不到不等于失败：按红线不判失败，也不计入退避。
                                    _ledger.MarkUnknown(affinityTarget, "写入后读不到掩码，无法确认是否生效。");
                                }
                                else if (SameMask(actualMask, rule.CpuMask))
                                {
                                    _ledger.Commit(affinityTarget, actualMask!);
                                    _retry.Clear(affinityTarget, startTicks);
                                }
                                else
                                {
                                    _ledger.Fail(affinityTarget, $"回读掩码 {actualMask} 与期望 {rule.CpuMask} 不一致。");
                                    _retry.RecordFailure(affinityTarget, startTicks);
                                }
                            }
                            else
                            {
                                _ledger.Fail(affinityTarget, applyError ?? "应用失败。");
                                _retry.RecordFailure(affinityTarget, startTicks);
                            }

                            changed = true;
                        }

                        if (needPriority && !_retry.ShouldSkip(priorityTarget, startTicks))
                        {
                            if (_scheduler.TryApply(process.ProcessId, null, rule.Priority, out var applyError))
                            {
                                if (!_scheduler.TryRead(process.ProcessId, out _, out var actualPriority, out _))
                                {
                                    _ledger.MarkUnknown(priorityTarget, "写入后读不到优先级，无法确认是否生效。");
                                }
                                else if (string.Equals(actualPriority, rule.Priority, StringComparison.Ordinal))
                                {
                                    _ledger.Commit(priorityTarget, actualPriority!);
                                    _retry.Clear(priorityTarget, startTicks);
                                }
                                else
                                {
                                    _ledger.Fail(priorityTarget, $"回读优先级 {actualPriority} 与期望 {rule.Priority} 不一致。");
                                    _retry.RecordFailure(priorityTarget, startTicks);
                                }
                            }
                            else
                            {
                                _ledger.Fail(priorityTarget, applyError ?? "应用失败。");
                                _retry.RecordFailure(priorityTarget, startTicks);
                            }

                            changed = true;
                        }

                        if (normalizedCpuSets is not null
                            && cpuSetScheduler is not null
                            && cpuSetScheduler.TryReadCpuSets(process.ProcessId, out var currentCpuSets, out _))
                        {
                            var needCpuSets = PrepareEnforceField(
                                cpuSetsTarget,
                                source,
                                priority,
                                schedPlan.Id,
                                currentCpuSets ?? string.Empty,
                                normalizedCpuSets,
                                startTicks,
                                ref changed);

                            if (needCpuSets && !_retry.ShouldSkip(cpuSetsTarget, startTicks))
                            {
                                ClearOppositeSide(process.ProcessId, rule, writingMask: false, cpuSetScheduler);

                                if (cpuSetScheduler.TryApplyCpuSets(process.ProcessId, normalizedCpuSets, out var csError))
                                {
                                    if (!cpuSetScheduler.TryReadCpuSets(process.ProcessId, out var actualCpuSets, out _))
                                    {
                                        _ledger.MarkUnknown(cpuSetsTarget, "写入后读不到 CPU Sets，无法确认是否生效。");
                                    }
                                    else if (SameCpuSets(actualCpuSets, normalizedCpuSets))
                                    {
                                        _ledger.Commit(cpuSetsTarget, actualCpuSets ?? string.Empty);
                                        _retry.Clear(cpuSetsTarget, startTicks);
                                    }
                                    else
                                    {
                                        _ledger.Fail(cpuSetsTarget, $"回读 CPU Sets {actualCpuSets} 与期望 {normalizedCpuSets} 不一致。");
                                        _retry.RecordFailure(cpuSetsTarget, startTicks);
                                    }

                                    WarnCoreParking(schedPlan.Id);
                                }
                                else
                                {
                                    _ledger.Fail(cpuSetsTarget, csError ?? "应用 CPU Sets 失败。");
                                    _retry.RecordFailure(cpuSetsTarget, startTicks);
                                }

                                changed = true;
                            }
                        }
                    }
                }
            }

            if (changed)
            {
                await PersistLedgerAsync(ct).ConfigureAwait(false);
            }

            ObserveEnforceDuration(started);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 单轮调度强制的耗时预算。超过预算只在日志留一条（每分钟至多一次），
    /// 用于在"机器变卡"之前先发现某一轮变贵，而不是等用户反馈。
    /// </summary>
    private static readonly TimeSpan EnforceBudget = TimeSpan.FromMilliseconds(200);

    private readonly Lock _budgetGate = new();
    private DateTime _lastBudgetWarnAt = DateTime.MinValue;

    private void ObserveEnforceDuration(long startedTimestamp)
    {
        var elapsed = Stopwatch.GetElapsedTime(startedTimestamp);
        if (elapsed < EnforceBudget)
        {
            return;
        }

        var now = DateTime.UtcNow;
        lock (_budgetGate)
        {
            if (now - _lastBudgetWarnAt < TimeSpan.FromMinutes(1))
            {
                return;
            }

            _lastBudgetWarnAt = now;
        }

        _log.Warn(
            $"调度强制单轮耗时 {elapsed.TotalMilliseconds:F0} ms，超出 {EnforceBudget.TotalMilliseconds:F0} ms 预算；账本 {_ledger.Entries.Count} 项。");
    }

    private static bool SameCpuSets(string? actual, string? desired)
    {
        var left = actual ?? string.Empty;
        var right = desired ?? string.Empty;

        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right);
        }

        return CpuSetSpec.TryNormalize(left, out var normalizedLeft, out _)
               && CpuSetSpec.TryNormalize(right, out var normalizedRight, out _)
               && string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
    }

    /// <summary>CPU Set 是软约束：核心停泊开启时实际运行范围可能超出设定集合，按方案提示一次。</summary>
    private void WarnCoreParking(string planId)
    {
        var parked = CoreParkingPercent();
        if (parked is not int percent || percent >= 100)
        {
            return;
        }

        lock (_cpuSetsWarned)
        {
            if (!_cpuSetsWarned.Add($"parking:{planId}"))
            {
                return;
            }
        }

        _log.Warn($"方案 {planId} 的 CPU Sets 已写入，但当前核心停泊 {percent}%，实际运行范围可能超出设定集合。");
    }

    private int? CoreParkingPercent()
    {
        var now = Environment.TickCount64;
        if (now - _parkingTick < 10_000)
        {
            return _parkingValue;
        }

        _parkingTick = now;
        _parkingValue = null;

        var scheme = _power.GetActiveScheme();
        if (scheme is null)
        {
            return null;
        }

        // 按当前供电侧取值：AC 与 DC 的停泊策略本就不同，混用会让插电用户天天看到电池策略的提示。
        var ac = _powerStatus?.OnAcPower ?? true;
        _parkingValue = _power.TryReadValue(scheme.Guid, SubProcessorGroup, CoreParkingSetting, ac, out var value, out _)
                        && value is >= 0 and <= 100
            ? (int)value
            : null;

        return _parkingValue;
    }

    private static readonly Guid SubProcessorGroup = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid CoreParkingSetting = new("0cc5b647-c1df-4637-891a-dec35c318583");

    private long _parkingTick = long.MinValue / 2;
    private int? _parkingValue;

    private void WarnCpuSetsUnavailable(string planId, bool supported)
    {
        lock (_cpuSetsWarned)
        {
            if (!_cpuSetsWarned.Add(planId))
            {
                return;
            }
        }

        _log.Warn(supported
            ? $"方案 {planId} 的 CPU Sets 规则无法解析，持续执行时跳过该字段。"
            : $"方案 {planId} 的 CPU Sets 规则在当前系统不可用，持续执行时跳过该字段（亲和性与优先级不受影响）。");
    }

    /// <summary>
    /// D-02：切换类型先清另一侧（<c>AI_WORK_RULES.md:73</c>）。
    /// </summary>
    /// <remarks>
    /// 只在规则「没有同时指定两侧」时清。若一条规则同时给了 CpuMask 与 CpuSets，
    /// 语义是两者叠加取交集；此时清任一侧都会导致两条路径每 2 秒互相擦除。
    /// 外部程序设的窄亲和性不在此列：那不是本工具写的，清了就是覆盖别人的设置。
    /// </remarks>
    private void ClearOppositeSide(
        int processId,
        SchedulingRule rule,
        bool writingMask,
        IProcessCpuSetScheduler? cpuSetScheduler)
    {
        if (writingMask)
        {
            if (rule.CpuSets is not null || cpuSetScheduler is null)
            {
                return;
            }

            var target = $"sched.{processId}.cpusets";
            if (_ledger.Get(target) is { } entry
                && entry.Owner is OwnerKind.Plan or OwnerKind.Scene
                && cpuSetScheduler.TryApplyCpuSets(processId, null, out _))
            {
                _ledger.MarkReverted(target, "已清除", success: true);
            }

            return;
        }

        if (rule.CpuMask is not null)
        {
            return;
        }

        var affinity = $"sched.{processId}.affinity";
        if (_ledger.Get(affinity) is { } held
            && held.Owner is OwnerKind.Plan or OwnerKind.Scene
            && _scheduler.TryClearAffinity(processId, out _))
        {
            _ledger.MarkReverted(affinity, "已清除", success: true);
        }
    }

    /// <summary>解析 <c>cs.tier.&lt;n&gt;</c>。</summary>
    private static bool TryParseCurveShaperTarget(string target, out int tier)
    {
        tier = 0;
        return target.StartsWith("cs.tier.", StringComparison.Ordinal)
            && int.TryParse(target["cs.tier.".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out tier);
    }

    /// <summary>解析账本里的 <c>低,中,高</c> 三元组。</summary>
    private static bool TryParseCurveShaperTriple(string? text, out int low, out int medium, out int high)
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

    private bool PrepareEnforceField(
        string target,
        string source,
        int priority,
        string planId,
        string? currentValue,
        string? desiredValue,
        long processStartTicks,
        ref bool changed)
    {
        if (desiredValue is null)
        {
            return false;
        }

        var existing = _ledger.Get(target);
        if (existing is not null)
        {
            if (existing.Owner == OwnerKind.User)
            {
                return false;
            }

            if (existing.Owner is OwnerKind.Scene or OwnerKind.Plan
                && existing.Status == LedgerStatus.Applied
                && existing.Priority > priority
                && !string.Equals(existing.Source, source, StringComparison.Ordinal))
            {
                return false;
            }

            if (string.Equals(existing.Source, source, StringComparison.Ordinal)
                && existing.Status == LedgerStatus.Applied)
            {
                if (string.Equals(currentValue, desiredValue, StringComparison.Ordinal))
                {
                    return false;
                }

                _ledger.Acquire(target, source, priority, currentValue, desiredValue, planId, OwnerFor(source), processStartTicks);
                return true;
            }
        }

        var outcome = _ledger.Acquire(target, source, priority, currentValue, desiredValue, planId, OwnerFor(source), processStartTicks);
        if (outcome is not (AcquireOutcome.Acquired or AcquireOutcome.AlreadyOwned))
        {
            return false;
        }

        if (string.Equals(currentValue, desiredValue, StringComparison.Ordinal))
        {
            _ledger.Commit(target, currentValue ?? string.Empty);
            changed = true;
            return false;
        }

        return true;
    }

    /// <summary>
    /// 对单个进程做一次即时下发：不建方案、不进场景，成功后记为用户接管，
    /// 后台 watcher 因 <c>Owner=User</c> 不会再覆盖（见 PrepareEnforceField）。
    /// </summary>
    /// <remarks>
    /// 目标名必须与 watcher 用的一致（<c>sched.{pid}.affinity/priority/cpusets</c>），
    /// 否则接管标记挡不住后台重施加。
    /// </remarks>
    public async Task<ProcessApplyResultDto> ApplyProcessOnceAsync(
        ProcessApplyRequest request,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // PID 会在进程退出后被复用：创建时间对不上就是另一个进程，一律不写。
            if (!_scheduler.TryGetStartTicks(request.Pid, out var ticks) || ticks != request.StartTicks)
            {
                throw new CoreException(
                    ErrorCodes.ProcessStale,
                    $"进程 {request.Pid} 已退出或 PID 已被复用，未写入。");
            }

            var cpuSetScheduler = _scheduler as IProcessCpuSetScheduler;
            var affinityTarget = $"sched.{request.Pid}.affinity";
            var priorityTarget = $"sched.{request.Pid}.priority";
            var cpuSetsTarget = $"sched.{request.Pid}.cpusets";

            if (request.Clear)
            {
                var cleared = _scheduler.TryClearAffinity(request.Pid, out var affinityError);
                string? cpuSetsError = null;
                var cpuSetsCleared = cpuSetScheduler is null
                    || cpuSetScheduler.TryApplyCpuSets(request.Pid, null, out cpuSetsError);

                if (!cleared)
                {
                    return new ProcessApplyResultDto(request.Pid, null, null, null, false, affinityError);
                }

                if (!cpuSetsCleared)
                {
                    return new ProcessApplyResultDto(request.Pid, null, null, null, false, cpuSetsError);
                }

                // 主动放弃接管：先读回清除后的真实值再落账，否则账本里会留着清除前的旧掩码。
                _scheduler.TryRead(request.Pid, out var clearedMask, out _, out _);
                string? clearedCpuSets = null;
                cpuSetScheduler?.TryReadCpuSets(request.Pid, out clearedCpuSets, out _);

                if (clearedMask is not null)
                {
                    _ledger.MarkReverted(affinityTarget, clearedMask, success: true);
                }
                else
                {
                    _ledger.ReleaseUserTakeover(affinityTarget);
                }

                if (clearedCpuSets is not null)
                {
                    _ledger.MarkReverted(cpuSetsTarget, clearedCpuSets, success: true);
                }
                else
                {
                    _ledger.ReleaseUserTakeover(cpuSetsTarget);
                }

                // 优先级没有"系统默认"可写回：只交还所有权，值保持原样。
                _ledger.ReleaseUserTakeover(priorityTarget);
                await PersistLedgerAsync(ct).ConfigureAwait(false);

                return new ProcessApplyResultDto(request.Pid, clearedMask, null, clearedCpuSets, true, null);
            }

            if (request.CpuMask is null && request.Priority is null && request.CpuSets is null)
            {
                return new ProcessApplyResultDto(request.Pid, null, null, null, false, "没有指定要写入的项。");
            }

            if (request.CpuSets is not null && cpuSetScheduler is null)
            {
                return new ProcessApplyResultDto(request.Pid, null, null, null, false, "当前平台不支持 CPU Sets。");
            }

            if ((request.CpuMask is not null || request.Priority is not null)
                && !_scheduler.TryApply(request.Pid, request.CpuMask, request.Priority, out var applyError))
            {
                // 受保护进程会返回 Win32 错误 5，原样带出去让用户看到真实原因。
                return new ProcessApplyResultDto(request.Pid, null, null, null, false, applyError);
            }

            if (request.CpuSets is not null
                && !cpuSetScheduler!.TryApplyCpuSets(request.Pid, request.CpuSets, out var setsError))
            {
                return new ProcessApplyResultDto(request.Pid, null, null, null, false, setsError);
            }

            // 回读实际值再记接管：失败时不能把期望值写成"已接管"。
            _scheduler.TryRead(request.Pid, out var actualMask, out var actualPriority, out _);
            string? actualCpuSets = null;
            cpuSetScheduler?.TryReadCpuSets(request.Pid, out actualCpuSets, out _);

            if (request.CpuMask is not null && actualMask is not null)
            {
                _ledger.MarkUserTakeover(affinityTarget, actualMask);
            }

            if (request.Priority is not null && actualPriority is not null)
            {
                _ledger.MarkUserTakeover(priorityTarget, actualPriority);
            }

            if (request.CpuSets is not null && actualCpuSets is not null)
            {
                _ledger.MarkUserTakeover(cpuSetsTarget, actualCpuSets);
            }

            await PersistLedgerAsync(ct).ConfigureAwait(false);

            return new ProcessApplyResultDto(request.Pid, actualMask, actualPriority, actualCpuSets, true, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 界面直接写 CO（路径 A）：不建方案、不进场景。写前 0xD5 读基线做前值，写后逐核回读，
    /// 一致才记 Owner=User（Restorable=false）；不一致记 Failed 并保留读到的实际值。
    /// 全核同值且平台支持 0x07 时走全核快速路径；0x07 不可用则回落逐核 0x06，不因能力缺失整项失败。
    /// </summary>
    public async Task<CoWriteResultDto> WriteCoOnceAsync(CoWriteRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wanted = new Dictionary<int, int>();
            foreach (var core in request.Cores)
            {
                if (!CurveOptimizerBounds.IsWithinL2(core.Offset))
                {
                    return new CoWriteResultDto(false, $"核 {core.Core} 的 {CurveOptimizerBounds.FormatL2Rejection(core.Offset)}", []);
                }

                wanted[core.Core] = core.Offset;
            }

            if (wanted.Count == 0)
            {
                return new CoWriteResultDto(false, "没有指定要写入的核。", []);
            }

            if (!_tuning.TryReadOffsets(out var baseline, out var readError))
            {
                return new CoWriteResultDto(false, readError ?? "读取当前偏移失败，未写入。", []);
            }

            var previous = baseline.ToDictionary(static offset => offset.Core, static offset => offset.Offset);
            foreach (var core in wanted.Keys)
            {
                if (!previous.ContainsKey(core))
                {
                    return new CoWriteResultDto(false, $"当前平台没有核 {core}，未写入。", []);
                }
            }

            var distinct = wanted.Values.Distinct().ToArray();
            var usedAllCore = false;
            if (distinct.Length == 1
                && wanted.Count == previous.Count
                && _tuning is IAmdAllCoreCoProvider allCore)
            {
                // 全核同值：先试 0x07。失败（例如平台没配这条命令）不当作错误，
                // 直接回落逐核 0x06 —— 结果一律由后面的 0xD5 回读裁决。
                usedAllCore = allCore.TryWriteAllCoreOffset(distinct[0], out _);
            }

            if (!usedAllCore)
            {
                foreach (var pair in wanted.OrderBy(static item => item.Key))
                {
                    _tuning.TryWriteOffset(pair.Key, pair.Value, out _);
                }
            }

            // 无论走哪条路，都以回读为准：0x07 没有回读，固件也可能钳回。
            if (!_tuning.TryReadOffsets(out var after, out var afterError))
            {
                foreach (var core in wanted.Keys)
                {
                    var target = $"cpu.co.{core}";
                    var prev = previous[core].ToString(CultureInfo.InvariantCulture);
                    // 先落一条「最后已知值」再标未知：这样界面上能看到这次写过，而不是什么都没有。
                    _ledger.MarkUserDirectWrite(target, prev, prev);
                    _ledger.MarkUnknown(target, afterError ?? "写入后读不到回读，无法确认是否生效。");
                }

                await PersistLedgerAsync(ct).ConfigureAwait(false);
                return new CoWriteResultDto(false, afterError ?? "写入后读不到回读，无法确认是否生效。", []);
            }

            var actual = after.ToDictionary(static offset => offset.Core, static offset => offset.Offset);
            var failed = 0;
            string? firstError = null;
            foreach (var pair in wanted.OrderBy(static item => item.Key))
            {
                var target = $"cpu.co.{pair.Key}";
                var prev = previous[pair.Key].ToString(CultureInfo.InvariantCulture);
                if (!actual.TryGetValue(pair.Key, out var got))
                {
                    _ledger.MarkUnknown(target, "回读缺少该核。");
                    failed++;
                    firstError ??= $"核 {pair.Key} 回读缺少。";
                    continue;
                }

                var actualText = got.ToString(CultureInfo.InvariantCulture);
                if (got == pair.Value)
                {
                    _ledger.MarkUserDirectWrite(target, prev, actualText);
                }
                else
                {
                    _ledger.MarkUserDirectWrite(target, prev, actualText);
                    _ledger.Fail(target, $"回读 {actualText} 与写入 {pair.Value} 不一致。");
                    failed++;
                    firstError ??= $"核 {pair.Key} 回读 {actualText} 与写入 {pair.Value} 不一致。";
                }
            }

            await PersistLedgerAsync(ct).ConfigureAwait(false);

            var cores = actual
                .Where(item => wanted.ContainsKey(item.Key))
                .OrderBy(static item => item.Key)
                .Select(item => new CoreOffsetDto(
                    item.Key,
                    item.Value,
                    _tuning is ICpuCcdTopologyProvider topology && topology.TryGetCoreCcd(item.Key, out var ccd) ? ccd : null))
                .ToArray();

            return new CoWriteResultDto(failed == 0, firstError, cores);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 界面直接写 FMax（路径 A）：0x70 写、0x6E 回读。被固件钳回时返回失败但带上实际值，
    /// 账本仍记 Owner=User，避免场景把用户手调的值覆盖掉。
    /// </summary>
    public async Task<FMaxWriteResultDto> WriteFMaxOnceAsync(int mhz, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (mhz <= 0)
            {
                return new FMaxWriteResultDto(false, "FMax 必须是正整数频率。", null);
            }

            if (_tuning is not IFMaxTuningProvider fmax)
            {
                return new FMaxWriteResultDto(false, "当前调校通道不支持 FMax 读写。", null);
            }

            if (!fmax.TryReadFMax(out var previous, out var readError))
            {
                return new FMaxWriteResultDto(false, readError ?? "读取当前 FMax 失败，未写入。", null);
            }

            var writeResult = fmax.TryWriteFMax(mhz, out var writeError);
            if (writeResult == FMaxWriteResult.Unsupported)
            {
                return new FMaxWriteResultDto(false, writeError ?? "平台未实现 Boost Limit 消息。", previous);
            }

            if (!fmax.TryReadFMax(out var actual, out _))
            {
                _ledger.MarkUnknown("cpu.fmax", "写入后读不到回读，无法确认是否生效。");
                await PersistLedgerAsync(ct).ConfigureAwait(false);
                return new FMaxWriteResultDto(false, "写入后读不到回读，无法确认是否生效。", null);
            }

            var previousText = previous.ToString(CultureInfo.InvariantCulture);
            var actualText = actual.ToString(CultureInfo.InvariantCulture);
            _ledger.MarkUserDirectWrite("cpu.fmax", previousText, actualText);

            var ok = writeResult == FMaxWriteResult.Applied
                && FMaxTolerance.Within(actualText, mhz.ToString(CultureInfo.InvariantCulture));
            if (!ok)
            {
                var reason = writeError
                    ?? $"回读 {actualText} MHz 与写入 {mhz} MHz 不一致（固件钳回或拒绝）。";
                _ledger.Fail("cpu.fmax", reason);
                await PersistLedgerAsync(ct).ConfigureAwait(false);
                return new FMaxWriteResultDto(false, reason, actual);
            }

            await PersistLedgerAsync(ct).ConfigureAwait(false);
            return new FMaxWriteResultDto(true, null, actual);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 界面直接写 Intel 三个电压平面与 8 档睿频（路径 A）。本机 AMD 不可真机验证，
    /// 行为由 Fake 单测覆盖：每项写后回读，一致才记 Owner=User，不一致记 Failed 并带实际值。
    /// </summary>
    public async Task<IntelWriteResultDto> WriteIntelOnceAsync(IntelWriteRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_intel is null)
            {
                return new IntelWriteResultDto(false, "未装配 Intel MSR 调校通道。", null, null, null, null);
            }

            if (request.CoreMillivolts is null
                && request.GraphicsMillivolts is null
                && request.CacheMillivolts is null
                && request.TurboRatios is null)
            {
                return new IntelWriteResultDto(false, "没有指定要写入的项。", null, null, null, null);
            }

            var errors = new List<string>();

            // Intel 电压平面位（0x150 低 8 位）：与 IntelMsrBits 的 CorePlane/GraphicsPlane/CachePlane 同值，
            // 这里写常量是为了不让 Core 依赖 Windows 专用命名空间。
            const int corePlane = 0;
            const int graphicsPlane = 1 << 8;
            const int cachePlane = 1 << 9;

            var planes = new (int Plane, int? Value, string Target)[]
            {
                (corePlane, request.CoreMillivolts, "cpu.intel.voltage"),
                (graphicsPlane, request.GraphicsMillivolts, "cpu.intel.gt"),
                (cachePlane, request.CacheMillivolts, "cpu.intel.cache"),
            };

            if (request.TurboRatios is { } ratios && ratios.Length is < 1 or > 8)
            {
                errors.Add($"睿频倍频需要 1..8 档，收到 {ratios.Length} 档。");
            }

            foreach (var (plane, value, target) in planes)
            {
                if (value is not { } millivolts)
                {
                    continue;
                }

                if (!_intel.TryWriteVoltagePlane(plane, millivolts, out var planeError))
                {
                    errors.Add(planeError ?? $"平面 0x{plane:X} 写入失败。");
                    continue;
                }

                _ledger.MarkUserDirectWrite(target, null, millivolts.ToString(CultureInfo.InvariantCulture));
            }

            if (request.TurboRatios is { Length: > 0 } turbo && turbo.Length <= 8)
            {
                if (!_intel.TryWriteTurboRatios(turbo, out var turboError))
                {
                    errors.Add(turboError ?? "睿频倍频写入失败。");
                }
                else
                {
                    _ledger.MarkUserDirectWrite(
                        "cpu.intel.turbo",
                        null,
                        string.Join(",", turbo.Select(static r => r.ToString(CultureInfo.InvariantCulture))));
                }
            }

            // 回读是唯一可信来源：写入方法内部已校验，这里再把当前值整体带回界面。
            if (!_intel.TryRead(out var state, out var readError))
            {
                errors.Add(readError ?? "写入后读不到回读。");
                await PersistLedgerAsync(ct).ConfigureAwait(false);
                return new IntelWriteResultDto(false, string.Join("；", errors), null, null, null, null);
            }

            await PersistLedgerAsync(ct).ConfigureAwait(false);

            return new IntelWriteResultDto(
                errors.Count == 0,
                errors.Count == 0 ? null : string.Join("；", errors),
                state.VoltageOffsetMillivolts,
                state.GraphicsVoltageOffsetMillivolts,
                state.CacheVoltageOffsetMillivolts,
                state.TurboRatios is { } readRatios ? [.. readRatios] : null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 界面直接写运行时 OC（RSMU）。除 PBO Scalar 外都没有回读通道，
    /// 所以结果里只用「SMU 已接受」措辞，不写「已生效」。
    /// </summary>
    public async Task<OcWriteResultDto> WriteOcOnceAsync(OcWriteRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_tuning is not IAmdOcProvider oc)
            {
                return new OcWriteResultDto(false, [], [], "当前调校通道不支持运行时 OC。");
            }

            if (request.OcMode is null
                && request.AllCoreMhz is null
                && request.PerCoreMhz is null
                && request.CpuMillivolts is null
                && request.PboScalar is null)
            {
                return new OcWriteResultDto(false, [], [], "没有指定要写入的项。");
            }

            var accepted = new List<string>();
            var failed = new List<string>();

            if (request.OcMode is { } mode)
            {
                if (oc.TrySetOcMode(mode, out var modeError))
                {
                    accepted.Add(mode ? "OC 模式已开启" : "OC 模式已关闭");
                    _ledger.MarkUserDirectWrite("cpu.oc.mode", null, mode ? "1" : "0");
                }
                else
                {
                    failed.Add(modeError ?? "OC 模式切换失败。");
                }
            }

            if (request.AllCoreMhz is { } allMhz)
            {
                if (oc.TrySetAllCoreFrequency(allMhz, out var allError))
                {
                    accepted.Add($"全核 {allMhz} MHz 已被 SMU 接受（无回读）");
                    _ledger.MarkUserDirectWrite("cpu.oc.freq.all", null, allMhz.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    failed.Add(allError ?? "全核频率写入失败。");
                }
            }

            if (request.PerCoreMhz is { } coreMhz && request.PerCoreMask is { } coreMask)
            {
                if (oc.TrySetPerCoreFrequency(coreMask, coreMhz, out var perError))
                {
                    accepted.Add($"核掩码 0x{coreMask:X} 的 {coreMhz} MHz 已被 SMU 接受（无回读）");
                    _ledger.MarkUserDirectWrite(
                        "cpu.oc.freq.mask",
                        null,
                        string.Create(CultureInfo.InvariantCulture, $"0x{coreMask:X}:{coreMhz}"));
                }
                else
                {
                    failed.Add(perError ?? "单核频率写入失败。");
                }
            }
            else if (request.PerCoreMhz is not null)
            {
                failed.Add("单核频率需要同时给核掩码。");
            }

            if (request.CpuMillivolts is { } millivolts)
            {
                if (oc.TrySetCpuVid(millivolts, out var voltError))
                {
                    accepted.Add($"CPU 电压 {millivolts} mV 已被 SMU 接受（无回读）");
                    _ledger.MarkUserDirectWrite("cpu.oc.vid", null, millivolts.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    failed.Add(voltError ?? "CPU 电压写入失败。");
                }
            }

            if (request.PboScalar is { } scalar)
            {
                if (oc.TrySetPboScalar(scalar, out var scalarError))
                {
                    // 0x5B 之后用 0x6D 回读，这一项是唯一能确认的。
                    if (oc.TryReadPboScalar(out var actual, out _))
                    {
                        accepted.Add($"PBO Scalar 回读 {actual}");
                        _ledger.MarkUserDirectWrite("cpu.oc.pbscalar", null, actual.ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        accepted.Add("PBO Scalar 已被 SMU 接受，但读不到回读值");
                    }
                }
                else
                {
                    failed.Add(scalarError ?? "PBO Scalar 写入失败。");
                }
            }

            await PersistLedgerAsync(ct).ConfigureAwait(false);

            return new OcWriteResultDto(
                failed.Count == 0,
                accepted,
                failed,
                failed.Count == 0 ? null : string.Join("；", failed));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ReleaseTakeoverAsync(string target, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ledger.ReleaseUserTakeover(target))
            {
                return false;
            }

            await PersistLedgerAsync(ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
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
            var status = _tuning.Query();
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
            if (!_tuning.TryReadOffsets(out var offsets, out var readError))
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

                var topology = _tuning as ICpuCcdTopologyProvider;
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
                if (allCoreOffset is { } offset && _tuning is IAmdAllCoreCoProvider)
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

                    outcomes.Add(ApplyTarget(
                        target,
                        plan.Id,
                        source,
                        priority,
                        current.ToString(CultureInfo.InvariantCulture),
                        desired.ToString(CultureInfo.InvariantCulture),
                        () => _tuning.TryWriteOffset(item.CoreIndex, desired, out var writeError) ? null : writeError,
                        () => ReadCoreOffset(item.CoreIndex)));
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
            if (_tuning is not IFMaxTuningProvider fmax)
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
                var outcome = ApplyTarget(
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
                    _ledger.Skip("cpu.fmax", outcome.Failure ?? "平台未实现 Boost Limit 消息。");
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
            else if (_intel is null)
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
                var intelStatus = _intel.Query();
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
                else if (!_intel.TryRead(out var intelState, out var intelReadError))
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
                    outcomes.Add(ApplyTarget(
                        "cpu.intel.voltage",
                        plan.Id,
                        source,
                        priority,
                        intelState.VoltageOffsetMillivolts.ToString(CultureInfo.InvariantCulture),
                        desiredMv.ToString(CultureInfo.InvariantCulture),
                        () => _intel.TryWriteVoltageOffset(desiredMv, out var writeError) ? null : writeError,
                        () => _intel.TryRead(out var actual, out _)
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
            outcomes.AddRange(ApplyPowerLimits(plan, powerLimits, source, priority, allowRaise));
        }

        return (outcomes, outcomes.Count == 0 ? "方案没有核、FMax、Curve Shaper、运行时 OC、Intel 电压偏移或功耗墙配置。" : null);
    }

    /// <summary>
    /// 硬件功耗墙写入。逐项记账、一次下发：provider 的写入是整表命令，但账本按项持有，
    /// 回退时才能只写回某一项。
    /// </summary>
    /// <remarks>
    /// 可选模块未启用、平台不支持、读不到基线一律 Skipped——这是能力缺失，不是方案失败。
    /// 写入后的四态由 provider 给出：Applied 才记成功；Diverged 是固件折算，回读与请求不符，按未生效记；
    /// Accepted 表示该项没有回读通道，只能记 Unknown，不得冒充成功。
    /// </remarks>
    private IReadOnlyList<TargetOutcome> ApplyPowerLimits(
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

        if (_powerLimits is null)
        {
            return [PowerLimitSkipped("未装配硬件功耗墙通道。")];
        }

        if (_powerLimitsEnabled is not null && !_powerLimitsEnabled())
        {
            return [PowerLimitSkipped("可选模块 power-limits 未启用。")];
        }

        var (availability, availabilityDetail) = _powerLimits.ProbePowerLimit();
        if (availability != HardwareAvailability.Available)
        {
            return [PowerLimitSkipped(availabilityDetail ?? availability.ToString())];
        }

        if (PowerLimitBounds.Validate(limits) is { } invalid)
        {
            return [PowerLimitSkipped(invalid)];
        }

        if (!_powerLimits.TryReadCurrentPowerLimits(out var before, out var readError))
        {
            return [PowerLimitSkipped(readError ?? "读取当前功耗墙失败，未写入。")];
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
            var result = _ledger.Acquire(item.Target, source, priority, item.Previous, desired, plan.Id, OwnerFor(source));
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

        var applied = _powerLimits.ApplyPowerLimits(limits);
        if (applied.RejectedReason is { } rejected)
        {
            foreach (var item in acquired)
            {
                _ledger.Fail(item.Target, rejected);
                outcomes.Add(OutcomeFromLedger(item.Target));
            }

            return outcomes;
        }

        var byKey = applied.Items.ToDictionary(static item => item.Item, StringComparer.OrdinalIgnoreCase);
        foreach (var item in acquired)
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
                // 两条信息都要留：写入了什么，以及为什么不能回退。
                var accepted = (write.Detail ?? "写入已接受").TrimEnd('。', '.');
                _ledger.MarkNotRestorable(item.Target, $"{accepted}；该项没有可回退的基线读数。");
            }
            else if (IsUnverifiedPowerLimit(item.Target) && write.State != PowerLimitWriteState.Rejected)
            {
                // 有基线且写下去了：影子推进到本次请求值。PreviousValue 不动，否则 revert 会把本次写入当基线。
                AdvanceBaseline(item.Key, item.Value);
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
    private (string? Actual, string? Error) RestorePowerLimit(string field, int target)
    {
        if (_powerLimits is null)
        {
            return (null, "未装配硬件功耗墙通道。");
        }

        if (_powerLimitsEnabled is not null && !_powerLimitsEnabled())
        {
            return (null, "可选模块 power-limits 未启用。");
        }

        var request = target;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var result = _powerLimits.ApplyPowerLimits(RequestFor(field, request));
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
    /// 未被拒即视为写下去了（由 Restore 记「未确认」），被拒则如实报错并保留条目等待重试。
    /// </summary>
    private (string? Actual, string? Error) RestoreUnconfirmedPowerLimit(string field, int value)
    {
        if (_powerLimits is null)
        {
            return (null, "未装配硬件功耗墙通道。");
        }

        if (_powerLimitsEnabled is not null && !_powerLimitsEnabled())
        {
            return (null, "可选模块 power-limits 未启用。");
        }

        var result = _powerLimits.ApplyPowerLimits(RequestFor(field, value));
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
        AdvanceBaseline(field, value);
        return (null, null);
    }

    private static bool IsUnverifiedPowerLimit(string target) =>
        string.Equals(target, "cpu.power.limit.tdc", StringComparison.Ordinal)
        || string.Equals(target, "cpu.power.limit.edc", StringComparison.Ordinal);

    /// <summary>运行时 OC 里没有回读通道的项：写入只能记「SMU 已接受」，回退只能释放所有权。</summary>
    private static bool IsWriteOnlyOcTarget(string target) =>
        string.Equals(target, "cpu.oc.freq.all", StringComparison.Ordinal)
        || string.Equals(target, "cpu.oc.voltage", StringComparison.Ordinal);

    /// <summary>当前有效的影子基线。跨整机重启后视为不存在——固件已复位，旧基线不代表当前状态。</summary>
    private PowerLimitBaseline? CurrentBaseline()
    {
        if (_powerBaseline is not { } baseline || baseline.IsEmpty)
        {
            return null;
        }

        if (_boot is not null && (baseline.BootTimeUtc - _boot.BootTimeUtc).Duration() > BootTolerance)
        {
            return null;
        }

        return baseline;
    }

    private void AdvanceBaseline(string field, int value)
    {
        var current = _powerBaseline ?? new PowerLimitBaseline(null, null, _boot?.BootTimeUtc ?? DateTimeOffset.UtcNow);
        _powerBaseline = field switch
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
    public async Task<PowerLimitBaseline?> DeclarePowerBaselineAsync(
        int? tdcAmps,
        int? edcAmps,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var baseline = new PowerLimitBaseline(tdcAmps, edcAmps, _boot?.BootTimeUtc ?? DateTimeOffset.UtcNow);
            _powerBaseline = baseline.IsEmpty ? null : baseline;
            await _store.UpdateAsync(document => document with { PowerLimitBaseline = _powerBaseline }, ct).ConfigureAwait(false);

            _log.Info(
                $"声明 TDC/EDC 基线：TDC {FormatInt(tdcAmps) ?? "-"} A，EDC {FormatInt(edcAmps) ?? "-"} A（请求值，非回读值）。");
            return _powerBaseline;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 启动时清理上一开机周期的影子基线。必须在 <c>SceneEngine.RecoverAsync</c> 之前调用：
    /// 它会覆写 <c>LastBootTimeUtc</c>，之后再比对就永远相等。这里比的是基线自带的开机时间，不依赖那个字段。
    /// </summary>
    public async Task<bool> ClearStalePowerBaselineAsync(CancellationToken ct = default)
    {
        if (_powerBaseline is not { } baseline || _boot is null)
        {
            return false;
        }

        if ((baseline.BootTimeUtc - _boot.BootTimeUtc).Duration() <= BootTolerance)
        {
            return false;
        }

        _powerBaseline = null;
        await _store.UpdateAsync(document => document with { PowerLimitBaseline = null }, ct).ConfigureAwait(false);
        _log.Info("检测到整机重启：TDC/EDC 影子基线已清空（固件已复位，旧基线不再有效）。");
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
    public PowerLimitRaiseCheck CheckPowerLimitRaise(PowerLimitRequest limits)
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
                    fused = _powerLimits is not null && _powerLimits.TryReadFusedPowerLimits(out var read, out _)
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

    private static TargetOutcome PowerLimitSkipped(string reason) =>
        new("cpu.power.limit", null, null, null, LedgerStatus.Skipped, reason);

    private static string? FormatInt(int? value) =>
        value?.ToString(CultureInfo.InvariantCulture);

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

    private static PowerLimitRequest RequestFor(string field, int value) => field switch
    {
        "fast" => new PowerLimitRequest(value, null, null, null),
        "slow" => new PowerLimitRequest(null, value, null, null),
        "tdc" => new PowerLimitRequest(null, null, value, null),
        _ => new PowerLimitRequest(null, null, null, value),
    };

    /// <summary>只写一项并回读。回退与漂移重放共用；没有回读通道的项按失败返回，不冒充成功。</summary>
    private (string? Actual, string? Error) WritePowerLimit(string field, int value)
    {
        if (_powerLimits is null)
        {
            return (null, "未装配硬件功耗墙通道。");
        }

        if (_powerLimitsEnabled is not null && !_powerLimitsEnabled())
        {
            return (null, "可选模块 power-limits 未启用。");
        }

        var result = _powerLimits.ApplyPowerLimits(RequestFor(field, value));
        if (result.RejectedReason is { } rejected)
        {
            return (null, rejected);
        }

        var write = result.Items.FirstOrDefault(item => string.Equals(item.Item, field, StringComparison.OrdinalIgnoreCase));
        if (write is null)
        {
            return (null, "提供者没有回报该项结果。");
        }

        return write.State switch
        {
            PowerLimitWriteState.Applied or PowerLimitWriteState.Diverged when write.Actual is { } actual =>
                (FormatInt(actual), null),
            PowerLimitWriteState.Accepted => (null, "该通道无回读，无法确认是否生效。"),
            _ => (null, write.Detail ?? "写入被拒。"),
        };
    }

    private (IReadOnlyList<TargetOutcome> Targets, string? Error) ApplyPower(
        PowerPlan plan,
        string source,
        int priority)
    {
        var outcomes = new List<TargetOutcome>();
        var active = _power.GetActiveScheme();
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
                        TargetName(schemeId, subGroup, settingId, ac),
                        $"电源值不是整数：{text}。"));
                    continue;
                }

                var targetName = TargetName(schemeId, subGroup, settingId, ac);
                if (!_power.TryReadValue(schemeId, subGroup, settingId, ac, out var current, out var readError))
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

                outcomes.Add(ApplyTarget(
                    targetName,
                    plan.Id,
                    source,
                    priority,
                    current.ToString(CultureInfo.InvariantCulture),
                    desired.ToString(CultureInfo.InvariantCulture),
                    () => _power.TryWriteValue(schemeId, subGroup, settingId, ac, desired, out var error) ? null : error,
                    () => _power.TryReadValue(schemeId, subGroup, settingId, ac, out var value, out _)
                        ? value.ToString(CultureInfo.InvariantCulture)
                        : null));
            }
        }

        // 写值后要重新激活一次才刷新生效；但只在目标本来就是活动方案时做。
        // 目标不是活动方案时激活等于替用户切方案，改动留在那个方案里，等它被（用户）激活时生效。
        string? activateError = null;
        if (schemeId == active?.Guid
            && outcomes.Any(static outcome => outcome.Status == LedgerStatus.Applied)
            && !_power.TrySetActiveScheme(schemeId, out var setError))
        {
            activateError = setError ?? "重新激活电源方案失败，部分设置可能未立即生效。";
        }

        return (outcomes, activateError);
    }

    /// <summary>
    /// Curve Shaper：逐频段写 0xA6，随后用 0x84 回读全部 15 项比对。
    /// 与 CO 互斥：写之前先把账本里其它来源持有的 <c>cpu.co.*</c> 回退掉（自动回退，界面与 CLI 都会声明）。
    /// </summary>
    /// <summary>
    /// 全核 CO 一次下发（0x07），随后用 0xD5 逐核回读填账本。
    /// 0x07 没有回读，所以「写入成功」不足以判 Applied——必须逐核比对。
    /// 返回 null 表示「这条快速路径不该由我处理」：0x07 是一次写全核，只要有一个核被用户接管
    /// 或被更高优先级场景持有，就不能只写允许的那部分，必须整条让给逐核 0x06，
    /// 由 ApplyTarget 逐核给出 Skipped，而不是在这里越权覆盖。
    /// </summary>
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
            acquired[core] = _ledger.Acquire(
                $"cpu.co.{core}",
                source,
                priority,
                previous[core].ToString(CultureInfo.InvariantCulture),
                desired,
                planId,
                OwnerFor(source),
                0);
        }

        if (acquired.Values.Any(static outcome => outcome is AcquireOutcome.DeniedUserOwned or AcquireOutcome.DeniedLowerPriority))
        {
            return null;
        }

        var outcomes = new List<TargetOutcome>();
        var provider = (IAmdAllCoreCoProvider)_tuning;

        if (!provider.TryWriteAllCoreOffset(offset, out var writeError))
        {
            foreach (var core in previous.Keys.Order())
            {
                _ledger.Fail($"cpu.co.{core}", writeError ?? "全核 CO 写入失败。");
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

        if (!_tuning.TryReadOffsets(out var after, out var readError))
        {
            // 0x07 已经发出去了但读不回来：每个核都必须落 Unknown，
            // 否则 plans.revert 找不到可回退条目，用户会被卡在「写过了却退不掉」。
            foreach (var core in previous.Keys.Order())
            {
                _ledger.MarkUnknown($"cpu.co.{core}", readError ?? "全核 CO 写入后读不到回读，无法确认是否生效。");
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
                _ledger.MarkUnknown(target, "回读缺少该核。");
                outcomes.Add(new TargetOutcome(target, prev, desired, null, LedgerStatus.Unknown, "回读缺少该核。"));
                continue;
            }

            var actualText = got.ToString(CultureInfo.InvariantCulture);
            if (got == offset)
            {
                _ledger.Commit(target, actualText);
                outcomes.Add(new TargetOutcome(target, prev, desired, actualText, LedgerStatus.Applied, null));
            }
            else
            {
                _ledger.Fail(target, $"回读 {actualText} 与期望 {desired} 不一致。");
                outcomes.Add(new TargetOutcome(target, prev, desired, actualText, LedgerStatus.Failed, "回读与期望不一致。"));
            }
        }

        return outcomes;
    }

    /// <summary>方案是否带 Intel 调校（新复合字段或旧的单值字段）。</summary>
    private static bool HasIntelTuning(CpuTuningPlan plan) =>
        plan.Intel is not null || plan.IntelVoltageOffsetMillivolts is not null;

    /// <summary>
    /// Intel 三平面电压与八档睿频。逐项记账、写后回读：四个目标各自独立所有权，
    /// 回退时只写回被本方案改过的那一项。
    /// </summary>
    private IReadOnlyList<TargetOutcome> ApplyIntel(
        IntelTuningConfig config,
        string planId,
        string source,
        int priority)
    {
        var outcomes = new List<TargetOutcome>();

        if (_intel is null)
        {
            outcomes.Add(new TargetOutcome(
                "cpu.intel", null, null, null, LedgerStatus.Skipped, "未装配 Intel MSR 调校通道。"));
            return outcomes;
        }

        var status = _intel.Query();
        if (status.Availability != HardwareAvailability.Available)
        {
            outcomes.Add(new TargetOutcome(
                "cpu.intel", null, null, null, LedgerStatus.Skipped, status.Detail ?? status.Availability.ToString()));
            return outcomes;
        }

        if (!_intel.TryRead(out var before, out var readError))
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

            outcomes.Add(ApplyTarget(
                target,
                planId,
                source,
                priority,
                currentText,
                desiredText,
                () => _intel.TryWriteVoltagePlane(plane, millivolts, out var writeError) ? null : writeError,
                () => _intel.TryRead(out var after, out _)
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

            outcomes.Add(ApplyTarget(
                "cpu.intel.turbo",
                planId,
                source,
                priority,
                current,
                desired,
                () => _intel.TryWriteTurboRatios(ratios, out var turboError) ? null : turboError,
                () => _intel.TryRead(out var after, out _) && after.TurboRatios is { Count: > 0 } afterRatios
                    ? string.Join(",", afterRatios.Select(static r => r.ToString(CultureInfo.InvariantCulture)))
                    : null));
        }

        return outcomes;
    }

    /// <summary>
    /// AMD 运行时 OC。除 PBO Scalar 外没有回读通道：写入成功只能记
    /// <see cref="LedgerStatus.Unknown"/>（SMU 已接受，实际值无法确认），不得冒充已生效。
    /// 与 FMax 互斥，写入前先回退本方案或其它来源持有的 cpu.fmax。
    /// </summary>
    private IReadOnlyList<TargetOutcome> ApplyRuntimeOc(
        RuntimeOcConfig config,
        string planId,
        string source,
        int priority)
    {
        var outcomes = new List<TargetOutcome>();

        if (_tuning is not IAmdOcProvider oc)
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

            outcomes.Add(ApplyTarget(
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

    /// <summary>
    /// 无回读通道的写入：写成功即记 Unknown（SMU 接受，实际值不可确认），
    /// 账本仍持有所有权以便按前值回退。
    /// </summary>
    private TargetOutcome ApplyWriteOnly(
        string target,
        string planId,
        string source,
        int priority,
        string desired,
        Func<string?> write,
        string note)
    {
        var acquired = _ledger.Acquire(target, source, priority, null, desired, planId, OwnerFor(source), 0);
        if (acquired is AcquireOutcome.DeniedUserOwned or AcquireOutcome.DeniedLowerPriority)
        {
            return new TargetOutcome(target, null, desired, null, LedgerStatus.Skipped, DenialReason(acquired));
        }

        var writeError = write();
        if (writeError is not null)
        {
            _ledger.Fail(target, writeError);
            return new TargetOutcome(target, null, desired, null, LedgerStatus.Failed, writeError);
        }

        _ledger.MarkUnknown(target, note);
        return new TargetOutcome(target, null, desired, null, LedgerStatus.Unknown, note);
    }

    private IReadOnlyList<TargetOutcome> ApplyCurveShaper(
        CurveShaperConfig config,
        string planId,
        string source,
        int priority)
    {
        var outcomes = new List<TargetOutcome>();

        if (_tuning is not ICurveShaperProvider provider)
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
            var previous = FormatCurveShaperTriple(current, tier);

            if (string.Equals(previous, desired, StringComparison.Ordinal))
            {
                // 值相同也要过所有权：用户接管或被更高优先级场景持有时，账本不能被本方案改写。
                var acquired = _ledger.Acquire(target, source, priority, previous, desired, planId, OwnerFor(source), 0);
                if (acquired is AcquireOutcome.DeniedUserOwned or AcquireOutcome.DeniedLowerPriority)
                {
                    outcomes.Add(new TargetOutcome(target, previous, desired, previous, LedgerStatus.Skipped, DenialReason(acquired)));
                    continue;
                }

                _ledger.Commit(target, desired);
                outcomes.Add(new TargetOutcome(target, previous, desired, desired, LedgerStatus.Applied, null));
                continue;
            }

            outcomes.Add(ApplyTarget(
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

                    return FormatCurveShaperTriple(after, tier);
                },
                static (actual, wanted) => string.Equals(actual, wanted, StringComparison.Ordinal)));
        }

        return outcomes;
    }

    /// <summary>按条件回退账本条目（用于互斥项：CO ↔ CS）。返回成功回退的目标名。</summary>
    private List<string> ReleaseTargets(Func<LedgerEntry, bool> match)
    {
        var released = new List<string>();
        foreach (var entry in _ledger.Entries.Where(match).ToArray())
        {
            if (!StateLedger.IsHeld(entry))
            {
                continue;
            }

            var (actual, error) = RestoreTarget(entry);
            if (error is null)
            {
                _ledger.MarkReverted(entry.Target, actual ?? entry.PreviousValue ?? string.Empty, success: true);
                released.Add(entry.Target);
            }
            else
            {
                _ledger.MarkReverted(entry.Target, entry.PreviousValue ?? string.Empty, success: false, error);
            }
        }

        return released;
    }

    private (IReadOnlyList<TargetOutcome> Targets, string? Error) ApplyScheduling(
        SchedulingPlan plan,
        string source,
        int priority)
    {
        var outcomes = new List<TargetOutcome>();

        foreach (var rule in plan.Rules)
        {
            // 与持续监控同一口径：禁用的规则不下发。
            if (!rule.Enabled)
            {
                continue;
            }

            var processes = _scheduler.Find(rule.ProcessMatch);
            if (processes.Count == 0)
            {
                outcomes.Add(new TargetOutcome(
                    $"sched.{rule.ProcessMatch}",
                    null,
                    rule.CpuMask ?? rule.Priority ?? rule.CpuSets,
                    null,
                    LedgerStatus.Skipped,
                    "未找到匹配进程。"));
                continue;
            }

            var cpuSetScheduler = _scheduler as IProcessCpuSetScheduler;
            string? cpuSetsDetail = null;
            var cpuSetsSupported = cpuSetScheduler is not null && cpuSetScheduler.IsCpuSetsSupported(out cpuSetsDetail);

            foreach (var process in processes)
            {
                var startTicks = StartTicksOf(process);
                DropStaleSchedulingEntries(process.ProcessId, startTicks);

                if (!_scheduler.TryRead(process.ProcessId, out var currentMask, out var currentPriority, out _))
                {
                    outcomes.Add(InvalidTarget($"sched.{process.ProcessId}", "无法读取当前调度设置。"));
                    continue;
                }

                var affinityTarget = $"sched.{process.ProcessId}.affinity";
                var priorityTarget = $"sched.{process.ProcessId}.priority";
                var cpuSetsTarget = $"sched.{process.ProcessId}.cpusets";

                string? maskToApply = null;
                if (rule.CpuMask is not null)
                {
                    var outcome = _ledger.Acquire(affinityTarget, source, priority, currentMask, rule.CpuMask, plan.Id, OwnerFor(source), startTicks);
                    if (outcome is AcquireOutcome.Acquired or AcquireOutcome.AlreadyOwned)
                    {
                        maskToApply = rule.CpuMask;
                    }
                    else
                    {
                        outcomes.Add(new TargetOutcome(
                            affinityTarget,
                            currentMask,
                            rule.CpuMask,
                            currentMask,
                            LedgerStatus.Skipped,
                            DenialReason(outcome)));
                    }
                }

                string? priorityToApply = null;
                if (rule.Priority is not null)
                {
                    var outcome = _ledger.Acquire(priorityTarget, source, priority, currentPriority, rule.Priority, plan.Id, OwnerFor(source), startTicks);
                    if (outcome is AcquireOutcome.Acquired or AcquireOutcome.AlreadyOwned)
                    {
                        priorityToApply = rule.Priority;
                    }
                    else
                    {
                        outcomes.Add(new TargetOutcome(
                            priorityTarget,
                            currentPriority,
                            rule.Priority,
                            currentPriority,
                            LedgerStatus.Skipped,
                            DenialReason(outcome)));
                    }
                }

                // 亲和性与优先级分开写入：一项失败时另一项的结果必须保留，不能合并成一个失败。
                if (maskToApply is not null)
                {
                    ClearOppositeSide(process.ProcessId, rule, writingMask: true, cpuSetScheduler);

                    if (_scheduler.TryApply(process.ProcessId, maskToApply, null, out var applyError))
                    {
                        if (!_scheduler.TryRead(process.ProcessId, out var actualMask, out _, out _))
                        {
                            _ledger.MarkUnknown(affinityTarget, "写入后读不到掩码，无法确认是否生效。");
                        }
                        else if (SameMask(actualMask, maskToApply))
                        {
                            _ledger.Commit(affinityTarget, actualMask!);
                        }
                        else
                        {
                            _ledger.Fail(affinityTarget, $"回读掩码 {actualMask} 与期望 {maskToApply} 不一致。");
                        }
                    }
                    else
                    {
                        _ledger.Fail(affinityTarget, applyError ?? "应用失败。");
                    }

                    outcomes.Add(OutcomeFromLedger(affinityTarget));
                }

                if (priorityToApply is not null)
                {
                    if (_scheduler.TryApply(process.ProcessId, null, priorityToApply, out var applyError))
                    {
                        if (!_scheduler.TryRead(process.ProcessId, out _, out var actualPriority, out _))
                        {
                            _ledger.MarkUnknown(priorityTarget, "写入后读不到优先级，无法确认是否生效。");
                        }
                        else if (string.Equals(actualPriority, priorityToApply, StringComparison.Ordinal))
                        {
                            _ledger.Commit(priorityTarget, actualPriority!);
                        }
                        else
                        {
                            _ledger.Fail(priorityTarget, $"回读优先级 {actualPriority} 与期望 {priorityToApply} 不一致。");
                        }
                    }
                    else
                    {
                        _ledger.Fail(priorityTarget, applyError ?? "应用失败。");
                    }

                    outcomes.Add(OutcomeFromLedger(priorityTarget));
                }

                if (rule.CpuSets is not null)
                {
                    if (!CpuSetSpec.TryNormalize(rule.CpuSets, out var normalizedCpuSets, out var parseError))
                    {
                        outcomes.Add(new TargetOutcome(
                            cpuSetsTarget,
                            null,
                            rule.CpuSets,
                            null,
                            LedgerStatus.Skipped,
                            parseError ?? "CPU Sets 格式非法。"));
                    }
                    else if (!cpuSetsSupported || cpuSetScheduler is null)
                    {
                        outcomes.Add(new TargetOutcome(
                            cpuSetsTarget,
                            null,
                            normalizedCpuSets,
                            null,
                            LedgerStatus.Skipped,
                            cpuSetsDetail ?? "当前调度器不支持 CPU Sets。"));
                    }
                    else if (!cpuSetScheduler.TryReadCpuSets(process.ProcessId, out var currentCpuSets, out var readCsError))
                    {
                        outcomes.Add(new TargetOutcome(
                            cpuSetsTarget,
                            null,
                            normalizedCpuSets,
                            null,
                            LedgerStatus.Skipped,
                            readCsError ?? "读取当前 CPU Sets 失败。"));
                    }
                    else
                    {
                        ClearOppositeSide(process.ProcessId, rule, writingMask: false, cpuSetScheduler);

                        var cpuSetsOutcome = ApplyTarget(
                            cpuSetsTarget,
                            plan.Id,
                            source,
                            priority,
                            currentCpuSets ?? string.Empty,
                            normalizedCpuSets,
                            () => cpuSetScheduler.TryApplyCpuSets(process.ProcessId, normalizedCpuSets, out var csErr) ? null : csErr,
                            () => cpuSetScheduler.TryReadCpuSets(process.ProcessId, out var actualCs, out _) ? actualCs ?? string.Empty : null,
                            SameCpuSets,
                            startTicks);

                        outcomes.Add(cpuSetsOutcome);

                        if (cpuSetsOutcome.Status == LedgerStatus.Applied)
                        {
                            WarnCoreParking(plan.Id);
                        }
                    }
                }
            }
        }

        return (outcomes, outcomes.Count == 0 ? "方案没有调度规则。" : null);
    }

    private static string DenialReason(AcquireOutcome outcome) => outcome switch
    {
        AcquireOutcome.DeniedUserOwned => "用户已接管。",
        AcquireOutcome.DeniedLowerPriority => "更高优先级场景持有。",
        _ => "调度目标不可用。",
    };

    private TargetOutcome ApplyTarget(
        string target,
        string planId,
        string source,
        int priority,
        string? current,
        string desired,
        Func<string?> write,
        Func<string?> readBack,
        Func<string, string, bool>? equivalent = null,
        long processStartTicks = 0)
    {
        var acquired = _ledger.Acquire(target, source, priority, current, desired, planId, OwnerFor(source), processStartTicks);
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
            _ledger.Commit(target, desired);
            return new TargetOutcome(target, current, desired, desired, LedgerStatus.Applied, null);
        }

        var writeError = write();
        if (writeError is not null)
        {
            _ledger.Fail(target, writeError);
            return new TargetOutcome(target, current, desired, null, LedgerStatus.Failed, writeError);
        }

        var actual = readBack();
        if (actual is null)
        {
            _ledger.Fail(target, "回读失败。");
            return new TargetOutcome(target, current, desired, null, LedgerStatus.Failed, "回读失败。");
        }

        _ledger.Commit(target, actual, equivalent);
        return Matches(actual, desired, equivalent)
            ? new TargetOutcome(target, current, desired, actual, LedgerStatus.Applied, null)
            : new TargetOutcome(target, current, desired, actual, LedgerStatus.Failed,
                $"回读值 {actual} 与期望 {desired} 不一致。");
    }

    private static bool Matches(string actual, string desired, Func<string, string, bool>? equivalent) =>
        equivalent is null
            ? string.Equals(actual, desired, StringComparison.Ordinal)
            : equivalent(actual, desired);

    private IReadOnlyList<TargetOutcome> Restore(IReadOnlyList<LedgerEntry> entries)
    {
        var outcomes = new List<TargetOutcome>(entries.Count);
        foreach (var entry in entries)
        {
            var (actual, error) = RestoreTarget(entry);

            // 无回读通道的回退：写下去了但确认不了。必须释放所有权，否则条目永久被持有、
            // 方案删不掉、巡检也降不了频；备注留痕，不谎称已核实。
            if (error is null && (IsUnverifiedPowerLimit(entry.Target) || IsWriteOnlyOcTarget(entry.Target)))
            {
                var restoredValue = entry.PreviousValue ?? string.Empty;
                _ledger.MarkRevertedUnverified(entry.Target, restoredValue, UnverifiedRevertNote);
                _log.Info($"回退 {entry.Target}：{UnverifiedRevertNote}");
                outcomes.Add(new TargetOutcome(
                    entry.Target,
                    entry.PreviousValue,
                    entry.DesiredValue,
                    restoredValue,
                    LedgerStatus.Reverted,
                    UnverifiedRevertNote));
                continue;
            }

            var success = error is null && string.Equals(actual, entry.PreviousValue, StringComparison.Ordinal);
            _ledger.MarkReverted(entry.Target, actual ?? string.Empty, success, error);

            if (!success)
            {
                _log.Warn($"回退 {entry.Target} 失败：{error ?? $"回读 {actual}，期望 {entry.PreviousValue}"}");
            }

            outcomes.Add(new TargetOutcome(
                entry.Target,
                entry.PreviousValue,
                entry.DesiredValue,
                actual,
                success ? LedgerStatus.Reverted : LedgerStatus.Applied,
                success ? null : error ?? "回读与前值不一致。"));
        }

        return outcomes;
    }

    private (string? Actual, string? Error) RestoreTarget(LedgerEntry entry)
    {
        // 运行时 OC 除 PBO Scalar 外没有回读通道，写入时也就没有可信前值：
        // 回退无从下手，交给 Restore 释放所有权并记「未确认」，不谎称已恢复。
        if (IsWriteOnlyOcTarget(entry.Target))
        {
            return (null, null);
        }

        if (entry.PreviousValue is null)
        {
            return (null, "缺少前值，无法回退。");
        }

        if (string.Equals(entry.Target, "cpu.intel.voltage", StringComparison.Ordinal))
        {
            if (_intel is null)
            {
                return (null, "未装配 Intel MSR 调校通道。");
            }

            if (!int.TryParse(entry.PreviousValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prevMv))
            {
                return (null, "前值不是整数电压偏移。");
            }

            if (!_intel.TryWriteVoltageOffset(prevMv, out var error))
            {
                return (null, error);
            }

            return _intel.TryRead(out var actual, out _)
                ? (actual.VoltageOffsetMillivolts.ToString(CultureInfo.InvariantCulture), null)
                : (null, "回读失败。");
        }

        if (entry.Target is "cpu.intel.gt" or "cpu.intel.cache")
        {
            if (_intel is null)
            {
                return (null, "未装配 Intel MSR 调校通道。");
            }

            if (!int.TryParse(entry.PreviousValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var planeMv))
            {
                return (null, "前值不是整数电压偏移。");
            }

            // 核显与缓存平面：写回前值后按同一平面回读。
            var plane = entry.Target == "cpu.intel.gt" ? 1 << 8 : 1 << 9;
            if (!_intel.TryWriteVoltagePlane(plane, planeMv, out var planeError))
            {
                return (null, planeError);
            }

            return _intel.TryRead(out var planeState, out _)
                ? ((plane == 1 << 8 ? planeState.GraphicsVoltageOffsetMillivolts : planeState.CacheVoltageOffsetMillivolts)
                    .ToString(CultureInfo.InvariantCulture), null)
                : (null, "回读失败。");
        }

        if (string.Equals(entry.Target, "cpu.intel.turbo", StringComparison.Ordinal))
        {
            if (_intel is null)
            {
                return (null, "未装配 Intel MSR 调校通道。");
            }

            var previousRatios = entry.PreviousValue
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static part => int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ratio) ? ratio : -1)
                .ToArray();

            if (previousRatios.Length == 0 || previousRatios.Any(static ratio => ratio < 0))
            {
                return (null, "睿频前值格式非法。");
            }

            if (!_intel.TryWriteTurboRatios(previousRatios, out var turboError))
            {
                return (null, turboError);
            }

            return _intel.TryRead(out var turboState, out _) && turboState.TurboRatios is { Count: > 0 } actualRatios
                ? (string.Join(",", actualRatios.Select(static r => r.ToString(CultureInfo.InvariantCulture))), null)
                : (null, "回读失败。");
        }

        if (string.Equals(entry.Target, "cpu.oc.pbo", StringComparison.Ordinal))
        {
            if (_tuning is not IAmdOcProvider ocRestore)
            {
                return (null, "当前调校通道不支持运行时 OC。");
            }

            if (!int.TryParse(entry.PreviousValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prevScalar))
            {
                return (null, "PBO Scalar 前值不是整数。");
            }

            if (!ocRestore.TrySetPboScalar(prevScalar, out var scalarError))
            {
                return (null, scalarError);
            }

            return ocRestore.TryReadPboScalar(out var scalarActual, out _)
                ? (scalarActual.ToString(CultureInfo.InvariantCulture), null)
                : (null, "回读失败。");
        }

        if (string.Equals(entry.Target, "cpu.fmax", StringComparison.Ordinal))
        {
            if (_tuning is not IFMaxTuningProvider fmax)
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

            if (_tuning is not ICurveShaperProvider csProvider)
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

            return _tuning.TryWriteOffset(core, milli, out var error)
                ? (ReadCoreOffset(core), null)
                : (null, error);
        }

        if (TryParsePowerLimitTarget(entry.Target, out var limitField))
        {
            if (!int.TryParse(entry.PreviousValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prevLimit))
            {
                return (null, "功耗墙前值未知，无法回退。");
            }

            // TDC/EDC 没有回读通道：写一次基线值就结束，结果由 Restore 按「未确认」记账。
            return IsUnverifiedPowerLimit(entry.Target)
                ? RestoreUnconfirmedPowerLimit(limitField, prevLimit)
                : RestorePowerLimit(limitField, prevLimit);
        }

        if (string.Equals(entry.Target, "power.active", StringComparison.Ordinal))
        {
            if (!Guid.TryParse(entry.PreviousValue, out var scheme))
            {
                return (null, "前值不是方案 GUID。");
            }

            return _power.TrySetActiveScheme(scheme, out var error)
                ? (_power.GetActiveScheme()?.Guid.ToString("D"), null)
                : (null, error);
        }

        if (TryParsePowerTarget(entry.Target, out var schemeId, out var subGroup, out var setting, out var ac))
        {
            if (!uint.TryParse(entry.PreviousValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return (null, "前值不是整数。");
            }

            if (!_power.TryWriteValue(schemeId, subGroup, setting, ac, value, out var error))
            {
                return (null, error);
            }

            return _power.TryReadValue(schemeId, subGroup, setting, ac, out var actual, out _)
                ? (actual.ToString(CultureInfo.InvariantCulture), null)
                : (null, "回读失败。");
        }

        if (TryParseSchedulingTarget(entry.Target, out var pid, out var field))
        {
            // 账本记的是某个具体进程；PID 被复用时回退会写到无关的新进程上。
            if (!ProcessStillAlive(pid, entry.ProcessStartTicks))
            {
                return (null, $"进程 {pid} 已退出或已被复用，跳过回退。");
            }

            if (field == "cpusets")
            {
                if (_scheduler is not IProcessCpuSetScheduler cpuSetScheduler)
                {
                    return (null, "当前调度器不支持 CPU Sets 回退。");
                }

                if (!cpuSetScheduler.TryApplyCpuSets(pid, entry.PreviousValue, out var csError))
                {
                    return (null, csError);
                }

                return cpuSetScheduler.TryReadCpuSets(pid, out var actualCs, out _)
                    ? (actualCs ?? string.Empty, null)
                    : (null, "回读失败。");
            }

            var mask = field == "affinity" ? entry.PreviousValue : null;
            var priority = field == "priority" ? entry.PreviousValue : null;
            if (!_scheduler.TryApply(pid, mask, priority, out var error))
            {
                return (null, error);
            }

            if (!_scheduler.TryRead(pid, out var actualMask, out var actualPriority, out _))
            {
                return (null, "回读失败。");
            }

            return (field == "affinity" ? actualMask : actualPriority, null);
        }

        return (null, "未知目标类型。");
    }

    private string? ReadTarget(string target, IReadOnlyList<CoreOffset>? offsets)
    {
        if (string.Equals(target, "cpu.intel.voltage", StringComparison.Ordinal))
        {
            return _intel is not null && _intel.TryRead(out var actual, out _)
                ? actual.VoltageOffsetMillivolts.ToString(CultureInfo.InvariantCulture)
                : null;
        }

        if (string.Equals(target, "cpu.fmax", StringComparison.Ordinal))
        {
            return _tuning is IFMaxTuningProvider fmax && fmax.TryReadFMax(out var actual, out _)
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
            return _tuning is ICurveShaperProvider csProvider
                   && csProvider.TryProbeCurveShaper(out var csValues, out _)
                ? FormatCurveShaperTriple(csValues, csTier)
                : null;
        }

        if (TryParsePowerLimitTarget(target, out var limitField))
        {
            if (_powerLimits is null || !_powerLimits.TryReadCurrentPowerLimits(out var current, out _))
            {
                return null;
            }

            // TDC/EDC 没有 PM 表读数：读不到不是「没有上限」，返回 null 让漂移核对跳过。
            return limitField switch
            {
                "fast" => FormatInt(current.FastWatts),
                "slow" => FormatInt(current.SlowWatts),
                _ => null,
            };
        }

        if (string.Equals(target, "power.active", StringComparison.Ordinal))
        {
            return _power.GetActiveScheme()?.Guid.ToString("D");
        }

        if (TryParsePowerTarget(target, out var scheme, out var subGroup, out var setting, out var ac))
        {
            return _power.TryReadValue(scheme, subGroup, setting, ac, out var value, out _)
                ? value.ToString(CultureInfo.InvariantCulture)
                : null;
        }

        return null;
    }

    private string? ReadCoreOffset(int core)
    {
        if (!_tuning.TryReadOffsets(out var offsets, out _))
        {
            return null;
        }

        var match = offsets.FirstOrDefault(offset => offset.Core == core);
        return match is null ? null : match.Offset.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Curve Shaper 单个频段的账本格式 "低,中,高"，写入/回读/核对三处必须一致。</summary>
    private static string FormatCurveShaperTriple(CurveShaperValues values, int tier) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{values[tier, 0]},{values[tier, 1]},{values[tier, 2]}");

    private Plan FindPlan(string planId) =>
        _store.Current.Plans.FirstOrDefault(plan => string.Equals(plan.Id, planId, StringComparison.Ordinal))
        ?? throw new CoreException(ErrorCodes.PlanNotFound, $"方案 {planId} 不存在。");

    private bool PersistsAcrossReboot(Plan plan) => plan switch
    {
        // SMU DPTC 功耗墙是会话级：重启由固件恢复，不能对外宣称「重启后仍生效」。
        CpuTuningPlan cpu when cpu.PowerLimits is not null => false,
        CpuTuningPlan cpu when cpu.IntelVoltageOffsetMillivolts is not null
                               && !CurveOptimizerConfig.HasAnyCo(cpu)
                               && cpu.FMaxLimitMhz is null
            => _intel?.Query().PersistsAcrossReboot ?? false,
        CpuTuningPlan cpu when cpu.IntelVoltageOffsetMillivolts is not null
            => _tuning.Query().PersistsAcrossReboot && (_intel?.Query().PersistsAcrossReboot ?? false),
        CpuTuningPlan => _tuning.Query().PersistsAcrossReboot,
        _ => true,
    };

    private static OwnerKind OwnerFor(string source) =>
        source.StartsWith("scene:", StringComparison.Ordinal) ? OwnerKind.Scene : OwnerKind.Plan;

    private bool HasAppliedEntries(string planId) =>
        _ledger.Entries.Any(entry =>
            string.Equals(entry.PlanId, planId, StringComparison.Ordinal)
            && StateLedger.IsHeld(entry));

    private static PlanApplyState Summarize(IReadOnlyList<TargetOutcome> targets, string? error)
    {
        if (targets.Count == 0)
        {
            return error is null ? PlanApplyState.NotApplied : PlanApplyState.Failed;
        }

        if (targets.All(static target => target.Status == LedgerStatus.Skipped))
        {
            return PlanApplyState.NotApplied;
        }

        var applied = targets.Count(static target => target.Status == LedgerStatus.Applied);
        if (applied == 0)
        {
            // 没有失败、但有「写入了却无法确认」的项时不能判失败：结果未知是独立状态。
            return targets.Any(static target => target.Status == LedgerStatus.Failed)
                ? PlanApplyState.Failed
                : targets.Any(static target => target.Status == LedgerStatus.Unknown)
                    ? PlanApplyState.Unknown
                    : PlanApplyState.Failed;
        }

        return applied == targets.Count && error is null ? PlanApplyState.Applied : PlanApplyState.Partial;
    }

    private static string Describe(PlanApplyState state, IReadOnlyList<TargetOutcome> targets)
    {
        var applied = targets.Count(static target => target.Status == LedgerStatus.Applied);
        var failed = targets.Count(static target => target.Status == LedgerStatus.Failed);
        var skipped = targets.Count(static target => target.Status == LedgerStatus.Skipped);
        var unknown = targets.Count(static target => target.Status == LedgerStatus.Unknown);
        return state switch
        {
            PlanApplyState.Applied => $"已应用 {applied} 项。",
            PlanApplyState.Partial => $"部分生效：成功 {applied}，失败 {failed}，跳过 {skipped}，结果未知 {unknown}。",
            PlanApplyState.Failed => $"未生效：失败 {failed}。",
            PlanApplyState.Unknown => $"结果未知：{unknown} 项无回读通道，无法确认是否生效。",
            _ => $"未应用：跳过 {skipped}。",
        };
    }

    private static TargetOutcome InvalidTarget(string target, string reason) =>
        new(target, null, null, null, LedgerStatus.Skipped, reason);

    private TargetOutcome OutcomeFromLedger(string target)
    {
        var entry = _ledger.Get(target);
        return entry is null
            ? InvalidTarget(target, "账本缺少记录。")
            : new TargetOutcome(target, entry.PreviousValue, entry.DesiredValue, entry.ActualValue, entry.Status, entry.Failure);
    }

    private static string TargetName(Guid scheme, Guid subGroup, Guid setting, bool ac) =>
        $"power.setting.{scheme:D}.{subGroup:D}.{setting:D}.{(ac ? "ac" : "dc")}";

    private static bool TryParsePowerTarget(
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

    /// <summary>回读值与期望值按数值比较：写入方可能返回不同位宽的十六进制文本。</summary>
    private static bool SameMask(string? actual, string? desired) =>
        TryParseHexMask(actual, out var a) && TryParseHexMask(desired, out var d) && a == d;

    private static bool TryParseHexMask(string? text, out ulong value)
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

    private static bool TryParseSchedulingTarget(string target, out int processId, out string field)
    {
        processId = 0;
        field = string.Empty;

        if (!target.StartsWith("sched.", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = target["sched.".Length..].Split('.');
        return parts.Length == 2
               && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out processId)
               && (field = parts[1]) is "affinity" or "priority" or "cpusets";
    }

    /// <summary>同 PID 的新进程不是账本记录的那个：旧条目直接丢弃，既不复用前值也不回退到新进程。</summary>
    private void DropStaleSchedulingEntries(int processId, long liveTicks)
    {
        if (liveTicks == 0)
        {
            return;
        }

        foreach (var entry in _ledger.Entries.ToArray())
        {
            if (TryParseSchedulingTarget(entry.Target, out var pid, out _)
                && pid == processId
                && entry.ProcessStartTicks != 0
                && entry.ProcessStartTicks != liveTicks)
            {
                _ledger.Remove(entry.Target);
            }
        }
    }

    /// <summary>进程创建时间只在需要记账时单查，不对整表逐个开句柄。</summary>
    private long StartTicksOf(ProcessTarget process) =>
        process.StartedAtTicks != 0
            ? process.StartedAtTicks
            : (_scheduler.TryGetStartTicks(process.ProcessId, out var ticks) ? ticks : 0);

    /// <summary>账本记录的是某个具体进程：PID 被复用后不能再算作同一目标。</summary>
    private bool ProcessStillAlive(int processId, long recordedTicks) =>
        _scheduler.TryGetStartTicks(processId, out var liveTicks)
        && (recordedTicks == 0 || liveTicks == recordedTicks);

    private Task PersistAsync(Plan updated, CancellationToken ct) =>
        _store.UpdateAsync(
            document => document with
            {
                Plans = document.Plans.Select(plan => plan.Id == updated.Id ? updated : plan).ToArray(),
                Ledger = [.. _ledger.Entries],
                PowerLimitBaseline = _powerBaseline,
            },
            ct);

    private Task PersistPlanAsync(Plan updated, CancellationToken ct) =>
        _store.UpdateAsync(
            document => document with
            {
                Plans = document.Plans.Select(plan => plan.Id == updated.Id ? updated : plan).ToArray(),
            },
            ct);

    private Task PersistLedgerAsync(CancellationToken ct) =>
        _store.UpdateAsync(
            document => document with { Ledger = [.. _ledger.Entries], PowerLimitBaseline = _powerBaseline },
            ct);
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

/// <summary>系统恢复后的核对结果：确认、重写、用户接管与无法确认分别计数。</summary>
public sealed record ResumeReconcileResult(
    int Verified,
    int Reapplied,
    int TakenOver,
    int Unknown,
    IReadOnlyList<string> Details);
