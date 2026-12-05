using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using Xunit;
using Zentwik.Contracts.Dto;
using Zentwik.Core.Diagnostics;
using Zentwik.Contracts.Model;
using Zentwik.Platform.Fakes;

namespace Zentwik.Core.Tests;

/// <summary>
/// 运行时 OC 直写（RSMU 0x5D/0x5F/0x61/0x5B）。除 PBO Scalar 外都没有回读通道，
/// 所以这里只钉「命令被接受 + 账本记 Owner=User」，不假装验证了「已生效」。
/// 全部为 Fake 级验证，本机未做任何 OC 真机写入。
/// </summary>
public sealed class OcWriteTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-oc-{Guid.NewGuid():N}");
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
        _plans = new PlanService(
            _store,
            _tuning,
            new FakePowerPolicyService(),
            new FakeProcessScheduler(),
            _log,
            new FakeIntelTuningProvider());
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
    public async Task Oc_Writes_Are_Applied_And_Recorded_As_User_Owned()
    {
        var result = await _plans.WriteOcOnceAsync(
            new OcWriteRequest(OcMode: true, AllCoreMhz: 4200, PerCoreMask: null, PerCoreMhz: null, CpuMillivolts: 1200, PboScalar: 150));

        Assert.True(result.Success, result.Error);
        Assert.Equal(4, result.Accepted.Count);
        Assert.Empty(result.Failed);

        Assert.True(_tuning.OcModeEnabled);
        Assert.Equal(4200, _tuning.OcAllCoreMhz);
        Assert.Equal(1200, _tuning.OcCpuMillivolts);
        Assert.Equal(150, _tuning.PboScalar);

        foreach (var target in new[] { "cpu.oc.mode", "cpu.oc.freq.all", "cpu.oc.vid", "cpu.oc.pbscalar" })
        {
            var entry = Assert.IsType<LedgerEntry>(_plans.Ledger.Get(target));
            Assert.Equal("ui:direct", entry.Source);
            // 直写不承诺可恢复：没有可靠的回读/还原路径就不该标 Restorable。
            Assert.False(entry.Restorable);
        }
    }

    [Fact]
    public async Task Unavailable_Channel_Is_Reported_As_Failed_Not_Silently_Skipped()
    {
        _tuning.OcChannelAvailable = false;

        var result = await _plans.WriteOcOnceAsync(
            new OcWriteRequest(OcMode: true, AllCoreMhz: null, PerCoreMask: null, PerCoreMhz: null, CpuMillivolts: null, PboScalar: null));

        Assert.False(result.Success);
        Assert.Contains("OC 消息表", result.Error);
        Assert.Null(_plans.Ledger.Get("cpu.oc.mode"));
    }

    [Fact]
    public async Task Firmware_Ignoring_Writes_Leaves_Pbo_Scalar_Mismatch_Visible()
    {
        // 固件接受 0x5B 但 0x6D 回读仍是旧值：这一项必须判失败，不能记成功。
        _tuning.PboScalar = 100;
        _tuning.IgnoreOcWrites = true;

        var result = await _plans.WriteOcOnceAsync(
            new OcWriteRequest(OcMode: null, AllCoreMhz: null, PerCoreMask: null, PerCoreMhz: null, CpuMillivolts: null, PboScalar: 200));

        Assert.False(result.Success);
        Assert.Contains("PBO Scalar", result.Error);
        Assert.Equal(100, _tuning.PboScalar);
    }

    [Fact]
    public async Task Empty_Request_Is_Rejected()
    {
        var result = await _plans.WriteOcOnceAsync(
            new OcWriteRequest(OcMode: null, AllCoreMhz: null, PerCoreMask: null, PerCoreMhz: null, CpuMillivolts: null, PboScalar: null));

        Assert.False(result.Success);
        Assert.Equal("没有指定要写入的项。", result.Error);
    }

    [Fact]
    public async Task PerCore_Without_Mask_Is_Rejected()
    {
        var result = await _plans.WriteOcOnceAsync(
            new OcWriteRequest(OcMode: null, AllCoreMhz: null, PerCoreMask: null, PerCoreMhz: 4000, CpuMillivolts: null, PboScalar: null));

        Assert.False(result.Success);
        Assert.Contains("核掩码", result.Error);
    }
}
