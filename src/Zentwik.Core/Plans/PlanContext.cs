using Zentwik.Core.Diagnostics;
using Zentwik.Core.State;
using Zentwik.Domain.Ownership;
using Zentwik.Platform;

namespace Zentwik.Core.Plans;

/// <summary>
/// 方案协调各部件共享的依赖集合。锁不在这里：<see cref="PlanCoordinator"/> 的每个公开入口先取锁，
/// 部件方法都假定调用方已持有它，避免同一把锁被重入。
/// </summary>
internal sealed record PlanContext(
    StateStore Store,
    ICpuTuningProvider Tuning,
    IIntelTuningProvider? Intel,
    IPowerPolicyService Power,
    IProcessScheduler Scheduler,
    DiagnosticLog Log,
    StateLedger Ledger,
    PidBindingStore Bindings,
    SchedulingRetryLedger Retry,
    IPowerStatus? PowerStatus,
    IPowerLimitProvider? PowerLimits,
    Func<bool>? PowerLimitsEnabled,
    IBootInfo? Boot)
{
    public static OwnerKind OwnerFor(string source) =>
        source.StartsWith("scene:", StringComparison.Ordinal) ? OwnerKind.Scene : OwnerKind.Plan;
}
