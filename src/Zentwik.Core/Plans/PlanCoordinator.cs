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
/// 方案门面：对上层暴露一个入口、一把锁；应用/直写/调度/功耗墙分别由
/// <see cref="PlanApplier"/>、<see cref="DirectHardwareWriter"/>、<see cref="SchedulingEnforcer"/>、
/// <see cref="PowerLimitBaselineStore"/> 承担。所有公开方法都在持有 <c>_gate</c> 时调用部件，
/// 部件自身不再加锁。
/// </summary>
public sealed class PlanCoordinator
{
    private static readonly TimeSpan BootTolerance = TimeSpan.FromMinutes(2);

    /// <summary>无回读通道的回退只能这样表述：写下去了，但确认不了。</summary>
    private const string UnverifiedRevertNote = "已写回基线值，但该项无回读通道，无法确认生效。";

    private readonly PlanContext _ctx;
    private readonly StateStore _store;
    private readonly StateLedger _ledger;
    private readonly DiagnosticLog _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly PowerLimitBaselineStore _powerLimits;
    private readonly TargetWriter _writer;
    private readonly PlanApplier _applier;
    private readonly DirectHardwareWriter _direct;
    private readonly SchedulingEnforcer _scheduling;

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
        _log = log;
        _ledger = StateLedger.Restore(store.Current.Ledger);
        _ctx = new PlanContext(
            store,
            tuning,
            intel,
            power,
            scheduler,
            log,
            _ledger,
            new PidBindingStore(),
            new SchedulingRetryLedger(clock ?? TimeProvider.System),
            powerStatus,
            powerLimits,
            powerLimitsEnabled,
            boot);

        _powerLimits = new PowerLimitBaselineStore(_ctx);
        _writer = new TargetWriter(_ctx, _powerLimits);
        _scheduling = new SchedulingEnforcer(_ctx);
        _applier = new PlanApplier(_ctx, _writer, _powerLimits, _scheduling);
        _direct = new DirectHardwareWriter(_ctx, _writer);
    }

    public StateLedger Ledger => _ledger;

    /// <summary>进程调度接管项（内存态）。语义与账本不同：进程退出即丢弃，不跨重启。</summary>
    public IReadOnlyList<PidBinding> Bindings => _scheduling.Bindings.Entries;

    /// <summary>接管表本身，供只读查询（进程列表）使用。</summary>
    public PidBindingStore BindingStore => _scheduling.Bindings;

    /// <summary>当前有效的 TDC/EDC 影子基线（请求值）；跨开机周期或未声明时为 null。</summary>
    public PowerLimitBaseline? PowerBaseline => _powerLimits.Current;

    /// <summary>账本里是否还有需要维持的记录。为空表示当前没有要守住的状态，持续轮询可以降频。</summary>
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

    public Task<PlanApplyOutcome> ApplyAsync(
        string planId,
        string source,
        int priority,
        CancellationToken ct = default,
        bool allowRaise = false) =>
        ApplyCoreAsync(planId, source, priority, allowRaise, stripPowerLimits: false, ct);

    /// <summary>
    /// 开机静默重放一个方案。与 <see cref="ApplyAsync"/> 的唯一差别是剥掉功耗墙：
    /// 功耗墙是会话级、固件重启已复位，静默把墙拉上去没有依据，也没有人能当场确认。
    /// </summary>
    public Task<PlanApplyOutcome> ApplyBootTuningAsync(string planId, CancellationToken ct = default) =>
        ApplyCoreAsync(planId, $"plan:{planId}", int.MaxValue - 1, allowRaise: false, stripPowerLimits: true, ct);

    private async Task<PlanApplyOutcome> ApplyCoreAsync(
        string planId,
        string source,
        int priority,
        bool allowRaise,
        bool stripPowerLimits,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var plan = FindPlan(planId);
            var effective = stripPowerLimits && plan is CpuTuningPlan { PowerLimits: not null } cpu
                ? cpu with { PowerLimits = null }
                : plan;

            // 显式入口（plans.apply）被拦就整条拒绝；场景触发不能弹窗，改由计划内逐项记 Skipped。
            if (!stripPowerLimits
                && effective is CpuTuningPlan { PowerLimits: { } requestedLimits }
                && !allowRaise
                && !source.StartsWith("scene:", StringComparison.Ordinal))
            {
                var raise = _powerLimits.CheckRaise(requestedLimits);
                if (!raise.Allowed)
                {
                    throw new CoreException(ErrorCodes.PowerLimitRaiseConfirm, raise.Reason ?? "拉高电流墙需要显式确认。");
                }
            }

            var (targets, error) = _applier.Apply(effective, source, priority, allowRaise);
            var state = Summarize(targets, error);

            // 只更新 LastApply，方案内容仍按磁盘上那份落盘：重放用的是剥过的副本。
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

            var outcomes = Restore(entries).ToList();
            outcomes.AddRange(_scheduling.RevertPlan(planId));
            await PersistLedgerAsync(ct).ConfigureAwait(false);

            var plan = _store.Current.Plans.FirstOrDefault(p => p.Id == planId);
            if (plan is not null)
            {
                var remaining = HasAppliedEntries(planId) || _scheduling.HasClaims(planId);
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
            var outcomes = Restore(entries).ToList();
            outcomes.AddRange(_scheduling.RevertSource(source));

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
                .Where(static entry => StateLedger.IsHeld(entry) && TargetWriter.IsResumeTarget(entry.Target))
                .ToArray();

            if (candidates.Length == 0)
            {
                return new ResumeReconcileResult(0, 0, 0, 0, []);
            }

            IReadOnlyList<CoreOffset>? offsets = null;
            if (candidates.Any(static entry => entry.Target.StartsWith("cpu.co.", StringComparison.Ordinal)))
            {
                _ctx.Tuning.TryReadOffsets(out var read, out _);
                offsets = read;
            }

            var verified = 0;
            var reapplied = 0;
            var takenOver = 0;
            var unknown = 0;
            var details = new List<string>();

            foreach (var entry in candidates)
            {
                var equivalent = TargetWriter.EquivalentFor(entry.Target);

                // TDC/EDC 没有回读通道：核对只能记未知，不能判失败。
                // 显式挡在这里，避免将来 Read 返回影子值时悄悄走到「重写失败」。
                if (PowerLimitBaselineStore.IsUnverified(entry.Target))
                {
                    _ledger.MarkUnknown(entry.Target, "该通道无回读，无法核对是否仍然生效。");
                    unknown++;
                    details.Add($"{entry.Target}: 无回读通道，未核对");
                    continue;
                }

                var actual = _writer.Read(entry.Target, offsets);
                if (actual is null)
                {
                    _ledger.MarkUnknown(entry.Target, "系统恢复后无法读取实际值。");
                    unknown++;
                    details.Add($"{entry.Target}: 无法读取");
                    continue;
                }

                if (entry.DesiredValue is { } desired && TargetWriter.Matches(actual, desired, equivalent))
                {
                    _ledger.Commit(entry.Target, actual, equivalent);
                    verified++;
                    continue;
                }

                if (entry.Restorable
                    && entry.PreviousValue is { } previous
                    && string.Equals(actual, previous, StringComparison.Ordinal))
                {
                    var (restored, error) = _writer.Reapply(entry.Target, entry.DesiredValue!);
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

    /// <summary>
    /// 核对账本记录的实际值与期望值，发现外部改动即标记为用户接管。
    /// </summary>
    /// <param name="minInterval">
    /// 最小检查间隔。传入正数时节流，未到期直接返回；<c>null</c> 表示每次调用都检查。
    /// 轮询方应传入间隔：核对 CPU 偏移要逐核读固件，一笔账本就会触发全部核心读取。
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
                if (!_ctx.Tuning.TryReadOffsets(out var read, out _))
                {
                    return [];
                }

                offsets = read;
            }

            var taken = new List<string>();
            foreach (var entry in candidates)
            {
                var actual = _writer.Read(entry.Target, offsets);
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
            await _scheduling.EnforceAsync(activeSceneId, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ProcessApplyResultDto> ApplyProcessOnceAsync(
        ProcessApplyRequest request,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _scheduling.ApplyProcessOnce(request);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CoWriteResultDto> WriteCoOnceAsync(CoWriteRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _direct.WriteCoOnceAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<FMaxWriteResultDto> WriteFMaxOnceAsync(int mhz, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _direct.WriteFMaxOnceAsync(mhz, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IntelWriteResultDto> WriteIntelOnceAsync(IntelWriteRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _direct.WriteIntelOnceAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OcWriteResultDto> WriteOcOnceAsync(OcWriteRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _direct.WriteOcOnceAsync(request, ct).ConfigureAwait(false);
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
            return await _powerLimits.DeclareAsync(tdcAmps, edcAmps, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 启动时清理上一开机周期的影子基线。必须在场景恢复之前调用：恢复会覆写 LastBootTimeUtc，
    /// 之后再比对就永远相等。
    /// </summary>
    public async Task<bool> ClearStalePowerBaselineAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _powerLimits.ClearStaleAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public PowerLimitRaiseCheck CheckPowerLimitRaise(PowerLimitRequest limits) => _powerLimits.CheckRaise(limits);

    private IReadOnlyList<TargetOutcome> Restore(IReadOnlyList<LedgerEntry> entries)
    {
        var outcomes = new List<TargetOutcome>(entries.Count);
        foreach (var entry in entries)
        {
            var (actual, error) = _writer.Restore(entry);

            // 无回读通道的回退：写下去了但确认不了。必须释放所有权，否则条目永久被持有、
            // 方案删不掉、巡检也降不了频；备注留痕，不谎称已核实。
            if (error is null && PowerLimitBaselineStore.IsUnverified(entry.Target))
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
            => _ctx.Intel?.Query().PersistsAcrossReboot ?? false,
        CpuTuningPlan cpu when cpu.IntelVoltageOffsetMillivolts is not null
            => _ctx.Tuning.Query().PersistsAcrossReboot && (_ctx.Intel?.Query().PersistsAcrossReboot ?? false),
        CpuTuningPlan => _ctx.Tuning.Query().PersistsAcrossReboot,
        _ => true,
    };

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

    private Task PersistAsync(Plan updated, CancellationToken ct) =>
        _store.UpdateAsync(
            document => document with
            {
                Plans = document.Plans.Select(plan => plan.Id == updated.Id ? updated : plan).ToArray(),
                Ledger = [.. _ledger.Entries],
                PowerLimitBaseline = _powerLimits.Raw,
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
            document => document with { Ledger = [.. _ledger.Entries], PowerLimitBaseline = _powerLimits.Raw },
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
