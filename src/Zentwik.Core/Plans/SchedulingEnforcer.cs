using System.Diagnostics;
using System.Globalization;
using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Protocol;
using Zentwik.Domain.Ownership;
using Zentwik.Domain.Plans;
using Zentwik.Platform;

namespace Zentwik.Core.Plans;

/// <summary>
/// 进程调度的下发与持续维持。接管记录只在内存里（<see cref="PidBindingStore"/>），
/// 严格按旧版两态语义：进程活着就维持、退出就丢弃、规则删除或禁用才解绑。
/// </summary>
internal sealed class SchedulingEnforcer(PlanContext ctx)
{
    private enum ClaimAction
    {
        Write,
        Applied,
        Denied,
    }

    private static readonly TimeSpan EnforceBudget = TimeSpan.FromMilliseconds(200);

    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private readonly Lock _budgetGate = new();
    private DateTime _lastBudgetWarnAt = DateTime.MinValue;

    private long _parkingTick = long.MinValue / 2;
    private int? _parkingValue;

    public PidBindingStore Bindings => ctx.Bindings;

    /// <summary>一轮持续维持：清理失效接管项、对活跃规则重施加、丢弃已退出进程。</summary>
    public Task EnforceAsync(string? activeSceneId, CancellationToken ct)
    {
        // 只计实际执行时间，不含等锁：等锁取决于调用方，不反映这一轮的成本。
        var started = Stopwatch.GetTimestamp();
        var live = new HashSet<int>();
        var activePlans = ActivePlans(activeSceneId);

        // 1. 配置变更对账：活跃来源的规则被删改或禁用后，回退并解绑它遗留的接管项。
        var activeSources = activePlans.Select(static p => p.Source).ToHashSet(StringComparer.Ordinal);
        var desired = DesiredClaims(activePlans, live);

        foreach (var (pid, field, claim) in ctx.Bindings.AllClaims.ToArray())
        {
            if (claim.Owner is not (OwnerKind.Scene or OwnerKind.Plan)
                || claim.Status != LedgerStatus.Applied
                || !activeSources.Contains(claim.Source)
                || desired.Contains((claim.Source, pid, field)))
            {
                continue;
            }

            RevertClaim(pid, field, claim);
            ctx.Bindings.Remove(pid, field);
        }

        // 2. 仅对 Enforce == true 的规则执行新进程绑定与漂移重施加。
        var cpuSetScheduler = ctx.Scheduler as IProcessCpuSetScheduler;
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

                foreach (var process in ctx.Scheduler.Find(rule.ProcessMatch))
                {
                    var pid = process.ProcessId;
                    live.Add(pid);
                    ctx.Bindings.Touch(pid, StartTicksOf(process));

                    if (!ctx.Scheduler.TryRead(pid, out var currentMask, out var currentPriority, out _))
                    {
                        continue;
                    }

                    if (Prepare(pid, BindingField.Affinity, source, priority, schedPlan.Id, currentMask, rule.CpuMask) == ClaimAction.Write)
                    {
                        ClearOppositeSide(pid, rule, writingMask: true, cpuSetScheduler);
                        ApplyMask(pid, rule.CpuMask!);
                    }

                    if (Prepare(pid, BindingField.Priority, source, priority, schedPlan.Id, currentPriority, rule.Priority) == ClaimAction.Write)
                    {
                        ApplyPriority(pid, rule.Priority!);
                    }

                    if (normalizedCpuSets is not null
                        && cpuSetScheduler is not null
                        && cpuSetScheduler.TryReadCpuSets(pid, out var currentCpuSets, out _)
                        && Prepare(pid, BindingField.CpuSets, source, priority, schedPlan.Id, currentCpuSets ?? string.Empty, normalizedCpuSets) == ClaimAction.Write)
                    {
                        ClearOppositeSide(pid, rule, writingMask: false, cpuSetScheduler);
                        ApplyCpuSets(pid, normalizedCpuSets, schedPlan.Id, cpuSetScheduler);
                    }
                }
            }
        }

        // 两态：本轮没枚举到的进程已经退出，接管项直接丢弃，不探测、不回退。
        ctx.Bindings.Retain(live);
        ObserveEnforceDuration(started);
        return Task.CompletedTask;
    }

    /// <summary>方案应用：立即下发一次并记账，后续由 <see cref="EnforceAsync"/> 维持。</summary>
    public IReadOnlyList<TargetOutcome> ApplyPlan(SchedulingPlan plan, string source, int priority)
    {
        var outcomes = new List<TargetOutcome>();
        var cpuSetScheduler = ctx.Scheduler as IProcessCpuSetScheduler;
        var cpuSetsDetail = default(string);
        var cpuSetsSupported = cpuSetScheduler is not null && cpuSetScheduler.IsCpuSetsSupported(out cpuSetsDetail);

        foreach (var rule in plan.Rules)
        {
            if (!rule.Enabled)
            {
                continue;
            }

            var processes = ctx.Scheduler.Find(rule.ProcessMatch);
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

            foreach (var process in processes)
            {
                var pid = process.ProcessId;
                ctx.Bindings.Touch(pid, StartTicksOf(process));

                if (!ctx.Scheduler.TryRead(pid, out var currentMask, out var currentPriority, out _))
                {
                    outcomes.Add(InvalidTarget($"sched.{pid}", "无法读取当前调度设置。"));
                    continue;
                }

                if (rule.CpuMask is not null)
                {
                    var (action, reason) = Step(pid, BindingField.Affinity, source, priority, plan.Id, currentMask, rule.CpuMask);
                    if (action == ClaimAction.Write)
                    {
                        ClearOppositeSide(pid, rule, writingMask: true, cpuSetScheduler);
                        outcomes.Add(ApplyMask(pid, rule.CpuMask));
                    }
                    else if (action == ClaimAction.Applied)
                    {
                        outcomes.Add(OutcomeOf(pid, BindingField.Affinity));
                    }
                    else
                    {
                        outcomes.Add(Denied($"sched.{pid}.affinity", currentMask, rule.CpuMask, reason));
                    }
                }

                if (rule.Priority is not null)
                {
                    var (action, reason) = Step(pid, BindingField.Priority, source, priority, plan.Id, currentPriority, rule.Priority);
                    if (action == ClaimAction.Write)
                    {
                        outcomes.Add(ApplyPriority(pid, rule.Priority));
                    }
                    else if (action == ClaimAction.Applied)
                    {
                        outcomes.Add(OutcomeOf(pid, BindingField.Priority));
                    }
                    else
                    {
                        outcomes.Add(Denied($"sched.{pid}.priority", currentPriority, rule.Priority, reason));
                    }
                }

                if (rule.CpuSets is not null)
                {
                    var target = $"sched.{pid}.cpusets";
                    if (!CpuSetSpec.TryNormalize(rule.CpuSets, out var normalized, out var parseError))
                    {
                        outcomes.Add(InvalidTarget(target, parseError ?? "CPU Sets 格式非法。"));
                    }
                    else if (!cpuSetsSupported || cpuSetScheduler is null)
                    {
                        outcomes.Add(InvalidTarget(target, cpuSetsDetail ?? "当前调度器不支持 CPU Sets。"));
                    }
                    else if (!cpuSetScheduler.TryReadCpuSets(pid, out var currentCpuSets, out var readError))
                    {
                        outcomes.Add(InvalidTarget(target, readError ?? "读取当前 CPU Sets 失败。"));
                    }
                    else
                    {
                        var (action, reason) = Step(pid, BindingField.CpuSets, source, priority, plan.Id, currentCpuSets ?? string.Empty, normalized);
                        if (action == ClaimAction.Write)
                        {
                            ClearOppositeSide(pid, rule, writingMask: false, cpuSetScheduler);
                            outcomes.Add(ApplyCpuSets(pid, normalized, plan.Id, cpuSetScheduler));
                        }
                        else if (action == ClaimAction.Applied)
                        {
                            outcomes.Add(OutcomeOf(pid, BindingField.CpuSets));
                        }
                        else
                        {
                            outcomes.Add(Denied(target, currentCpuSets, normalized, reason));
                        }
                    }
                }
            }
        }

        return outcomes;
    }

    /// <summary>对单个进程做一次即时下发：成功后记为用户接管，后台维持不再覆盖它。</summary>
    public ProcessApplyResultDto ApplyProcessOnce(ProcessApplyRequest request)
    {
        // PID 会在进程退出后被复用：创建时间对不上就是另一个进程，一律不写。
        if (!ctx.Scheduler.TryGetStartTicks(request.Pid, out var ticks) || ticks != request.StartTicks)
        {
            throw new CoreException(
                ErrorCodes.ProcessStale,
                $"进程 {request.Pid} 已退出或 PID 已被复用，未写入。");
        }

        ctx.Bindings.Touch(request.Pid, ticks);
        var cpuSetScheduler = ctx.Scheduler as IProcessCpuSetScheduler;

        if (request.Clear)
        {
            var cleared = ctx.Scheduler.TryClearAffinity(request.Pid, out var affinityError);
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

            ctx.Scheduler.TryRead(request.Pid, out var clearedMask, out _, out _);
            string? clearedCpuSets = null;
            cpuSetScheduler?.TryReadCpuSets(request.Pid, out clearedCpuSets, out _);

            // 主动放弃接管：三项一起解绑，规则下一次评估会重新按方案下发。
            ctx.Bindings.Remove(request.Pid);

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

        ctx.Scheduler.TryRead(request.Pid, out var previousMask, out var previousPriority, out _);
        string? previousCpuSets = null;
        cpuSetScheduler?.TryReadCpuSets(request.Pid, out previousCpuSets, out _);

        if ((request.CpuMask is not null || request.Priority is not null)
            && !ctx.Scheduler.TryApply(request.Pid, request.CpuMask, request.Priority, out var applyError))
        {
            // 受保护进程会返回 Win32 错误 5，原样带出去让用户看到真实原因。
            return new ProcessApplyResultDto(request.Pid, null, null, null, false, applyError);
        }

        if (request.CpuSets is not null
            && !cpuSetScheduler!.TryApplyCpuSets(request.Pid, request.CpuSets, out var setsError))
        {
            return new ProcessApplyResultDto(request.Pid, null, null, null, false, setsError);
        }

        // 回读实际值再记接管：失败时不能把期望值写成「已接管」。
        ctx.Scheduler.TryRead(request.Pid, out var actualMask, out var actualPriority, out _);
        string? actualCpuSets = null;
        cpuSetScheduler?.TryReadCpuSets(request.Pid, out actualCpuSets, out _);

        if (request.CpuMask is not null && actualMask is not null)
        {
            Takeover(request.Pid, BindingField.Affinity, actualMask, previousMask);
        }

        if (request.Priority is not null && actualPriority is not null)
        {
            Takeover(request.Pid, BindingField.Priority, actualPriority, previousPriority);
        }

        if (request.CpuSets is not null && actualCpuSets is not null)
        {
            Takeover(request.Pid, BindingField.CpuSets, actualCpuSets, previousCpuSets);
        }

        return new ProcessApplyResultDto(request.Pid, actualMask, actualPriority, actualCpuSets, true, null);
    }

    /// <summary>回退某个来源持有的全部接管项（场景退出、方案回退）。</summary>
    public IReadOnlyList<TargetOutcome> RevertSource(string source)
    {
        var outcomes = new List<TargetOutcome>();
        foreach (var (pid, field, claim) in ctx.Bindings.ClaimsOf(source).ToArray())
        {
            outcomes.Add(RevertClaim(pid, field, claim));
            ctx.Bindings.Remove(pid, field);
        }

        return outcomes;
    }

    public IReadOnlyList<TargetOutcome> RevertPlan(string planId)
    {
        var outcomes = new List<TargetOutcome>();
        foreach (var (pid, field, claim) in ctx.Bindings.ClaimsOfPlan(planId).ToArray())
        {
            if (claim.Owner is not (OwnerKind.Scene or OwnerKind.Plan))
            {
                continue;
            }

            outcomes.Add(RevertClaim(pid, field, claim));
            ctx.Bindings.Remove(pid, field);
        }

        return outcomes;
    }

    public bool HasClaims(string planId) => ctx.Bindings.ClaimsOfPlan(planId).Any();

    private List<(SchedulingPlan Plan, string Source, int Priority)> ActivePlans(string? activeSceneId)
    {
        var activePlans = new List<(SchedulingPlan Plan, string Source, int Priority)>();
        var coveredPlanIds = new HashSet<string>(StringComparer.Ordinal);

        if (activeSceneId is not null)
        {
            var activeScene = ctx.Store.Current.Scenes.FirstOrDefault(scene =>
                string.Equals(scene.Id, activeSceneId, StringComparison.Ordinal));
            if (activeScene is not null)
            {
                foreach (var action in activeScene.Actions)
                {
                    var plan = ctx.Store.Current.Plans.FirstOrDefault(candidate =>
                        string.Equals(candidate.Id, action.PlanId, StringComparison.Ordinal));
                    if (plan is SchedulingPlan schedPlan)
                    {
                        activePlans.Add((schedPlan, $"scene:{activeSceneId}", activeScene.Priority));
                        coveredPlanIds.Add(schedPlan.Id);
                    }
                }
            }
        }

        foreach (var plan in ctx.Store.Current.Plans)
        {
            if (plan is not SchedulingPlan manualPlan || coveredPlanIds.Contains(manualPlan.Id))
            {
                continue;
            }

            if (manualPlan.LastApply?.State is not (PlanApplyState.Applied or PlanApplyState.Partial))
            {
                continue;
            }

            // 场景仍持有它的接管项时，这条方案属于场景，不再按手动方案重复下发。
            var ownedByScene = ctx.Bindings.ClaimsOfPlan(manualPlan.Id)
                .Any(pair => pair.Claim.Owner == OwnerKind.Scene
                             && pair.Claim.Status is LedgerStatus.Applied or LedgerStatus.Unknown);
            if (!ownedByScene)
            {
                activePlans.Add((manualPlan, $"plan:{manualPlan.Id}", int.MaxValue - 1));
            }
        }

        return activePlans;
    }

    private HashSet<(string Source, int Pid, BindingField Field)> DesiredClaims(
        List<(SchedulingPlan Plan, string Source, int Priority)> activePlans,
        HashSet<int> live)
    {
        var desired = new HashSet<(string Source, int Pid, BindingField Field)>();
        foreach (var (schedPlan, source, _) in activePlans)
        {
            foreach (var rule in schedPlan.Rules)
            {
                if (!rule.Enabled)
                {
                    continue;
                }

                foreach (var process in ctx.Scheduler.Find(rule.ProcessMatch))
                {
                    live.Add(process.ProcessId);
                    if (rule.CpuMask is not null)
                    {
                        desired.Add((source, process.ProcessId, BindingField.Affinity));
                    }

                    if (rule.Priority is not null)
                    {
                        desired.Add((source, process.ProcessId, BindingField.Priority));
                    }

                    if (rule.CpuSets is not null)
                    {
                        desired.Add((source, process.ProcessId, BindingField.CpuSets));
                    }
                }
            }
        }

        return desired;
    }

    private void Takeover(int pid, BindingField field, string actual, string? previous)
    {
        ctx.Bindings.Set(pid, field, new BindingClaim
        {
            Source = "ui:direct",
            Owner = OwnerKind.User,
            Priority = int.MaxValue,
            Desired = actual,
            Actual = actual,
            Previous = previous,
            Status = LedgerStatus.Applied,
        });
    }

    /// <summary>
    /// 检查并登记一项期望值，返回下一步动作。所有权规则与账本一致：
    /// 用户接管不被覆盖、更高优先级场景不被低优先级抢占、同来源同值不重复写。
    /// </summary>
    private ClaimAction Prepare(int pid, BindingField field, string source, int priority, string planId, string? current, string? desired)
    {
        if (desired is null)
        {
            return ClaimAction.Applied;
        }

        var existing = ctx.Bindings.Get(pid, field);
        if (existing is not null)
        {
            if (existing.Owner == OwnerKind.User)
            {
                return ClaimAction.Denied;
            }

            if (existing.Owner is OwnerKind.Scene or OwnerKind.Plan
                && existing.Status == LedgerStatus.Applied
                && existing.Priority > priority
                && !string.Equals(existing.Source, source, StringComparison.Ordinal))
            {
                return ClaimAction.Denied;
            }

            if (string.Equals(existing.Source, source, StringComparison.Ordinal)
                && existing.Status == LedgerStatus.Applied
                && string.Equals(current, desired, StringComparison.Ordinal))
            {
                return ClaimAction.Applied;
            }
        }

        // 本方仍持有时沿用最初前值，避免链式恢复丢基线；所有权已释放则以本次读到的值为新基线。
        var stillHeld = existing is { Status: LedgerStatus.Applied or LedgerStatus.Unknown };
        var previous = stillHeld || current is null ? existing?.Previous : current;

        ctx.Bindings.Set(pid, field, new BindingClaim
        {
            Source = source,
            PlanId = planId,
            Priority = priority,
            Owner = PlanContext.OwnerFor(source),
            Desired = desired,
            Previous = previous,
            Status = LedgerStatus.Skipped,
        });

        if (string.Equals(current, desired, StringComparison.Ordinal))
        {
            Commit(pid, field, current ?? string.Empty);
            return ClaimAction.Applied;
        }

        return ClaimAction.Write;
    }

    /// <summary>返回动作与拒绝原因；用于即时下发时把「为什么没写」带回界面。</summary>
    private (ClaimAction Action, string? Reason) Step(
        int pid,
        BindingField field,
        string source,
        int priority,
        string planId,
        string? current,
        string? desired)
    {
        var action = Prepare(pid, field, source, priority, planId, current, desired);
        return action == ClaimAction.Denied ? (action, DenialReason(pid, field, source, priority)) : (action, null);
    }

    private string DenialReason(int pid, BindingField field, string source, int priority)
    {
        var existing = ctx.Bindings.Get(pid, field);
        if (existing is null)
        {
            return "调度目标不可用。";
        }

        if (existing.Owner == OwnerKind.User)
        {
            return "用户已接管。";
        }

        return existing.Priority > priority && !string.Equals(existing.Source, source, StringComparison.Ordinal)
            ? "更高优先级场景持有。"
            : "调度目标不可用。";
    }

    private TargetOutcome ApplyMask(int pid, string mask)
    {
        var target = $"sched.{pid}.affinity";
        if (ctx.Retry.ShouldSkip(target, StartTicks(pid)))
        {
            return OutcomeOf(pid, BindingField.Affinity);
        }

        if (!ctx.Scheduler.TryApply(pid, mask, null, out var error))
        {
            Fail(pid, BindingField.Affinity, error ?? "应用失败。");
            ctx.Retry.RecordFailure(target, StartTicks(pid));
            return OutcomeOf(pid, BindingField.Affinity);
        }

        if (!ctx.Scheduler.TryRead(pid, out var actual, out _, out _))
        {
            // 读不到不等于失败：按红线不判失败，也不计入退避。
            Unknown(pid, BindingField.Affinity, "写入后读不到掩码，无法确认是否生效。");
            return OutcomeOf(pid, BindingField.Affinity);
        }

        if (SameMask(actual, mask))
        {
            Commit(pid, BindingField.Affinity, actual!);
            ctx.Retry.Clear(target, StartTicks(pid));
            return OutcomeOf(pid, BindingField.Affinity);
        }

        Fail(pid, BindingField.Affinity, $"回读掩码 {actual} 与期望 {mask} 不一致。");
        ctx.Retry.RecordFailure(target, StartTicks(pid));
        return OutcomeOf(pid, BindingField.Affinity);
    }

    private TargetOutcome ApplyPriority(int pid, string priority)
    {
        var target = $"sched.{pid}.priority";
        if (ctx.Retry.ShouldSkip(target, StartTicks(pid)))
        {
            return OutcomeOf(pid, BindingField.Priority);
        }

        if (!ctx.Scheduler.TryApply(pid, null, priority, out var error))
        {
            Fail(pid, BindingField.Priority, error ?? "应用失败。");
            ctx.Retry.RecordFailure(target, StartTicks(pid));
            return OutcomeOf(pid, BindingField.Priority);
        }

        if (!ctx.Scheduler.TryRead(pid, out _, out var actual, out _))
        {
            Unknown(pid, BindingField.Priority, "写入后读不到优先级，无法确认是否生效。");
            return OutcomeOf(pid, BindingField.Priority);
        }

        if (string.Equals(actual, priority, StringComparison.Ordinal))
        {
            Commit(pid, BindingField.Priority, actual!);
            ctx.Retry.Clear(target, StartTicks(pid));
            return OutcomeOf(pid, BindingField.Priority);
        }

        Fail(pid, BindingField.Priority, $"回读优先级 {actual} 与期望 {priority} 不一致。");
        ctx.Retry.RecordFailure(target, StartTicks(pid));
        return OutcomeOf(pid, BindingField.Priority);
    }

    private TargetOutcome ApplyCpuSets(int pid, string normalized, string planId, IProcessCpuSetScheduler scheduler)
    {
        var target = $"sched.{pid}.cpusets";
        if (ctx.Retry.ShouldSkip(target, StartTicks(pid)))
        {
            return OutcomeOf(pid, BindingField.CpuSets);
        }

        if (!scheduler.TryApplyCpuSets(pid, normalized, out var error))
        {
            Fail(pid, BindingField.CpuSets, error ?? "应用 CPU Sets 失败。");
            ctx.Retry.RecordFailure(target, StartTicks(pid));
            return OutcomeOf(pid, BindingField.CpuSets);
        }

        WarnCoreParking(planId);

        if (!scheduler.TryReadCpuSets(pid, out var actual, out _))
        {
            Unknown(pid, BindingField.CpuSets, "写入后读不到 CPU Sets，无法确认是否生效。");
            return OutcomeOf(pid, BindingField.CpuSets);
        }

        if (SameCpuSets(actual, normalized))
        {
            Commit(pid, BindingField.CpuSets, actual ?? string.Empty);
            ctx.Retry.Clear(target, StartTicks(pid));
            return OutcomeOf(pid, BindingField.CpuSets);
        }

        Fail(pid, BindingField.CpuSets, $"回读 CPU Sets {actual} 与期望 {normalized} 不一致。");
        ctx.Retry.RecordFailure(target, StartTicks(pid));
        return OutcomeOf(pid, BindingField.CpuSets);
    }

    private BindingClaim ClaimOf(int pid, BindingField field) =>
        ctx.Bindings.Get(pid, field) ?? new BindingClaim { Source = "internal", Status = LedgerStatus.Skipped };

    private void Commit(int pid, BindingField field, string actual) =>
        ctx.Bindings.Set(pid, field, ClaimOf(pid, field) with
        {
            Actual = actual,
            Status = LedgerStatus.Applied,
            Failure = null,
        });

    private void Fail(int pid, BindingField field, string reason) =>
        ctx.Bindings.Set(pid, field, ClaimOf(pid, field) with
        {
            Status = LedgerStatus.Failed,
            Failure = reason,
        });

    private void Unknown(int pid, BindingField field, string reason) =>
        ctx.Bindings.Set(pid, field, ClaimOf(pid, field) with
        {
            Status = LedgerStatus.Unknown,
            Failure = reason,
        });

    private TargetOutcome OutcomeOf(int pid, BindingField field)
    {
        var claim = ctx.Bindings.Get(pid, field);
        var target = field switch
        {
            BindingField.Affinity => $"sched.{pid}.affinity",
            BindingField.Priority => $"sched.{pid}.priority",
            _ => $"sched.{pid}.cpusets",
        };

        return claim is null
            ? InvalidTarget(target, "缺少接管记录。")
            : new TargetOutcome(target, claim.Previous, claim.Desired, claim.Actual ?? claim.Desired, claim.Status, claim.Failure);
    }

    private static TargetOutcome Denied(string target, string? previous, string? desired, string? reason) =>
        new(target, previous, desired, previous, LedgerStatus.Skipped, reason ?? "调度目标不可用。");

    private TargetOutcome RevertClaim(int pid, BindingField field, BindingClaim claim)
    {
        var target = field switch
        {
            BindingField.Affinity => $"sched.{pid}.affinity",
            BindingField.Priority => $"sched.{pid}.priority",
            _ => $"sched.{pid}.cpusets",
        };

        if (claim.Previous is null)
        {
            return new TargetOutcome(target, null, claim.Desired, null, LedgerStatus.Reverted, "无前值，直接解绑。");
        }

        var (actual, error) = RestoreClaim(pid, field, claim.Previous);
        var success = error is null && string.Equals(actual, claim.Previous, StringComparison.Ordinal);
        if (!success)
        {
            ctx.Log.Warn($"回退 {target} 失败：{error ?? $"回读 {actual}，期望 {claim.Previous}"}");
        }

        return new TargetOutcome(
            target,
            claim.Previous,
            claim.Desired,
            actual,
            success ? LedgerStatus.Reverted : LedgerStatus.Applied,
            success ? null : error ?? "回读与前值不一致。");
    }

    private (string? Actual, string? Error) RestoreClaim(int pid, BindingField field, string previous)
    {
        if (field == BindingField.CpuSets)
        {
            if (ctx.Scheduler is not IProcessCpuSetScheduler cpuSetScheduler)
            {
                return (null, "当前调度器不支持 CPU Sets 回退。");
            }

            if (!cpuSetScheduler.TryApplyCpuSets(pid, previous, out var csError))
            {
                return (null, csError);
            }

            return cpuSetScheduler.TryReadCpuSets(pid, out var actualCs, out _)
                ? (actualCs ?? string.Empty, null)
                : (null, "回读失败。");
        }

        var mask = field == BindingField.Affinity ? previous : null;
        var priority = field == BindingField.Priority ? previous : null;
        if (!ctx.Scheduler.TryApply(pid, mask, priority, out var error))
        {
            return (null, error);
        }

        if (!ctx.Scheduler.TryRead(pid, out var actualMask, out var actualPriority, out _))
        {
            return (null, "回读失败。");
        }

        return (field == BindingField.Affinity ? actualMask : actualPriority, null);
    }

    /// <summary>
    /// 切换类型先清另一侧：只在规则没有同时指定两侧时清，
    /// 同时指定表示叠加取交集，清任一侧都会让两条路径互相擦除。
    /// </summary>
    private void ClearOppositeSide(int pid, SchedulingRule rule, bool writingMask, IProcessCpuSetScheduler? cpuSetScheduler)
    {
        if (writingMask)
        {
            if (rule.CpuSets is not null || cpuSetScheduler is null)
            {
                return;
            }

            if (ctx.Bindings.Get(pid, BindingField.CpuSets) is { } claim
                && claim.Owner is OwnerKind.Plan or OwnerKind.Scene
                && cpuSetScheduler.TryApplyCpuSets(pid, null, out _))
            {
                ctx.Bindings.Remove(pid, BindingField.CpuSets);
            }

            return;
        }

        if (rule.CpuMask is not null)
        {
            return;
        }

        if (ctx.Bindings.Get(pid, BindingField.Affinity) is { } affinity
            && affinity.Owner is OwnerKind.Plan or OwnerKind.Scene
            && ctx.Scheduler.TryClearAffinity(pid, out _))
        {
            ctx.Bindings.Remove(pid, BindingField.Affinity);
        }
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

    private static TargetOutcome InvalidTarget(string target, string reason) =>
        new(target, null, null, null, LedgerStatus.Skipped, reason);

    private long StartTicks(int pid) => ctx.Bindings.Get(pid)?.StartTicks ?? 0;

    /// <summary>进程创建时间只在需要记账时单查，不对整表逐个开句柄。</summary>
    private long StartTicksOf(ProcessTarget process) =>
        process.StartedAtTicks != 0
            ? process.StartedAtTicks
            : (ctx.Scheduler.TryGetStartTicks(process.ProcessId, out var ticks) ? ticks : 0);

    private void ObserveEnforceDuration(long started)
    {
        var elapsed = Stopwatch.GetElapsedTime(started);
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

        ctx.Log.Warn(
            $"调度强制单轮耗时 {elapsed.TotalMilliseconds:F0} ms，超出 {EnforceBudget.TotalMilliseconds:F0} ms 预算；接管项 {ctx.Bindings.Entries.Count} 个进程。");
    }

    /// <summary>CPU Set 是软约束：核心停泊开启时实际运行范围可能超出设定集合，按方案提示一次。</summary>
    private void WarnCoreParking(string planId)
    {
        var parked = CoreParkingPercent();
        if (parked is not int percent || percent >= 100)
        {
            return;
        }

        lock (_warned)
        {
            if (!_warned.Add($"parking:{planId}"))
            {
                return;
            }
        }

        ctx.Log.Warn($"方案 {planId} 的 CPU Sets 已写入，但当前核心停泊 {percent}%，实际运行范围可能超出设定集合。");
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

        var scheme = ctx.Power.GetActiveScheme();
        if (scheme is null)
        {
            return null;
        }

        // 按当前供电侧取值：AC 与 DC 的停泊策略本就不同。
        var ac = ctx.PowerStatus?.OnAcPower ?? true;
        _parkingValue = ctx.Power.TryReadValue(scheme.Guid, SubProcessorGroup, CoreParkingSetting, ac, out var value, out _)
                        && value is >= 0 and <= 100
            ? (int)value
            : null;

        return _parkingValue;
    }

    private static readonly Guid SubProcessorGroup = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid CoreParkingSetting = new("0cc5b647-c1df-4637-891a-dec35c318583");

    private void WarnCpuSetsUnavailable(string planId, bool supported)
    {
        lock (_warned)
        {
            if (!_warned.Add(planId))
            {
                return;
            }
        }

        ctx.Log.Warn(supported
            ? $"方案 {planId} 的 CPU Sets 规则无法解析，持续执行时跳过该字段。"
            : $"方案 {planId} 的 CPU Sets 规则在当前系统不可用，持续执行时跳过该字段（亲和性与优先级不受影响）。");
    }
}
