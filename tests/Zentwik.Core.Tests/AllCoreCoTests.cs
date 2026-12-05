using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using Xunit;
using Zentwik.Core.Diagnostics;
using Zentwik.Contracts.Model;
using Zentwik.Platform.Fakes;

namespace Zentwik.Core.Tests;

/// <summary>
/// 全核 CO 快速路径（0x07）。核心约束：只有「纯 DefaultOffset、无覆盖、无 AutoOverride」才走它，
/// 任何差异都必须回到逐核 0x06，且写入后必须逐核回读比对。
/// </summary>
public sealed class AllCoreCoTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-allco-{Guid.NewGuid():N}");
    private DiagnosticLog _log = null!;
    private StateStore _store = null!;
    private FakeCpuTuningProvider _tuning = null!;
    private PlanService _plans = null!;

    public async Task InitializeAsync()
    {
        _log = new DiagnosticLog(_directory, echoToConsole: false);
        _store = new StateStore(_directory, _log);
        await _store.LoadAsync();

        _tuning = new FakeCpuTuningProvider(8, 4);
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

    private async Task<PlanApplyOutcome> ApplyAsync(CpuTuningPlan plan)
    {
        await _store.UpdateAsync(document => document with { Plans = [plan] });
        return await _plans.ApplyAsync(plan.Id, "plan:" + plan.Id);
    }

    private static CpuTuningPlan Plan(string id = "co-plan") => new()
    {
        Id = id,
        Name = id,
        CreatedAt = DateTimeOffset.Now,
        UpdatedAt = DateTimeOffset.Now,
    };

    [Fact]
    public async Task Pure_Default_Offset_Uses_AllCore_Path()
    {
        var outcome = await ApplyAsync(Plan() with { DefaultOffset = -10 });

        Assert.Equal(PlanApplyState.Applied, outcome.State);
        Assert.Equal([-10], _tuning.AllCoreWrites);
        Assert.Equal(0, _tuning.OffsetWrites);

        var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cpu.co.0"));
        Assert.Equal(LedgerStatus.Applied, entry.Status);
        Assert.Equal("-10", entry.ActualValue);
    }

    [Fact]
    public async Task Single_Core_Override_Falls_Back_To_Per_Core()
    {
        var plan = Plan() with
        {
            DefaultOffset = -10,
            Cores = [new CoreTuning { CoreIndex = 3, Offset = -25 }],
        };

        var outcome = await ApplyAsync(plan);

        Assert.Empty(_tuning.AllCoreWrites);
        Assert.True(_tuning.OffsetWrites > 0);
        Assert.Equal(PlanApplyState.Applied, outcome.State);
    }

    [Fact]
    public async Task AutoOverride_Core_Falls_Back_To_Per_Core()
    {
        var plan = Plan() with
        {
            DefaultOffset = -10,
            Cores = [new CoreTuning { CoreIndex = 1, Auto = true }],
        };

        await ApplyAsync(plan);

        // 走 0x07 会把设为 auto 的核也刷成 -10，所以必须退回逐核。
        Assert.Empty(_tuning.AllCoreWrites);
    }

    [Fact]
    public async Task Ccd_Override_Falls_Back_To_Per_Core()
    {
        var plan = Plan() with
        {
            DefaultOffset = -10,
            CcdOffsets = new Dictionary<int, int> { [1] = -20 },
        };

        await ApplyAsync(plan);

        Assert.Empty(_tuning.AllCoreWrites);
    }

    [Fact]
    public async Task Readback_Mismatch_After_AllCore_Is_Failed()
    {
        _tuning.AllCoreCoIgnored = true;

        var outcome = await ApplyAsync(Plan() with { DefaultOffset = -10 });

        Assert.NotEqual(PlanApplyState.Applied, outcome.State);
        var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cpu.co.0"));
        Assert.Equal(LedgerStatus.Failed, entry.Status);
    }
}
