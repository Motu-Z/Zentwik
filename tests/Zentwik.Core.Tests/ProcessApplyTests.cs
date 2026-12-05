using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using Xunit;
using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Protocol;
using Zentwik.Core.Diagnostics;
using Zentwik.Contracts.Model;
using Zentwik.Platform;
using Zentwik.Platform.Fakes;

namespace Zentwik.Core.Tests;

/// <summary>
/// 进程单次下发。核心是两条：PID 复用必须拒绝；下发后记为用户接管，
/// 后台 watcher 因此不会把用户的临时调整覆盖掉。
/// </summary>
public sealed class ProcessApplyTests : IAsyncLifetime
{
    private const int Pid = 4242;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-proc-{Guid.NewGuid():N}");
    private DiagnosticLog _log = null!;
    private StateStore _store = null!;
    private FakeProcessScheduler _scheduler = null!;
    private PlanService _plans = null!;
    private long _startTicks;

    public async Task InitializeAsync()
    {
        _log = new DiagnosticLog(_directory, echoToConsole: false);
        _store = new StateStore(_directory, _log);
        await _store.LoadAsync();

        _scheduler = new FakeProcessScheduler(new ProcessTarget(Pid, "demo"));
        _scheduler.TryGetStartTicks(Pid, out _startTicks);

        _plans = new PlanService(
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

    [Fact]
    public async Task Apply_Records_User_Takeover_And_Blocks_Enforcement()
    {
        var result = await _plans.ApplyProcessOnceAsync(
            new ProcessApplyRequest(Pid, _startTicks, "0xF", "High", null, Clear: false));

        Assert.True(result.Success, result.Error);
        Assert.Equal("0xF", result.CpuMask);

        var claim = Assert.IsType<BindingClaim>(_plans.Bindings.Single(binding => binding.Pid == Pid).Affinity);
        Assert.Equal("user", claim.Source);
        Assert.Equal(LedgerStatus.Applied, claim.Status);
        Assert.Equal("0xF", claim.Actual);
    }

    [Fact]
    public async Task Apply_Rejects_Reused_Pid()
    {
        var ex = await Assert.ThrowsAsync<CoreException>(() => _plans.ApplyProcessOnceAsync(
            new ProcessApplyRequest(Pid, _startTicks + 1, "0xF", null, null, Clear: false)));

        Assert.Equal(ErrorCodes.ProcessStale, ex.Code);
        Assert.Empty(_plans.Ledger.Entries);
        Assert.Empty(_plans.Bindings);
        Assert.Empty(_scheduler.Applied);
    }

    [Fact]
    public async Task Clear_Returns_Ownership_To_Rules()
    {
        await _plans.ApplyProcessOnceAsync(
            new ProcessApplyRequest(Pid, _startTicks, "0xF", "High", null, Clear: false));

        var cleared = await _plans.ApplyProcessOnceAsync(
            new ProcessApplyRequest(Pid, _startTicks, null, null, null, Clear: true));

        Assert.True(cleared.Success, cleared.Error);
        Assert.Contains(Pid, _scheduler.ClearedAffinity);

        // 清除后接管项直接解绑，下一次规则评估再按方案下发。
        Assert.Null(_plans.Bindings.FirstOrDefault(binding => binding.Pid == Pid)?.Affinity);
        Assert.Null(_plans.Bindings.FirstOrDefault(binding => binding.Pid == Pid)?.Priority);
    }

    [Fact]
    public async Task Apply_With_Nothing_Specified_Fails_Without_Touching_Ledger()
    {
        var result = await _plans.ApplyProcessOnceAsync(
            new ProcessApplyRequest(Pid, _startTicks, null, null, null, Clear: false));

        Assert.False(result.Success);
        Assert.Empty(_plans.Ledger.Entries);
    }
}
