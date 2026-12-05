using Zentwik.Core.Diagnostics;
using Zentwik.Contracts.Model;

using Zentwik.Core.State;

namespace Zentwik.Core.Plans;

/// <param name="Executed">是否真的进入写入窗口。</param>
/// <param name="Reason">没执行或部分失败时的一句话原因。</param>
public sealed record StartupTuningOutcome(
    bool Executed,
    string Reason,
    int Applied,
    int Failed,
    int Blocked,
    IReadOnlyList<string> Plans);

/// <summary>
/// 开机静默重放已保存的调校。SMU 里的 CO / FMax / Curve Shaper 在整机重启后回到默认，
/// 所以「上次应用过且仍然有效」的方案要在启动时再写一遍。
/// </summary>
/// <remarks>
/// 只重放 CPU 调校方案，且剥掉功耗墙：功耗墙是会话级、固件重启已复位，静默拉高没有依据。
/// 护栏只在真正要写之前才置位；写入被硬件拒绝不算砖——砖的定义是机器起不来。
/// </remarks>
public sealed class StartupTuning(StateStore store, PlanService plans, BootGuard guard, DiagnosticLog log)
{
    /// <summary>最近一次启动重放的结论，供 <c>boot.guard.status</c> 回显。</summary>
    public StartupTuningOutcome? LastOutcome { get; private set; }

    public async Task<StartupTuningOutcome> ApplyAsync(UserSettings settings, CancellationToken ct = default)
    {
        // 护栏的计数与「本次要不要写」分开：关掉自动应用也要走一遍，否则上一次的未完成标记会一直挂着。
        var snapshot = guard.Enter();

        var blocked = snapshot.Blocked;
        if (blocked && !settings.SmartAntiBrick)
        {
            log.Warn(
                $"启动护栏本应拦截（连续 {snapshot.Failures} 次写入后未正常完成），"
                + "但「启动异常自动拦截」已关闭：本次仍重放调校。");
            blocked = false;
        }

        if (!settings.AutoApplyTuning)
        {
            return Record(new StartupTuningOutcome(false, "「启动时自动应用调校」已关闭，本次未写入 SMU。", 0, 0, 0, []));
        }

        if (blocked)
        {
            return Record(new StartupTuningOutcome(
                false,
                $"启动护栏已拦截：连续 {snapshot.Failures} 次开机调校未正常完成，调校数据未删除。",
                0,
                0,
                1,
                []));
        }

        var ledger = plans.Entries;
        var candidates = store.Current.Plans.Where(plan => NeedsReplay(plan, ledger)).ToArray();
        if (candidates.Length == 0)
        {
            return Record(new StartupTuningOutcome(false, "没有需要开机重放的调校。", 0, 0, 0, []));
        }

        log.Info($"启动重放调校：{candidates.Length} 个方案（{string.Join("、", candidates.Select(static plan => plan.Name))}）。");

        guard.BeginWrite();

        var applied = 0;
        var failed = 0;
        var details = new List<string>();

        foreach (var plan in candidates)
        {
            try
            {
                var outcome = await plans.ApplyBootTuningAsync(plan.Id, ct).ConfigureAwait(false);
                if (outcome.State is PlanApplyState.Applied or PlanApplyState.Partial or PlanApplyState.Unknown)
                {
                    applied++;
                }
                else
                {
                    failed++;
                    details.Add($"{plan.Name}：{outcome.Error ?? outcome.State.ToString()}");
                }
            }
            catch (OperationCanceledException)
            {
                // 中断时不擦标记：写入窗口没走完，下次开机该按一次未完成计数。
                throw;
            }
            catch (CoreException ex)
            {
                failed++;
                details.Add($"{plan.Name}：{ex.Message}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failed++;
                details.Add($"{plan.Name}：{ex.Message}");
            }
        }

        guard.MarkHealthy();

        if (failed > 0)
        {
            log.Warn($"启动重放调校未全部完成：成功 {applied}，失败 {failed}。{string.Join("；", details)}");
        }

        return Record(new StartupTuningOutcome(
            true,
            failed > 0 ? string.Join("；", details) : string.Empty,
            applied,
            failed,
            0,
            [.. candidates.Select(static plan => plan.Name)]));
    }

    private StartupTuningOutcome Record(StartupTuningOutcome outcome)
    {
        LastOutcome = outcome;
        return outcome;
    }

    /// <summary>上次应用仍然有效、有重启后会丢失的目标，且当前不是被场景持有。</summary>
    private static bool NeedsReplay(Plan plan, IReadOnlyList<LedgerEntry> ledger)
    {
        if (plan is not CpuTuningPlan cpu
            || cpu.LastApply is not { State: PlanApplyState.Applied or PlanApplyState.Partial or PlanApplyState.Unknown }
            || !HasReplayableTargets(cpu))
        {
            return false;
        }

        // 场景持有的写入由场景自己维持：重放要么抢走所有权、要么在场景退出时回退不到。
        var held = ledger.Where(entry => string.Equals(entry.PlanId, plan.Id, StringComparison.Ordinal)
                                         && AppliedState.IsHeld(entry)).ToArray();

        // 场景持有的写入由场景自己维持；只有「方案自己写下去」的记录才需要开机重放。
        return held.Length == 0 || held.Any(static entry => entry.Source.StartsWith("plan:", StringComparison.Ordinal));
    }

    private static bool HasReplayableTargets(CpuTuningPlan plan) =>
        CurveOptimizerConfig.HasAnyCo(plan)
        || plan.CurveShaper is not null
        || plan.FMaxLimitMhz is not null
        || plan.Intel is not null
        || plan.IntelVoltageOffsetMillivolts is not null
        || plan.Oc is { IsEmpty: false };
}
