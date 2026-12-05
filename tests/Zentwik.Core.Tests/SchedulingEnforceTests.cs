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
/// D-02：切换类型先清另一侧（<c>AI_WORK_RULES.md:73</c>）。
/// 只能通过方案应用观察——清理发生在写另一侧之前。
/// </summary>
public sealed class SchedulingEnforceTests : IAsyncLifetime
{
    private const int Pid = 7777;

    /// <summary>可推进的时钟：退避按 2/4/8… 秒排期，测试里不能真的等。</summary>
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-enforce-{Guid.NewGuid():N}");
    private readonly ManualClock _clock = new();
    private DiagnosticLog _log = null!;
    private StateStore _store = null!;
    private FakeProcessScheduler _scheduler = null!;
    private PlanService _plans = null!;

    public async Task InitializeAsync()
    {
        _log = new DiagnosticLog(_directory, echoToConsole: false);
        _store = new StateStore(_directory, _log);
        await _store.LoadAsync();

        _scheduler = new FakeProcessScheduler(new ProcessTarget(Pid, "demo"));
        _plans = new PlanService(
            _store,
            new FakeCpuTuningProvider(4),
            new FakePowerPolicyService(),
            _scheduler,
            _log,
            clock: _clock);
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

    private async Task ApplyAsync(string? mask, string? cpuSets, string planId, bool enabled = true)
    {
        var plan = new SchedulingPlan
        {
            Id = planId,
            Name = planId,
            Rules = [new SchedulingRule { ProcessMatch = "demo", CpuMask = mask, CpuSets = cpuSets, Enforce = true, Enabled = enabled }],
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };

        await _store.UpdateAsync(document => document with
        {
            Plans = [.. document.Plans.Where(candidate => candidate.Id != planId), plan],
        });
        await _plans.ApplyAsync(planId, "plan:" + planId);
    }

    [Fact]
    public async Task Switching_From_Mask_To_CpuSets_Clears_Our_Affinity_First()
    {
        await ApplyAsync("0xF", null, "mask-plan");
        Assert.NotEmpty(_scheduler.Applied);

        await ApplyAsync(null, "0-3", "sets-plan");

        Assert.Contains(Pid, _scheduler.ClearedAffinity);
    }

    [Fact]
    public async Task Failing_Write_Backs_Off_Instead_Of_Hammering_Every_Tick()
    {
        // 先成功应用一次：Enforce 只接管 LastApply 为 Applied/Partial 的方案。
        await ApplyAsync("0xF", null, "mask-plan");
        var baseline = _scheduler.ApplyAttempts;

        // 进程被外部改回宽掩码（漂移），且此后写入一律被拒（模拟受保护进程）。
        _scheduler.SetProcessState(Pid, cpuMask: "0x3");
        _scheduler.FailWrites = true;

        await _plans.EnforceSchedulingAsync(null);
        var afterFirst = _scheduler.ApplyAttempts;
        Assert.Equal(baseline + 1, afterFirst);

        // 未到 2 秒：本轮应被退避跳过，不再打一次失败。
        await _plans.EnforceSchedulingAsync(null);
        Assert.Equal(afterFirst, _scheduler.ApplyAttempts);

        // 过了 2 秒才允许再试。
        _clock.Advance(TimeSpan.FromSeconds(2));
        await _plans.EnforceSchedulingAsync(null);
        Assert.Equal(afterFirst + 1, _scheduler.ApplyAttempts);
    }

    [Fact]
    public async Task Rule_With_Both_Sides_Does_Not_Clear_Either()
    {
        await ApplyAsync("0xF", null, "mask-plan");

        // 同时给两侧 = 叠加取交集，不能清任何一侧，否则会每轮互相擦除。
        await ApplyAsync("0xF", "0-3", "both-plan");

        Assert.Empty(_scheduler.ClearedAffinity);
    }

    /// <summary>
    /// 禁用规则 = 存着但不生效：应用时不写、持续监控时也不写。
    /// 旧版 schedules.json 的「启用/停用」就是这个语义，切存储时不能丢。
    /// </summary>
    [Fact]
    public async Task Disabled_Rule_Is_Not_Applied()
    {
        await ApplyAsync("0xF", null, "disabled-plan", enabled: false);

        Assert.Empty(_scheduler.Applied);
    }

    /// <summary>把已生效的规则关掉：下一轮监控必须交还控制权，而不是继续按旧值压着。</summary>
    [Fact]
    public async Task Disabling_A_Rule_Releases_Its_Hold()
    {
        await ApplyAsync("0xF", null, "mask-plan");

        _scheduler.TryRead(Pid, out var applied, out _, out _);
        Assert.Equal("0xF", applied);

        // 规则仍在方案里，只是被关掉 —— 这正是「先存着、暂时不想生效」。
        await _store.UpdateAsync(document => document with
        {
            Plans = [.. document.Plans.Select(plan => plan is SchedulingPlan sched
                ? sched with { Rules = [.. sched.Rules.Select(rule => rule with { Enabled = false })] }
                : plan)],
        });

        await _plans.EnforceSchedulingAsync(null);

        _scheduler.TryRead(Pid, out var restored, out _, out _);
        Assert.Equal("0x3", restored);
        Assert.DoesNotContain(_plans.Bindings, binding =>
            binding.Pid == Pid && binding.Affinity is not null);
    }
}
