using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using Xunit;
using Zentwik.Core.Diagnostics;
using Zentwik.Contracts.Model;
using Zentwik.Platform;
using Zentwik.Platform.Fakes;

namespace Zentwik.Core.Tests;

/// <summary>
/// Curve Shaper 进方案后的应用与回退。两条关键语义：
/// 写入必须回读比对（回读不符不能算 Applied）；与 CO 互斥（写 CS 前自动回退 CO）。
/// </summary>
public sealed class CurveShaperApplyTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-cs-{Guid.NewGuid():N}");
    private DiagnosticLog _log = null!;
    private StateStore _store = null!;
    private FakeCpuTuningProvider _tuning = null!;
    private PlanService _plans = null!;

    public async Task InitializeAsync()
    {
        _log = new DiagnosticLog(_directory, echoToConsole: false);
        _store = new StateStore(_directory, _log);
        await _store.LoadAsync();

        _tuning = new FakeCpuTuningProvider(16, 8);
        _plans = new PlanService(_store, _tuning, new FakePowerPolicyService(), new FakeProcessScheduler(), _log);
    }

    public Task DisposeAsync()
    {
        _log.Dispose();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }

        return Task.CompletedTask;
    }

    private int OffsetOf(int core)
    {
        Assert.True(_tuning.TryReadOffsets(out var offsets, out var error), error);
        return offsets.Single(offset => offset.Core == core).Offset;
    }

    private static CpuTuningPlan CsPlan(params int[] values) => new()
    {
        Id = "cs-plan",
        Name = "cs",
        CurveShaper = new CurveShaperConfig { Values = values },
        CreatedAt = DateTimeOffset.Now,
        UpdatedAt = DateTimeOffset.Now,
    };

    [Fact]
    public async Task Apply_Writes_All_Five_Tiers_And_Records_Ledger()
    {
        // 只改频段 0 的三个温段，其余保持 0。
        var values = new int[15];
        values[0] = -5;
        values[1] = -10;
        values[2] = 3;
        var plan = CsPlan(values);
        await _store.UpdateAsync(document => document with { Plans = [plan] });

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id);

        Assert.Equal(PlanApplyState.Applied, outcome.State);
        // 只有频段 0 有差异，其余四段与当前值相同 → 不发无意义的写入。
        var write = Assert.Single(_tuning.CurveShaperWrites);
        Assert.Equal((0, -5, -10), (write.Tier, write.Low, write.Medium));
        Assert.Equal((-5, -10, 3), (_tuning.CurveShaper[0], _tuning.CurveShaper[1], _tuning.CurveShaper[2]));

        var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cs.tier.0"));
        Assert.Equal(LedgerStatus.Applied, entry.Status);
        Assert.True(entry.Restorable);
        Assert.Equal("-5,-10,3", entry.DesiredValue);
    }

    [Fact]
    public async Task Readback_Mismatch_Is_Failed_Not_Applied()
    {
        _tuning.CurveShaperWriteIgnored = true;

        var values = new int[15];
        values[0] = -5;
        var plan = CsPlan(values);
        await _store.UpdateAsync(document => document with { Plans = [plan] });

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id);

        Assert.NotEqual(PlanApplyState.Applied, outcome.State);
        var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cs.tier.0"));
        Assert.Equal(LedgerStatus.Failed, entry.Status);
    }

    [Fact]
    public async Task Unsupported_Platform_Skips_Without_Blocking()
    {
        _tuning.CurveShaperSupported = false;

        var plan = CsPlan(new int[15]);
        await _store.UpdateAsync(document => document with { Plans = [plan] });

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id);

        // 全部目标都被跳过 → 不是「部分成功」，而是「没有应用任何东西」。
        Assert.Equal(PlanApplyState.NotApplied, outcome.State);
        Assert.True(
            outcome.Targets.Any(static target => target.Status == LedgerStatus.Skipped),
            "targets=" + string.Join(" | ", outcome.Targets.Select(static t => $"{t.Target}:{t.Status}:{t.Failure}")) + " state=" + outcome.State);
        Assert.Empty(_tuning.CurveShaperWrites);
    }

    [Fact]
    public async Task Applying_Cs_Auto_Reverts_Held_Co()
    {
        var coPlan = new CpuTuningPlan
        {
            Id = "co-plan",
            Name = "co",
            DefaultOffset = -10,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };
        await _store.UpdateAsync(document => document with { Plans = [coPlan] });
        await _plans.ApplyAsync(coPlan.Id, "plan:" + coPlan.Id);
        Assert.NotEqual(0, OffsetOf(0));

        var csPlan = CsPlan(new int[15]);
        await _store.UpdateAsync(document => document with { Plans = [coPlan, csPlan] });
        await _plans.ApplyAsync(csPlan.Id, "plan:" + csPlan.Id);

        // CO 被自动回退：核心偏移回到 0，账本条目已释放。
        Assert.Equal(0, OffsetOf(0));
        var coEntry = _plans.Ledger.Get("cpu.co.0");
        Assert.True(coEntry is null || coEntry.Status == LedgerStatus.Reverted);
    }

    [Fact]
    public async Task Applying_Co_Auto_Reverts_Held_Cs()
    {
        var values = new int[15];
        values[0] = -5;
        var csPlan = CsPlan(values);
        await _store.UpdateAsync(document => document with { Plans = [csPlan] });
        await _plans.ApplyAsync(csPlan.Id, "plan:" + csPlan.Id);
        Assert.Equal(-5, _tuning.CurveShaper[0]);

        var coPlan = new CpuTuningPlan
        {
            Id = "co-plan",
            Name = "co",
            DefaultOffset = -10,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };
        await _store.UpdateAsync(document => document with { Plans = [csPlan, coPlan] });
        var outcome = await _plans.ApplyAsync(coPlan.Id, "plan:" + coPlan.Id);

        // CS 被自动回退：频段写回原值，账本条目释放；CO 真正生效。
        Assert.Equal(0, _tuning.CurveShaper[0]);
        Assert.Equal(-10, OffsetOf(0));
        var csEntry = _plans.Ledger.Get("cs.tier.0");
        Assert.True(csEntry is null || csEntry.Status == LedgerStatus.Reverted);

        var coEntry = _plans.Ledger.Get("cpu.co.0");
        Assert.NotNull(coEntry);
        Assert.Equal(LedgerStatus.Applied, coEntry!.Status);

        // 回退必须是可见的声明行，用户才知道 CO 顶掉了 CS。
        var declaration = outcome.Targets.Single(target => target.Target == "cpu.co.release-cs");
        Assert.Equal(LedgerStatus.Applied, declaration.Status);
    }

    [Fact]
    public async Task Resume_Reads_Cs_Actual_Value_And_Reapplies_Desired()
    {
        var values = new int[15];
        values[0] = -5;
        var plan = CsPlan(values);
        await _store.UpdateAsync(document => document with { Plans = [plan] });
        await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id);

        // 模拟重启后固件把 CS 丢回默认：账本还在，硬件已是 0。
        _tuning.CurveShaper[0] = 0;

        var result = await _plans.ReconcileAfterResumeAsync();

        // 读得到实际值才可能判「掉回基线」并重写；读不到会记 Unknown。
        Assert.Equal(1, result.Reapplied);
        Assert.Equal(-5, _tuning.CurveShaper[0]);
        var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cs.tier.0"));
        Assert.Equal(LedgerStatus.Applied, entry.Status);
    }

    [Fact]
    public async Task Drift_Records_External_Cs_Change()
    {
        var values = new int[15];
        values[0] = -5;
        var plan = CsPlan(values);
        await _store.UpdateAsync(document => document with { Plans = [plan] });
        await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id);

        // 外部工具改了频段 0 的中温段。
        _tuning.CurveShaper[1] = -20;

        var taken = await _plans.DetectDriftAsync();

        Assert.Contains("cs.tier.0", taken);
        var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cs.tier.0"));
        Assert.StartsWith("plan:", entry.Source);
        Assert.True(entry.Drifted);
    }

    [Fact]
    public async Task Revert_Writes_Back_Previous_Triple()
    {
        var values = new int[15];
        values[0] = -5;
        var plan = CsPlan(values);
        await _store.UpdateAsync(document => document with { Plans = [plan] });
        await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id);

        var revert = await _plans.RevertPlanAsync(plan.Id);

        Assert.All(revert, static outcome => Assert.Equal(LedgerStatus.Reverted, outcome.Status));
        Assert.Equal(0, _tuning.CurveShaper[0]);
    }
}
