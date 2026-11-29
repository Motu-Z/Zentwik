using Xunit;
using Zentwik.Contracts.Dto;
using Zentwik.Core.Diagnostics;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Domain.Ownership;
using Zentwik.Domain.Plans;
using Zentwik.Platform;
using Zentwik.Platform.Fakes;

namespace Zentwik.Core.Tests;

/// <summary>
/// 路径 A（界面直接写硬件）：Owner=User + Restorable=false + Source=ui:direct，
/// 与路径 B（方案）靠 Owner 字段隔离，场景不得覆盖。
/// 全部为 Fake 级验证，本机未做真机写入。
/// </summary>
public sealed class DirectHardwareWriteTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-direct-{Guid.NewGuid():N}");
    private DiagnosticLog _log = null!;
    private StateStore _store = null!;
    private FakeCpuTuningProvider _tuning = null!;
    private FakeIntelTuningProvider _intel = null!;
    private PlanCoordinator _plans = null!;

    public async Task InitializeAsync()
    {
        _log = new DiagnosticLog(_directory, echoToConsole: false);
        _store = new StateStore(_directory, _log);
        await _store.LoadAsync();

        _tuning = new FakeCpuTuningProvider(8, 4);
        _intel = new FakeIntelTuningProvider();
        _plans = new PlanCoordinator(_store, _tuning, new FakePowerPolicyService(), new FakeProcessScheduler(), _log, _intel);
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

    private static CoWriteRequest Co(params (int Core, int Offset)[] cores) =>
        new([.. cores.Select(static pair => new CoreOffsetDto(pair.Core, pair.Offset, null))]);

    private int OffsetOf(int core)
    {
        Assert.True(_tuning.TryReadOffsets(out var offsets, out var error), error);
        return offsets.Single(offset => offset.Core == core).Offset;
    }

    [Fact]
    public async Task CoWrite_Uniform_All_Cores_Uses_07_And_Records_User_Ownership()
    {
        var result = await _plans.WriteCoOnceAsync(Co((0, -10), (1, -10), (2, -10), (3, -10), (4, -10), (5, -10), (6, -10), (7, -10)));

        Assert.True(result.Success, result.Error);
        // 全核同值必须走 0x07，不能偷偷逐核写。
        Assert.Single(_tuning.AllCoreWrites);
        Assert.Equal(0, _tuning.OffsetWrites);

        var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cpu.co.0"));
        Assert.Equal(OwnerKind.User, entry.Owner);
        Assert.False(entry.Restorable);
        Assert.Equal("ui:direct", entry.Source);
        Assert.Equal("-10", entry.ActualValue);
        Assert.Equal("0", entry.PreviousValue);
        Assert.Equal(-10, OffsetOf(0));
    }

    [Fact]
    public async Task CoWrite_Mixed_Values_Falls_Back_To_Per_Core()
    {
        var result = await _plans.WriteCoOnceAsync(Co((0, -10), (1, -20)));

        Assert.True(result.Success, result.Error);
        Assert.Empty(_tuning.AllCoreWrites);
        Assert.Equal(2, _tuning.OffsetWrites);
        Assert.Equal(-10, OffsetOf(0));
        Assert.Equal(-20, OffsetOf(1));
    }

    [Fact]
    public async Task CoWrite_Readback_Mismatch_Is_Failed_Not_Applied()
    {
        // 0x07 返回成功但核值没变：只有回读能发现。必须请求全部 8 个核才会走 0x07。
        _tuning.AllCoreCoIgnored = true;

        var result = await _plans.WriteCoOnceAsync(
            Co((0, -10), (1, -10), (2, -10), (3, -10), (4, -10), (5, -10), (6, -10), (7, -10)));

        Assert.False(result.Success);
        var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cpu.co.0"));
        Assert.Equal(LedgerStatus.Failed, entry.Status);
        Assert.Equal(OwnerKind.User, entry.Owner);
        Assert.Equal(0, OffsetOf(0));
    }

    [Fact]
    public async Task CoWrite_Out_Of_L2_Is_Rejected_Before_Any_Write()
    {
        var result = await _plans.WriteCoOnceAsync(Co((0, -80)));

        Assert.False(result.Success);
        Assert.Equal(0, _tuning.OffsetWrites);
        Assert.Empty(_tuning.AllCoreWrites);
        Assert.Null(_plans.Ledger.Get("cpu.co.0"));
    }

    [Fact]
    public async Task Scene_Or_Plan_Apply_Cannot_Overwrite_User_Direct_Write()
    {
        await _plans.WriteCoOnceAsync(Co((0, -10), (1, -10), (2, -10), (3, -10), (4, -10), (5, -10), (6, -10), (7, -10)));

        var plan = new CpuTuningPlan
        {
            Id = "scene-plan",
            Name = "场景方案",
            DefaultOffset = -30,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };
        await _store.UpdateAsync(document => document with { Plans = [plan] });

        var outcome = await _plans.ApplyAsync(plan.Id, "scene:auto", 0);

        Assert.Equal(PlanApplyState.NotApplied, outcome.State);
        Assert.All(outcome.Targets, static target => Assert.Equal(LedgerStatus.Skipped, target.Status));
        // 硬件保持用户手调值，账本仍归用户。
        Assert.Equal(-10, OffsetOf(0));
        Assert.Equal(OwnerKind.User, Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cpu.co.0")).Owner);
    }

    [Fact]
    public async Task FMaxWrite_Success_Records_User_Ownership()
    {
        _tuning.FMaxMhz = 5000;

        var result = await _plans.WriteFMaxOnceAsync(5200);

        Assert.True(result.Success, result.Error);
        Assert.Equal(5200, result.ActualMhz);
        var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cpu.fmax"));
        Assert.Equal(OwnerKind.User, entry.Owner);
        Assert.False(entry.Restorable);
        Assert.Equal("ui:direct", entry.Source);
    }

    [Fact]
    public async Task FMaxWrite_Clamped_By_Firmware_Is_Failed_With_Actual_Value()
    {
        _tuning.FMaxMhz = 5000;

        // 4000 低于固件下限 4450：属于「越过阈值后被钳回」，必须报失败并带上实际值。
        var result = await _plans.WriteFMaxOnceAsync(4000);

        Assert.False(result.Success);
        Assert.Equal(4450, result.ActualMhz);
        Assert.Contains("4450", result.Error);
        Assert.Equal(LedgerStatus.Failed, Assert.IsType<LedgerEntry>(_plans.Ledger.Get("cpu.fmax")).Status);
    }

    [Fact]
    public async Task IntelWrite_Writes_Three_Planes_And_Turbo_Ratios()
    {
        var result = await _plans.WriteIntelOnceAsync(new IntelWriteRequest(-60, -20, -30, [40, 40, 38, 38, 36, 36, 36, 36]));

        Assert.True(result.Success, result.Error);
        Assert.Equal(-60, result.CoreMillivolts);
        Assert.Equal(-20, result.GraphicsMillivolts);
        Assert.Equal(-30, result.CacheMillivolts);
        Assert.Equal([40, 40, 38, 38, 36, 36, 36, 36], result.TurboRatios!);

        foreach (var target in new[] { "cpu.intel.voltage", "cpu.intel.gt", "cpu.intel.cache", "cpu.intel.turbo" })
        {
            var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get(target));
            Assert.Equal(OwnerKind.User, entry.Owner);
            Assert.False(entry.Restorable);
        }
    }

    [Fact]
    public async Task IntelWrite_Rejects_More_Than_Eight_Ratios()
    {
        var result = await _plans.WriteIntelOnceAsync(
            new IntelWriteRequest(null, null, null, [40, 40, 40, 40, 40, 40, 40, 40, 40]));

        Assert.False(result.Success);
        Assert.NotNull(result.Error);
        // 一个平面都没写，账本里不应留下任何东西。
        Assert.Null(_plans.Ledger.Get("cpu.intel.voltage"));
        Assert.Null(_plans.Ledger.Get("cpu.intel.turbo"));
    }

    [Fact]
    public async Task IntelWrite_Without_Provider_Is_Rejected()
    {
        var amdOnly = new PlanCoordinator(_store, _tuning, new FakePowerPolicyService(), new FakeProcessScheduler(), _log);

        var result = await amdOnly.WriteIntelOnceAsync(new IntelWriteRequest(-50, null, null, null));

        Assert.False(result.Success);
        Assert.Contains("Intel", result.Error);
    }
}
