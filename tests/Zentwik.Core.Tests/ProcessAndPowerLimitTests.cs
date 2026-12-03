using Xunit;
using Zentwik.Contracts.Protocol;
using Zentwik.Core.Diagnostics;
using Zentwik.Core.Plans;
using Zentwik.Core.Processes;
using Zentwik.Core.State;
using Zentwik.Domain.Ownership;
using Zentwik.Domain.Plans;
using Zentwik.Domain.Power;
using Zentwik.Platform;
using Zentwik.Platform.Fakes;

namespace Zentwik.Core.Tests;

/// <summary>
/// 功耗墙并入 CpuTuningPlan 与进程只读枚举。全部基于 fake：真实 SMU DPTC 与
/// NtQuerySystemInformation 结构体解析都必须在 Windows 真机上另验。
/// </summary>
public sealed class ProcessAndPowerLimitTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-pl-{Guid.NewGuid():N}");
    private DiagnosticLog _log = null!;
    private StateStore _store = null!;
    private FakeCpuTuningProvider _tuning = null!;
    private FakePowerLimitProvider _limits = null!;
    private PlanCoordinator _plans = null!;
    private FakeBootInfo _boot = null!;
    private bool _moduleEnabled = true;

    public async Task InitializeAsync()
    {
        _log = new DiagnosticLog(_directory, echoToConsole: false);
        _store = new StateStore(_directory, _log);
        await _store.LoadAsync();

        _tuning = new FakeCpuTuningProvider(4);
        _limits = new FakePowerLimitProvider();
        _boot = new FakeBootInfo(DateTimeOffset.UtcNow);
        _plans = new PlanCoordinator(
            _store,
            _tuning,
            new FakePowerPolicyService(),
            new FakeProcessScheduler(),
            _log,
            intel: null,
            powerStatus: null,
            powerLimits: _limits,
            powerLimitsEnabled: () => _moduleEnabled,
            boot: _boot);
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

    [Fact]
    public async Task Apply_Power_Limits_Records_Readback_And_Is_Revertible()
    {
        var plan = await SeedAsync(new PowerLimitRequest(120, 95, null, null));

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0);

        Assert.Equal(PlanApplyState.Applied, outcome.State);
        var fast = _plans.Entries.Single(entry => entry.Target == "cpu.power.limit.fast");
        Assert.Equal(LedgerStatus.Applied, fast.Status);
        Assert.Equal("100", fast.PreviousValue);
        Assert.Equal("120", fast.DesiredValue);
        Assert.Equal("120", fast.ActualValue);

        var reverted = await _plans.RevertPlanAsync(plan.Id);

        Assert.All(reverted, static target => Assert.Equal(LedgerStatus.Reverted, target.Status));
        Assert.True(_limits.TryReadCurrentPowerLimits(out var current, out _));
        Assert.Equal(100, current.FastWatts);
        Assert.Equal(90, current.SlowWatts);
    }

    [Fact]
    public async Task Power_Limits_Survive_State_Roundtrip()
    {
        var plan = await SeedAsync(new PowerLimitRequest(120, 95, 60, 40));

        // 走一遍真实落盘与重载：PowerLimits 是嵌套 record，序列化漏注册会在这里炸。
        var store = new StateStore(_directory, _log);
        await store.LoadAsync();

        var stored = Assert.IsType<CpuTuningPlan>(store.Current.Plans.Single(candidate => candidate.Id == plan.Id));
        Assert.Equal(120, stored.PowerLimits?.FastWatts);
        Assert.Equal(95, stored.PowerLimits?.SlowWatts);
        Assert.Equal(60, stored.PowerLimits?.TdcAmps);
        Assert.Equal(40, stored.PowerLimits?.EdcAmps);
    }

    [Fact]
    public async Task Disabled_Module_Skips_Power_Limits_Without_Failing_Cpu_Tuning()
    {
        _moduleEnabled = false;
        var plan = await SeedAsync(new PowerLimitRequest(120, null, null, null), co: -20);

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0);

        Assert.Equal(PlanApplyState.Partial, outcome.State);
        Assert.Contains(outcome.Targets, static target => target.Target == "cpu.co.0" && target.Status == LedgerStatus.Applied);
        Assert.Contains(outcome.Targets, static target => target.Target == "cpu.power.limit" && target.Status == LedgerStatus.Skipped);
        Assert.DoesNotContain(_plans.Entries, static entry => entry.Target.StartsWith("cpu.power.limit.", StringComparison.Ordinal));

        // CO 必须真的写下去，不能被功耗墙的跳过连带。
        Assert.True(_tuning.TryReadOffsets(out var offsets, out _));
        Assert.Equal(-20, offsets.Single(static offset => offset.Core == 0).Offset);
    }

    [Fact]
    public async Task Diverged_Readback_Is_Unknown_And_Revert_Converges_Through_Scaling()
    {
        // 本机实测比例：请求 125 W 回读 100 W。回退不能把回读值当请求直接写，否则会欠写到 80。
        _limits.WriteScale = 0.8;
        var plan = await SeedAsync(new PowerLimitRequest(125, 85, null, null));

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0);

        Assert.Equal(PlanApplyState.Unknown, outcome.State);
        var fast = _plans.Entries.Single(entry => entry.Target == "cpu.power.limit.fast");
        Assert.Equal(LedgerStatus.Unknown, fast.Status);
        Assert.Equal("100", fast.ActualValue);
        Assert.Equal("100", fast.PreviousValue);

        var reverted = await _plans.RevertPlanAsync(plan.Id);

        Assert.All(reverted, static target => Assert.Equal(LedgerStatus.Reverted, target.Status));
        Assert.True(_limits.TryReadCurrentPowerLimits(out var current, out _));
        Assert.Equal(100, current.FastWatts);
        Assert.Equal(90, current.SlowWatts);
    }

    [Fact]
    public async Task Accepted_Without_Readback_Is_Unknown_And_Not_Restorable()
    {
        var plan = await SeedAsync(new PowerLimitRequest(null, null, 60, null));

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0);

        // 无回读通道：账本与方案状态都必须是「未知」，不能报成功也不能报失败。
        Assert.Equal(PlanApplyState.Unknown, outcome.State);
        var tdc = _plans.Entries.Single(entry => entry.Target == "cpu.power.limit.tdc");
        Assert.Equal(LedgerStatus.Unknown, tdc.Status);
        Assert.False(tdc.Restorable);
        Assert.Null(tdc.PreviousValue);
    }

    [Fact]
    public async Task Missing_Provider_Skips_Power_Limits()
    {
        var plan = await SeedAsync(new PowerLimitRequest(120, null, null, null));
        var coordinator = new PlanCoordinator(
            _store,
            _tuning,
            new FakePowerPolicyService(),
            new FakeProcessScheduler(),
            _log);

        var outcome = await coordinator.ApplyAsync(plan.Id, "plan:" + plan.Id, 0);

        Assert.Equal(PlanApplyState.NotApplied, outcome.State);
        Assert.All(outcome.Targets, static target => Assert.Equal(LedgerStatus.Skipped, target.Status));
    }

    [Fact]
    public void Process_List_Only_Queries_Paths_For_Ledger_And_Selected_Pids()
    {
        var inventory = new FakeProcessInventory();
        var bindings = new PidBindingStore();
        bindings.Touch(1000, 0);
        bindings.Set(1000, BindingField.Affinity, new BindingClaim
        {
            Source = "plan:p",
            PlanId = "p",
            Owner = OwnerKind.Plan,
            Desired = "0xF",
            Previous = "0x3",
            Status = LedgerStatus.Applied,
        });

        var service = new ProcessQueryService(inventory, new FakeProcessScheduler(), bindings);
        var rows = service.List(selectedPid: 2000);

        Assert.Equal([1000, 2000], inventory.LastDetailPids.Order().ToArray());
        var explorer = rows.Single(static row => row.Pid == 1000);
        Assert.NotNull(explorer.Path);
        Assert.Equal("affinity=0xF", explorer.Rule);

        var system = rows.Single(static row => row.Pid == 4);
        Assert.Null(system.Path);

        // CPU% 来自全表快照，不在单查范围内也有值。
        Assert.All(rows, static row => Assert.NotNull(row.CpuPercent));
    }

    [Fact]
    public async Task Declared_Baseline_Becomes_Previous_And_Shadow_Advances()
    {
        var plan = await SeedAsync(new PowerLimitRequest(null, null, 60, 40));
        await _plans.DeclarePowerBaselineAsync(108, 90);

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0);

        var tdc = _plans.Entries.Single(entry => entry.Target == "cpu.power.limit.tdc");
        Assert.Equal("108", tdc.PreviousValue);
        Assert.Equal("60", tdc.DesiredValue);
        Assert.True(tdc.Restorable);
        Assert.Equal(LedgerStatus.Unknown, tdc.Status);
        Assert.DoesNotContain(outcome.Targets, static target => target.Target == "cpu.power.limit" && target.Status == LedgerStatus.Skipped);

        // 写入后影子推进到本次请求值；PreviousValue 保持写前基线。
        Assert.Equal(60, _plans.PowerBaseline?.TdcAmps);
        Assert.Equal(40, _plans.PowerBaseline?.EdcAmps);
        Assert.Equal("108", _plans.Entries.Single(entry => entry.Target == "cpu.power.limit.tdc").PreviousValue);
    }

    [Fact]
    public async Task Revert_Unverified_Releases_Ownership_And_Keeps_The_Note()
    {
        var plan = await SeedAsync(new PowerLimitRequest(null, null, 60, null));
        await _plans.DeclarePowerBaselineAsync(108, null);
        await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0);

        var reverted = await _plans.RevertPlanAsync(plan.Id);

        var tdc = _plans.Entries.Single(entry => entry.Target == "cpu.power.limit.tdc");
        Assert.Equal(LedgerStatus.Reverted, tdc.Status);
        Assert.False(StateLedger.IsHeld(tdc));
        Assert.False(tdc.Restorable);
        Assert.Equal("108", tdc.ActualValue);
        Assert.Equal("已写回基线值，但该项无回读通道，无法确认生效。", tdc.Failure);

        // 条目不再被持有：方案可删、巡检可降频。
        Assert.DoesNotContain(_plans.Entries, static entry => StateLedger.IsHeld(entry));
        Assert.Contains(reverted, static target => target.Target == "cpu.power.limit.tdc" && target.Status == LedgerStatus.Reverted);

        // 回退写回基线值后，影子也跟着回到基线。
        Assert.Equal(108, _plans.PowerBaseline?.TdcAmps);
    }

    [Fact]
    public async Task Stale_Baseline_Is_Cleared_After_Reboot()
    {
        await _plans.DeclarePowerBaselineAsync(108, 90);
        Assert.NotNull(_plans.PowerBaseline);

        var nextBoot = new PlanCoordinator(
            _store,
            _tuning,
            new FakePowerPolicyService(),
            new FakeProcessScheduler(),
            _log,
            powerLimits: _limits,
            powerLimitsEnabled: () => true,
            boot: new FakeBootInfo(_boot.BootTimeUtc.AddHours(2)));

        Assert.Null(nextBoot.PowerBaseline);
        Assert.True(await nextBoot.ClearStalePowerBaselineAsync());
        Assert.Null(_store.Current.PowerLimitBaseline);
    }

    [Fact]
    public async Task Baseline_Survives_State_Roundtrip()
    {
        await _plans.DeclarePowerBaselineAsync(108, 90);

        var store = new StateStore(_directory, _log);
        await store.LoadAsync();

        Assert.Equal(108, store.Current.PowerLimitBaseline?.TdcAmps);
        Assert.Equal(90, store.Current.PowerLimitBaseline?.EdcAmps);
    }

    [Fact]
    public async Task Lower_Tdc_With_Baseline_Needs_No_Confirmation()
    {
        await _plans.DeclarePowerBaselineAsync(108, 90);
        var plan = await SeedAsync(new PowerLimitRequest(null, null, 60, null));

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0);

        Assert.Equal(PlanApplyState.Unknown, outcome.State);
        Assert.Equal("108", _plans.Entries.Single(entry => entry.Target == "cpu.power.limit.tdc").PreviousValue);
    }

    [Fact]
    public async Task Higher_Tdc_With_Baseline_Requires_Confirmation()
    {
        await _plans.DeclarePowerBaselineAsync(108, 90);
        var plan = await SeedAsync(new PowerLimitRequest(null, null, 120, null));

        var ex = await Assert.ThrowsAsync<CoreException>(() => _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0));

        Assert.Equal(ErrorCodes.PowerLimitRaiseConfirm, ex.Code);
        Assert.Contains("高于声明基线", ex.Message);
        Assert.Empty(_plans.Entries);
    }

    [Fact]
    public async Task Higher_Tdc_With_AllowRaise_Is_Applied()
    {
        await _plans.DeclarePowerBaselineAsync(108, 90);
        var plan = await SeedAsync(new PowerLimitRequest(null, null, 120, null));

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0, allowRaise: true);

        Assert.Equal(PlanApplyState.Unknown, outcome.State);
        Assert.Equal("120", _plans.Entries.Single(entry => entry.Target == "cpu.power.limit.tdc").DesiredValue);
        Assert.Equal(120, _plans.PowerBaseline?.TdcAmps);
    }

    [Fact]
    public async Task Edc_Without_Baseline_Requires_Confirmation()
    {
        var plan = await SeedAsync(new PowerLimitRequest(null, null, null, 50));

        var ex = await Assert.ThrowsAsync<CoreException>(() => _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0));
        Assert.Equal(ErrorCodes.PowerLimitRaiseConfirm, ex.Code);
        Assert.Contains("未声明 EDC 基线", ex.Message);

        var outcome = await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0, allowRaise: true);
        Assert.Equal(PlanApplyState.Unknown, outcome.State);
    }

    [Fact]
    public async Task Tdc_Without_Baseline_Uses_Fused_As_Reference()
    {
        // fake 的出厂熔断 TDC 是 180 A：120 A 在熔断之内直接放行，200 A 需要确认。
        var inside = await SeedAsync(new PowerLimitRequest(null, null, 120, null));
        var outcome = await _plans.ApplyAsync(inside.Id, "plan:" + inside.Id, 0);
        Assert.Equal(PlanApplyState.Unknown, outcome.State);

        var above = await SeedAsync(new PowerLimitRequest(null, null, 200, null), id: "cpu-power-2");
        var ex = await Assert.ThrowsAsync<CoreException>(() => _plans.ApplyAsync(above.Id, "plan:" + above.Id, 0));
        Assert.Equal(ErrorCodes.PowerLimitRaiseConfirm, ex.Code);
        Assert.Contains("高于出厂熔断", ex.Message);
    }

    [Fact]
    public async Task Revert_Bypasses_Raise_Guard_And_Advances_Shadow()
    {
        await _plans.DeclarePowerBaselineAsync(108, 90);
        var plan = await SeedAsync(new PowerLimitRequest(null, null, 60, null));
        await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0);

        // 回退要写回 108（> 当前影子 60），不得被拉高守卫拦。
        var reverted = await _plans.RevertPlanAsync(plan.Id);

        Assert.Contains(reverted, static target => target.Target == "cpu.power.limit.tdc" && target.Status == LedgerStatus.Reverted);
        Assert.Equal(108, _plans.PowerBaseline?.TdcAmps);

        // 影子已回到 108，再写 108 不算拉高，不需要确认。
        var again = await SeedAsync(new PowerLimitRequest(null, null, 108, null), id: "cpu-power-3");
        var outcome = await _plans.ApplyAsync(again.Id, "plan:" + again.Id, 0);
        Assert.Equal(PlanApplyState.Unknown, outcome.State);
    }

    [Fact]
    public async Task Resume_Reconcile_Marks_Unverified_Power_Limit_Unknown()
    {
        await _plans.DeclarePowerBaselineAsync(108, null);
        var plan = await SeedAsync(new PowerLimitRequest(null, null, 60, null));
        await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id, 0);

        var result = await _plans.ReconcileAfterResumeAsync();

        var tdc = _plans.Entries.Single(entry => entry.Target == "cpu.power.limit.tdc");
        Assert.Equal(LedgerStatus.Unknown, tdc.Status);
        Assert.Equal("该通道无回读，无法核对是否仍然生效。", tdc.Failure);

        // 与通用「读不到」文案区分：证明走的是新分支，不是 :277 的短路。
        Assert.NotEqual("系统恢复后无法读取实际值。", tdc.Failure);
        Assert.Contains(result.Details, static detail => detail.Contains("无回读通道，未核对"));
    }

    [Fact]
    public async Task Reacquire_Clears_Stale_Actual_Value()
    {
        await _plans.DeclarePowerBaselineAsync(108, null);
        var first = await SeedAsync(new PowerLimitRequest(null, null, 120, null), id: "p1");
        await _plans.ApplyAsync(first.Id, "plan:p1", 0, allowRaise: true);
        await _plans.RevertPlanAsync(first.Id);

        var second = await SeedAsync(new PowerLimitRequest(null, null, 60, null), id: "p2");
        var outcome = await _plans.ApplyAsync(second.Id, "plan:p2", 0);

        var tdc = _plans.Entries.Single(entry => entry.Target == "cpu.power.limit.tdc");
        Assert.Null(tdc.ActualValue);
        Assert.Equal("108", tdc.PreviousValue);
        Assert.Contains(outcome.Targets, static target => target.Target == "cpu.power.limit.tdc" && target.Actual is null);
    }

    private async Task<CpuTuningPlan> SeedAsync(PowerLimitRequest limits, int? co = null, string id = "cpu-power")
    {
        var plan = new CpuTuningPlan
        {
            Id = id,
            Name = "CPU Power",
            Revision = 1,
            Cores = co is { } offset ? [new CoreTuning { CoreIndex = 0, Offset = offset }] : [],
            PowerLimits = limits,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };
        await _store.UpdateAsync(document => document with
        {
            Plans = [.. document.Plans.Where(candidate => candidate.Id != plan.Id), plan],
        });
        return plan;
    }

    private sealed class FakeBootInfo(DateTimeOffset bootTime) : IBootInfo
    {
        public DateTimeOffset BootTimeUtc { get; } = bootTime;
    }
}
