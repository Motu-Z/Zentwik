using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Model;
using Zentwik.Contracts.Protocol;
using Zentwik.Core.Diagnostics;
using Zentwik.Core.State;
using Zentwik.Platform;

namespace Zentwik.Core.Plans;

/// <summary>
/// 方案与硬件的唯一入口：应用、回退、直写、调度、功耗墙、恢复核对。
///
/// 旧版这里是六个互相调用的协调类（PlanCoordinator / PlanApplier / PlanContext /
/// TargetWriter / DirectHardwareWriter / PowerLimitBaselineStore）加一套跨来源所有权仲裁。
/// 现在只有一个类、四个文件：没有「谁优先级更高」，只有「谁最后写」。
/// 硬件写入全部经过 <see cref="ApplyTarget"/>，它负责读基线、写、回读、记账。
/// </summary>
public sealed partial class PlanService
{
    private readonly StateStore _store;
    private readonly ICpuTuningProvider _tuning;
    private readonly IIntelTuningProvider? _intel;
    private readonly IPowerPolicyService _power;
    private readonly IProcessScheduler _scheduler;
    private readonly DiagnosticLog _log;
    private readonly AppliedState _ledger;
    private readonly PidBindingStore _bindings = new();
    private readonly SchedulingRetryLedger _retry;
    private readonly IPowerStatus? _powerStatus;
    private readonly IPowerLimitProvider? _powerLimitProvider;
    private readonly Func<bool>? _powerLimitsEnabled;
    private readonly IBootInfo? _boot;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SchedulingEnforcer _scheduling;

    // 上次漂移检查的时刻（Environment.TickCount64），让轮询方按自己的节奏调用而不必各自计时。
    private long _driftCheckedAt = long.MinValue / 2;

    public PlanService(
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
        _tuning = tuning;
        _intel = intel;
        _power = power;
        _scheduler = scheduler;
        _log = log;
        _ledger = AppliedState.Restore(store.Current.Ledger);
        _retry = new SchedulingRetryLedger(clock ?? TimeProvider.System);
        _powerStatus = powerStatus;
        _powerLimitProvider = powerLimits;
        _powerLimitsEnabled = powerLimitsEnabled;
        _boot = boot;
        _baseline = store.Current.PowerLimitBaseline;
        _scheduling = new SchedulingEnforcer(store, scheduler, _bindings, _retry, log, power, powerStatus);
    }

    public AppliedState Ledger => _ledger;

    /// <summary>进程调度接管项（内存态）。语义与账本不同：进程退出即丢弃，不跨重启。</summary>
    public IReadOnlyList<PidBinding> Bindings => _bindings.Entries;

    /// <summary>接管表本身，供只读查询（进程列表）使用。</summary>
    public PidBindingStore BindingStore => _bindings;

    /// <summary>账本里是否还有需要维持的记录。为空表示当前没有要守住的状态，持续轮询可以降频。</summary>
    public bool HasHeldEntries
    {
        get
        {
            foreach (var entry in _ledger.Entries)
            {
                if (AppliedState.IsHeld(entry))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public IReadOnlyList<LedgerEntry> Entries =>
        [.. _ledger.Entries.OrderBy(static entry => entry.Target, StringComparer.Ordinal)];

    // ==================== 应用 ====================

    public Task<PlanApplyOutcome> ApplyAsync(
        string planId,
        string source,
        CancellationToken ct = default,
        bool allowRaise = false) =>
        ApplyCoreAsync(planId, source, allowRaise, stripPowerLimits: false, ct);

    /// <summary>
    /// 开机静默重放一个方案。与 <see cref="ApplyAsync"/> 的唯一差别是剥掉功耗墙：
    /// 功耗墙是会话级、固件重启已复位，静默把墙拉上去没有依据，也没有人能当场确认。
    /// </summary>
    public Task<PlanApplyOutcome> ApplyBootTuningAsync(string planId, CancellationToken ct = default) =>
        ApplyCoreAsync(planId, $"plan:{planId}", allowRaise: false, stripPowerLimits: true, ct);

    private async Task<PlanApplyOutcome> ApplyCoreAsync(
        string planId,
        string source,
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
                var raise = CheckPowerLimitRaise(requestedLimits);
                if (!raise.Allowed)
                {
                    throw new CoreException(ErrorCodes.PowerLimitRaiseConfirm, raise.Reason ?? "拉高电流墙需要显式确认。");
                }
            }

            var (targets, error) = ApplyPlan(effective, source, allowRaise);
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

            await PersistPlanAsync(updated, ct).ConfigureAwait(false);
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
                .Where(static entry => AppliedState.IsHeld(entry) && entry.Restorable)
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
            var entries = _ledger.RevertCandidates(source);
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

    // ==================== 恢复与漂移 ====================

    /// <summary>
    /// 系统恢复后核对 CPU 相关目标：实际值等于期望值记为确认，退回前值视为失效并按期望重写，
    /// 既不是期望值也不是前值视为外部改动（只更新实际值并留痕，不覆盖）。
    /// </summary>
    public async Task<ResumeReconcileResult> ReconcileAfterResumeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var candidates = _ledger.Entries
                .Where(static entry => AppliedState.IsHeld(entry) && IsResumeTarget(entry.Target))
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

                _ledger.MarkDrifted(entry.Target, actual);
                takenOver++;
                details.Add($"{entry.Target}: 实际 {actual}，与方案值不一致");
            }

            await PersistLedgerAsync(ct).ConfigureAwait(false);
            _log.Info($"恢复核对：确认 {verified}，重写 {reapplied}，外部改动 {takenOver}，未知 {unknown}。");
            return new ResumeReconcileResult(verified, reapplied, takenOver, unknown, details);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 核对账本记录的实际值与期望值，发现外部改动就更新实际值并留下说明，供界面提示不一致。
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
                .Where(static entry => entry.Status == LedgerStatus.Applied && entry.DesiredValue is not null)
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

            var drifted = new List<string>();
            foreach (var entry in candidates)
            {
                var actual = ReadTarget(entry.Target, offsets);
                if (actual is null || string.Equals(actual, entry.ActualValue, StringComparison.Ordinal))
                {
                    continue;
                }

                _ledger.MarkDrifted(entry.Target, actual);
                drifted.Add(entry.Target);
                _log.Warn($"检测到外部改动：{entry.Target} 方案值 {entry.DesiredValue}，实际 {actual}。");
            }

            if (drifted.Count > 0)
            {
                await PersistLedgerAsync(ct).ConfigureAwait(false);
            }

            return drifted;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ==================== 调度 ====================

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

    // ==================== 直写硬件 ====================

    public async Task<CoWriteResultDto> WriteCoOnceAsync(CoWriteRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await WriteCoCoreAsync(request, ct).ConfigureAwait(false);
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
            return await WriteFMaxCoreAsync(mhz, ct).ConfigureAwait(false);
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
            return await WriteIntelCoreAsync(request, ct).ConfigureAwait(false);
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
            return await WriteOcCoreAsync(request, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 安全清零：把 CO 与 FMax 写回 0（不是写回「上次的值」）。
    /// 用户说「清零」时想要的是出厂默认，不是「回到我上一套方案」。
    /// </summary>
    public async Task<ResetTuningResultDto> ResetTuningAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var details = new List<string>();
            var ok = true;

            if (_tuning.TryReadOffsets(out var offsets, out var readError))
            {
                foreach (var core in offsets)
                {
                    if (core.Offset == 0)
                    {
                        continue;
                    }

                    if (!_tuning.TryWriteOffset(core.Core, 0, out var writeError))
                    {
                        ok = false;
                        details.Add($"核 {core.Core} 清零失败：{writeError}");
                    }
                }

                if (_tuning.TryReadOffsets(out var after, out _))
                {
                    foreach (var core in after.Where(static item => item.Offset != 0))
                    {
                        ok = false;
                        details.Add($"核 {core.Core} 回读仍为 {core.Offset}");
                    }
                }
            }
            else if (readError is not null)
            {
                details.Add($"读取 CO 失败：{readError}");
            }

            if (_tuning is IFMaxTuningProvider fmax)
            {
                // SMU 没有「恢复默认 Boost Limit」的消息，0 也不是合法值（提供者会直接拒绝）。
                // 能还原的只有本工具写之前读到的那份基线 —— 它就在账本里。
                var baselineText = _ledger.Entries
                    .FirstOrDefault(static entry => string.Equals(entry.Target, "cpu.fmax", StringComparison.Ordinal))
                    ?.PreviousValue;

                if (baselineText is not null
                    && int.TryParse(baselineText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var baselineMhz)
                    && baselineMhz > 0)
                {
                    if (fmax.TryWriteFMax(baselineMhz, out var fmaxError) != FMaxWriteResult.Applied)
                    {
                        ok = false;
                        details.Add($"FMax 还原到 {baselineMhz} MHz 失败：{fmaxError}");
                    }
                }
                else
                {
                    details.Add("FMax 未下发：账本里没有可还原的基线，固件也不接受 0，只清除本工具记录的 FMax 目标。");
                }
            }

            // 清零后账本里的 CO/FMax 记录不再代表硬件状态，直接丢掉；
            // 留着会让下次「回退」把 0 当成用户改过的值写回去。
            foreach (var entry in _ledger.Entries
                         .Where(static entry => entry.Target.StartsWith("cpu.co.", StringComparison.Ordinal)
                                                || string.Equals(entry.Target, "cpu.fmax", StringComparison.Ordinal))
                         .Select(static entry => entry.Target)
                         .ToArray())
            {
                _ledger.Remove(entry);
            }

            await PersistLedgerAsync(ct).ConfigureAwait(false);
            _log.Info(ok ? "硬件调校已清零（CO=0、FMax=0）。" : $"硬件清零未全部成功：{string.Join("；", details)}");
            return new ResetTuningResultDto(ok, details);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ==================== 杂项 ====================

    /// <summary>清掉账本里的一条直写记录（用户在界面上「释放」某项）。</summary>
    public async Task<bool> ReleaseTakeoverAsync(string target, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ledger.Remove(target))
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

    /// <summary>清空配置与状态：方案、场景、账本、掩码、功耗墙基线全部丢弃，设置保留。</summary>
    public async Task ResetStateAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var entry in _ledger.Entries.Select(static entry => entry.Target).ToArray())
            {
                _ledger.Remove(entry);
            }

            _bindings.Retain(new HashSet<int>());
            _baseline = null;

            await _store.UpdateAsync(
                document => document with
                {
                    Plans = [],
                    Scenes = [],
                    Ledger = [],
                    Masks = [],
                    PowerLimitBaseline = null,
                },
                ct).ConfigureAwait(false);

            _log.Warn("已清空配置与状态（方案、场景、账本、掩码、功耗墙基线）。");
        }
        finally
        {
            _gate.Release();
        }
    }

    private IReadOnlyList<TargetOutcome> Restore(IReadOnlyList<LedgerEntry> entries)
    {
        var outcomes = new List<TargetOutcome>(entries.Count);
        foreach (var entry in entries)
        {
            var (actual, error) = RestoreTarget(entry);

            // 无回读通道的回退：写下去了但确认不了。必须释放，否则条目永久被持有、
            // 方案删不掉、巡检也降不了频；备注留痕，不谎称已核实。
            if (error is null && IsUnverifiedPowerLimit(entry.Target))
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
            => _intel?.Query().PersistsAcrossReboot ?? false,
        CpuTuningPlan cpu when cpu.IntelVoltageOffsetMillivolts is not null
            => _tuning.Query().PersistsAcrossReboot && (_intel?.Query().PersistsAcrossReboot ?? false),
        CpuTuningPlan => _tuning.Query().PersistsAcrossReboot,
        _ => true,
    };

    private bool HasAppliedEntries(string planId) =>
        _ledger.Entries.Any(entry =>
            string.Equals(entry.PlanId, planId, StringComparison.Ordinal)
            && AppliedState.IsHeld(entry));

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

    private Task PersistPlanAsync(Plan updated, CancellationToken ct) =>
        _store.UpdateAsync(
            document => document with
            {
                Plans = document.Plans.Select(plan => plan.Id == updated.Id ? updated : plan).ToArray(),
                Ledger = [.. _ledger.Entries],
                PowerLimitBaseline = RawPowerBaseline,
            },
            ct);

    private Task PersistLedgerAsync(CancellationToken ct) =>
        _store.UpdateAsync(
            document => document with { Ledger = [.. _ledger.Entries], PowerLimitBaseline = RawPowerBaseline },
            ct);
}

/// <summary>一个设备目标的写入结果。Previous/Desired/Actual 都是账本里的原始文本。</summary>
public sealed record TargetOutcome(
    string Target,
    string? Previous,
    string? Desired,
    string? Actual,
    LedgerStatus Status,
    string? Failure);

/// <summary>方案应用结果。Targets 逐项说明每个设备目标写没写、回读到什么。</summary>
public sealed record PlanApplyOutcome(
    Plan Plan,
    PlanApplyState State,
    IReadOnlyList<TargetOutcome> Targets,
    string? Error);

/// <summary>系统恢复后的核对结果：确认、重写、外部改动与无法确认分别计数。</summary>
public sealed record ResumeReconcileResult(
    int Verified,
    int Reapplied,
    int TakenOver,
    int Unknown,
    IReadOnlyList<string> Details);

