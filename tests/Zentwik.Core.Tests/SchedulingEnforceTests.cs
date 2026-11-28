using Xunit;
using Zentwik.Core.Diagnostics;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Domain.Plans;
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

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-enforce-{Guid.NewGuid():N}");
    private DiagnosticLog _log = null!;
    private StateStore _store = null!;
    private FakeProcessScheduler _scheduler = null!;
    private PlanCoordinator _plans = null!;

    public async Task InitializeAsync()
    {
        _log = new DiagnosticLog(_directory, echoToConsole: false);
        _store = new StateStore(_directory, _log);
        await _store.LoadAsync();

        _scheduler = new FakeProcessScheduler(new ProcessTarget(Pid, "demo"));
        _plans = new PlanCoordinator(
            _store,
            new FakeCpuTuningProvider(4),
            new FakePowerPolicyService(),
            _scheduler,
            _log);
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

    private async Task ApplyAsync(string? mask, string? cpuSets, string planId)
    {
        var plan = new SchedulingPlan
        {
            Id = planId,
            Name = planId,
            Rules = [new SchedulingRule { ProcessMatch = "demo", CpuMask = mask, CpuSets = cpuSets, Enforce = true }],
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };

        await _store.UpdateAsync(document => document with
        {
            Plans = [.. document.Plans.Where(candidate => candidate.Id != planId), plan],
        });
        await _plans.ApplyAsync(planId, "plan:" + planId, 0);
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
    public async Task Rule_With_Both_Sides_Does_Not_Clear_Either()
    {
        await ApplyAsync("0xF", null, "mask-plan");

        // 同时给两侧 = 叠加取交集，不能清任何一侧，否则会每轮互相擦除。
        await ApplyAsync("0xF", "0-3", "both-plan");

        Assert.Empty(_scheduler.ClearedAffinity);
    }
}
