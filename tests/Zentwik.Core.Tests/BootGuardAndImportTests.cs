using System.Text.Json;
using Xunit;
using Zentwik.Contracts.Json;
using Zentwik.Contracts.Protocol;
using Zentwik.Core.Diagnostics;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Domain.Persistence;
using Zentwik.Domain.Plans;
using Zentwik.Domain.Power;
using Zentwik.Domain.Scenes;
using Zentwik.Domain.Settings;
using Zentwik.Platform;
using Zentwik.Platform.Fakes;

namespace Zentwik.Core.Tests;

/// <summary>
/// 开机静默重放 + 启动护栏 + 掩码库 + 旧数据导入。
/// 共同前提：这四条都会在用户看不见的时候改配置或硬件，错一次就是「下次开机还是错的」。
/// </summary>
public sealed class BootGuardAndImportTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-boot-{Guid.NewGuid():N}");
    private DiagnosticLog _log = null!;
    private StateStore _store = null!;
    private FakeCpuTuningProvider _tuning = null!;
    private PlanCoordinator _plans = null!;
    private BootGuard _guard = null!;

    public async Task InitializeAsync()
    {
        _log = new DiagnosticLog(_directory, echoToConsole: false);
        _store = new StateStore(_directory, _log);
        await _store.LoadAsync();

        _tuning = new FakeCpuTuningProvider(4);
        _plans = new PlanCoordinator(_store, _tuning, new FakePowerPolicyService(), new FakeProcessScheduler(), _log);
        _guard = new BootGuard(_directory, _log);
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
    public void Guard_Blocks_After_Three_Unfinished_Writes()
    {
        for (var i = 0; i < BootGuard.MaxConsecutiveFailures; i++)
        {
            var snapshot = _guard.Enter();
            Assert.False(snapshot.Blocked);
            _guard.BeginWrite();

            // 不调 MarkHealthy：模拟蓝屏/断电后没走完。
        }

        var blocked = _guard.Enter();
        Assert.True(blocked.Blocked);
        Assert.Equal(BootGuard.MaxConsecutiveFailures, blocked.Failures);
        Assert.True(_guard.Read().Blocked);
    }

    [Fact]
    public void MarkHealthy_Clears_Counters()
    {
        _guard.Enter();
        _guard.BeginWrite();
        _guard.Enter();
        Assert.Equal(1, _guard.Read().Failures);

        _guard.MarkHealthy();

        var status = _guard.Read();
        Assert.Equal(0, status.Failures);
        Assert.False(status.Blocked);
        Assert.Null(status.BlockedAt);
    }

    [Fact]
    public async Task Startup_Replays_Saved_Tuning()
    {
        var plan = await SeedPlanAsync();
        await _plans.ApplyAsync(plan.Id, $"plan:{plan.Id}", 0);

        SimulateReboot();

        var startup = new StartupTuning(_store, _plans, _guard, _log);
        var outcome = await startup.ApplyAsync(_store.Current.Settings);

        Assert.True(outcome.Executed);
        Assert.Equal(1, outcome.Applied);
        Assert.True(_tuning.TryReadOffsets(out var offsets, out _));
        Assert.Equal(-25, offsets.Single(static offset => offset.Core == 0).Offset);
        Assert.Equal(0, _guard.Read().Failures);
    }

    [Fact]
    public async Task Startup_Skips_When_AutoApply_Turned_Off()
    {
        var plan = await SeedPlanAsync();
        await _plans.ApplyAsync(plan.Id, $"plan:{plan.Id}", 0);
        SimulateReboot();

        var startup = new StartupTuning(_store, _plans, _guard, _log);
        var outcome = await startup.ApplyAsync(_store.Current.Settings with { AutoApplyTuning = false });

        Assert.False(outcome.Executed);
        Assert.Contains("已关闭", outcome.Reason);
        Assert.True(_tuning.TryReadOffsets(out var offsets, out _));
        Assert.Equal(0, offsets.Single(static offset => offset.Core == 0).Offset);
    }

    [Fact]
    public async Task Startup_Skips_When_Guard_Blocked_And_Keeps_Data()
    {
        var plan = await SeedPlanAsync();
        await _plans.ApplyAsync(plan.Id, $"plan:{plan.Id}", 0);

        for (var i = 0; i < BootGuard.MaxConsecutiveFailures; i++)
        {
            _guard.Enter();
            _guard.BeginWrite();
        }

        SimulateReboot();

        var startup = new StartupTuning(_store, _plans, _guard, _log);
        var outcome = await startup.ApplyAsync(_store.Current.Settings);

        Assert.False(outcome.Executed);
        Assert.Equal(1, outcome.Blocked);
        Assert.True(_tuning.TryReadOffsets(out var offsets, out _));
        Assert.Equal(0, offsets.Single(static offset => offset.Core == 0).Offset);
        Assert.Single(_store.Current.Plans);
    }

    [Fact]
    public async Task Startup_Drops_Power_Limits_From_Replay()
    {
        var plan = new CpuTuningPlan
        {
            Id = "cpu-power",
            Name = "CPU + 功耗墙",
            Cores = [new CoreTuning { CoreIndex = 0, Offset = -20 }],
            PowerLimits = new PowerLimitRequest(FastWatts: 90, SlowWatts: 120, TdcAmps: null, EdcAmps: null),
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };

        var limits = new FakePowerLimitProvider();
        var coordinator = new PlanCoordinator(
            _store,
            _tuning,
            new FakePowerPolicyService(),
            new FakeProcessScheduler(),
            _log,
            powerLimits: limits);

        await _store.UpdateAsync(document => document with { Plans = [plan] });
        await coordinator.ApplyAsync(plan.Id, $"plan:{plan.Id}", 0, allowRaise: true);

        SimulateReboot();

        var replayed = await coordinator.ApplyBootTuningAsync(plan.Id);

        // CO 重放了，功耗墙没有：重启后固件已复位，静默拉高没有依据。
        Assert.DoesNotContain(replayed.Targets, static target => target.Target.StartsWith("cpu.power.limit", StringComparison.Ordinal));
        Assert.True(_tuning.TryReadOffsets(out var offsets, out _));
        Assert.Equal(-20, offsets.Single(static offset => offset.Core == 0).Offset);
    }

    [Fact]
    public async Task Startup_Skips_Plans_Owned_By_A_Scene()
    {
        var plan = await SeedPlanAsync();
        await _plans.ApplyAsync(plan.Id, $"scene:{plan.Id}", 10);
        SimulateReboot();

        var startup = new StartupTuning(_store, _plans, _guard, _log);
        var outcome = await startup.ApplyAsync(_store.Current.Settings);

        // 场景持有的写入由场景自己维持：重放抢走所有权会让场景退出时回退不到。
        Assert.False(outcome.Executed);
        Assert.True(_tuning.TryReadOffsets(out var offsets, out _));
        Assert.Equal(0, offsets.Single(static offset => offset.Core == 0).Offset);
    }

    [Fact]
    public async Task Mask_Library_Enforces_Name_Uniqueness_And_Reports_List()
    {
        var library = new MaskLibrary(_store);

        var afterFirst = await library.UpsertAsync(null, "纯大核", "0xFF", null);
        Assert.Single(afterFirst);
        Assert.Equal("0xFF", afterFirst[0].Mask);

        var duplicate = await Assert.ThrowsAsync<CoreException>(
            () => library.UpsertAsync(null, "纯大核", "0xF0", null));
        Assert.Equal(ErrorCodes.PayloadInvalid, duplicate.Code);

        var renamed = await library.UpsertAsync(afterFirst[0].Id, "纯大核 2", "0x0F", "affinityMask");
        Assert.Single(renamed);
        Assert.Equal("0xF", renamed[0].Mask);
        Assert.Equal("affinityMask", renamed[0].Type);

        var empty = await library.DeleteAsync(afterFirst[0].Id);
        Assert.Empty(empty);
    }

    [Fact]
    public async Task Mask_Library_Rejects_Zero_Bitmap_And_Long_Names()
    {
        var library = new MaskLibrary(_store);

        await Assert.ThrowsAsync<CoreException>(() => library.UpsertAsync(null, "空掩码", "0x0", null));
        await Assert.ThrowsAsync<CoreException>(() => library.UpsertAsync(null, "这个名称明显太长了超过上限", "0xF", null));
    }

    [Fact]
    public async Task Legacy_Import_Maps_Plans_Schedules_And_Masks()
    {
        var legacy = Path.Combine(_directory, "legacy");
        Directory.CreateDirectory(legacy);

        Write(legacy, "plans.json", """
        {
          "Plans": [
            {
              "Id": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "Name": "日常",
              "Kind": 0,
              "UpdatedAt": "2026-11-12T13:44:05.9310309+08:00",
              "CurveOptimizer": [-18, -22, 0, 0],
              "FMaxMHz": 4450,
              "ScheduleRules": []
            },
            {
              "Id": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
              "Name": "调度",
              "Kind": 1,
              "CurveOptimizer": [],
              "FMaxMHz": 0,
              "ScheduleRules": [
                {
                  "Id": "rrrrrrrrrrrrrrrrrrrrrrrrrrrrrrrr",
                  "Name": "msedge.exe",
                  "Target": 3,
                  "MaskId": "mmmmmmmmmmmmmmmmmmmmmmmmmmmmmmmm",
                  "TargetMask": "0xFFFF0000",
                  "Path": "",
                  "MaskName": "CCD1",
                  "Priority": "Normal",
                  "BindType": 0,
                  "Enabled": true
                }
              ]
            }
          ]
        }
        """);

        Write(legacy, "masks.json", """
        [
          { "Id": "cccccccccccccccccccccccccccccccc", "Name": "纯大核", "Mask": "0xFF", "Type": 0, "Preset": false }
        ]
        """);

        Write(legacy, "scenarios.json", """
        {
          "Enabled": true,
          "Rules": [
            {
              "Id": "ssssssssssssssssssssssssssssssss",
              "Trigger": 0,
              "Argument": "helldivers2.exe",
              "ProfileId": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "MaskId": "",
              "PowerSchemeId": "",
              "Priority": 10,
              "Enabled": true
            }
          ]
        }
        """);

        Write(legacy, "ui-settings.json", """
        {
          "SmartAntiBrick": true,
          "SmartHibernateAware": false,
          "ToastDurationSeconds": 3,
          "Startup": 1,
          "CloseBehavior": 0,
          "AutoApplyTuning": true,
          "WatchProcesses": false,
          "ErrorBubble": true,
          "NotifyOnTraySuccess": false,
          "ShowHintText": false
        }
        """);

        var result = await new LegacyImport(_store, _log).RunAsync(legacy, dryRun: false);

        Assert.Equal(2, result.Plans);
        Assert.Equal(1, result.Scenes);
        Assert.Equal(2, result.Masks);
        Assert.True(result.SettingsUpdated);

        var tuning = Assert.IsType<CpuTuningPlan>(_store.Current.Plans[0]);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", tuning.Id);
        Assert.Equal(-18, tuning.Cores[0].Offset);
        Assert.Equal(4450, tuning.FMaxLimitMhz);

        var scheduling = Assert.IsType<SchedulingPlan>(_store.Current.Plans[1]);
        var rule = Assert.Single(scheduling.Rules);
        Assert.Equal("msedge.exe", rule.ProcessMatch);
        Assert.Equal("0xFFFF0000", rule.CpuMask);
        Assert.Equal("Normal", rule.Priority);

        var scene = Assert.Single(_store.Current.Scenes);
        Assert.Equal(SceneTriggerKinds.Process, scene.Triggers[0].Kind);
        Assert.Equal("helldivers2.exe", scene.Triggers[0].Argument);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Assert.Single(scene.Actions).PlanId);

        Assert.Equal("WorkerOnly", _store.Current.Settings.Startup);
        Assert.Equal("Tray", _store.Current.Settings.CloseBehavior);
        Assert.False(_store.Current.Settings.SmartHibernateAware);
        Assert.False(_store.Current.Settings.WatchProcesses);
    }

    [Fact]
    public async Task Legacy_Import_DryRun_Writes_Nothing()
    {
        var legacy = Path.Combine(_directory, "legacy-dry");
        Directory.CreateDirectory(legacy);
        Write(legacy, "masks.json", """
        [{ "Id": "cccccccccccccccccccccccccccccccc", "Name": "纯大核", "Mask": "0xFF", "Type": 0 }]
        """);

        var result = await new LegacyImport(_store, _log).RunAsync(legacy, dryRun: true);

        Assert.True(result.DryRun);
        Assert.Equal(1, result.Masks);
        Assert.Empty(_store.Current.Masks);
    }

    [Fact]
    public async Task Legacy_Masks_Survive_A_Reload()
    {
        var library = new MaskLibrary(_store);
        await library.UpsertAsync(null, "16-31", "0xFFFF0000", null);

        var reloaded = new StateStore(_directory, _log);
        await reloaded.LoadAsync();

        var mask = Assert.Single(reloaded.Current.Masks);
        Assert.Equal("16-31", mask.Name);
        Assert.Equal("0xFFFF0000", mask.Mask);

        // 掩码文档本身要能进源生成上下文，否则 AOT 下会静默跳过整段。
        Assert.Contains("\"masks\"", JsonSerializer.Serialize(reloaded.Current, ZentwikJson.Default.StateDocument));
    }

    /// <summary>SMU 寄存器在整机重启后回到默认：把假提供者的每个核写回 0。</summary>
    private void SimulateReboot()
    {
        Assert.True(_tuning.TryReadOffsets(out var offsets, out _));
        foreach (var offset in offsets)
        {
            _tuning.TryWriteOffset(offset.Core, 0, out _);
        }
    }

    private static void Write(string directory, string name, string json) =>
        File.WriteAllText(Path.Combine(directory, name), json);

    private async Task<CpuTuningPlan> SeedPlanAsync()
    {
        var plan = new CpuTuningPlan
        {
            Id = "cpu-boot",
            Name = "开机调校",
            Cores = [new CoreTuning { CoreIndex = 0, Offset = -25 }],
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };

        await _store.UpdateAsync(document => document with { Plans = [plan] });
        return plan;
    }
}
