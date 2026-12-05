using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using Xunit;
using Zentwik.Service;
using Zentwik.Service.Security;
using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Json;
using Zentwik.Contracts.Protocol;
using Zentwik.Core.Capabilities;
using Zentwik.Core.Diagnostics;
using Zentwik.Contracts.Model;
using Zentwik.Core.Telemetry;
using Zentwik.Platform;
using Zentwik.Platform.Fakes;

namespace Zentwik.Contracts.Tests;

/// <summary>真实命名管道，不用内存替身：要验证的是进程边界本身。</summary>
public sealed class ServicePipeTests : IAsyncLifetime
{
    private readonly string _pipeName = $"zentwik-test-{Guid.NewGuid():N}";
    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), $"zentwik-test-{Guid.NewGuid():N}");

    private DiagnosticLog _log = null!;
    private CancellationTokenSource _cts = null!;
    private Task _serverTask = null!;

    public async Task InitializeAsync()
    {
        _log = new DiagnosticLog(_dataDirectory, echoToConsole: false);
        var store = new StateStore(_dataDirectory, _log);
        await store.LoadAsync();

        var ownerSid = WindowsIdentity.GetCurrent().User!.Value;
        await store.UpdateAsync(document => document with { OwnerSid = ownerSid });

        var options = new ServiceOptions
        {
            PipeName = _pipeName,
            DataDirectory = _dataDirectory,
            ServiceName = "ZentwikTest",
            Mode = ServiceMode.Run,
            UseFake = true,
            EchoLog = false,
        };

        var system = new TestSystemInfo();
        var tuning = new FakeCpuTuningProvider(4);
        var power = new FakePowerPolicyService();
        var scheduler = new FakeProcessScheduler();
        var hub = new TelemetryHub(new FakeTelemetrySource(processorCount: 4));
        var capabilities = new CapabilityService([]);
        var plans = new PlanService(store, tuning, power, scheduler, _log);
        var scenes = new SceneEngine(store, plans, scheduler, new FakePowerStatus(), _log);
        var runtime = new ServiceRuntime("test", false, true, DateTimeOffset.Now);
        var doctor = new DoctorService(store, capabilities, _log, runtime, system, () => scenes.ActiveSceneId);
        var policy = new CallerPolicy(ownerSid, RequireInteractiveSession: true, IntegrityLevel.Medium);

        var server = new ServiceServer(
            options, store, hub, capabilities, system, _log, plans, scenes, doctor, tuning,
            new FakeIntelTuningProvider(), policy, powerPolicySource: power);

        _cts = new CancellationTokenSource();
        _serverTask = server.RunAsync(_cts.Token);
    }

    public async Task DisposeAsync()
    {
        await _cts.CancelAsync();
        try
        {
            await _serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
        }

        _cts.Dispose();
        _log.Dispose();

        if (Directory.Exists(_dataDirectory))
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Status_Returns_Agent_Identity()
    {
        await using var connection = await ConnectAsync();

        var status = await connection.GetStatusAsync();

        Assert.Equal(ProtocolInfo.Version, status.ProtocolVersion);
        Assert.Equal(4, status.ProcessorCount);
        Assert.False(status.Elevated);
        Assert.True(status.Simulated);
        Assert.Equal(_dataDirectory, status.DataDirectory);
    }

    [Fact]
    public async Task Capabilities_Roundtrip_Through_Pipe()
    {
        await using var connection = await ConnectAsync();

        var capabilities = await connection.ListCapabilitiesAsync();

        Assert.Empty(capabilities);
    }

    [Fact]
    public async Task Settings_Patch_Persists_To_Disk_And_Survives_Reconnect()
    {
        await using (var connection = await ConnectAsync())
        {
            var saved = await connection.SetSettingsAsync(new SettingsPatch("en-US", "light", "teal", 1.25));

            Assert.Equal("en-US", saved.Language);
            Assert.Equal(1.25, saved.UiScale);
        }

        var stateFile = Path.Combine(_dataDirectory, "state.json");
        Assert.True(File.Exists(stateFile));
        var json = await File.ReadAllTextAsync(stateFile);
        Assert.Contains("\"language\":\"en-US\"", json, StringComparison.Ordinal);

        await using var second = await ConnectAsync();
        var reloaded = await second.GetSettingsAsync();
        Assert.Equal("teal", reloaded.Accent);
    }

    [Fact]
    public async Task Invalid_Settings_Are_Rejected_With_Stable_ErrorCode()
    {
        await using var connection = await ConnectAsync();

        var error = await Assert.ThrowsAsync<ServiceRequestException>(() =>
            connection.SetSettingsAsync(new SettingsPatch("fr-FR", null, null, null)));

        Assert.Equal(ErrorCodes.PayloadInvalid, error.Code);
        Assert.Contains("fr-FR", error.Detail ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Plan_Apply_And_Revert_Traverse_Ledger()
    {
        await using var connection = await ConnectAsync();

        var saved = await connection.SavePlanAsync(CpuPlan());
        Assert.Equal(1, saved.Revision);

        var applied = await connection.ApplyPlanAsync(saved.Id);
        Assert.Equal("applied", applied.State);
        Assert.Single(applied.Targets);

        var ledger = await connection.ListLedgerAsync();
        var entry = Assert.Single(ledger);
        Assert.Equal("cpu.co.0", entry.Target);
        Assert.Equal("-20", entry.ActualValue);
        Assert.True(entry.Restorable);

        var reverted = await connection.RevertPlanAsync(saved.Id);
        Assert.Equal("reverted", reverted.Targets[0].Status);

        var after = await connection.ListLedgerAsync();
        Assert.Equal("reverted", after[0].Status.ToString().ToLowerInvariant());
    }

    [Fact]
    public async Task Scene_Activation_Applies_Plans_And_Exit_Restores_Them()
    {
        await using var connection = await ConnectAsync();

        var plan = await connection.SavePlanAsync(CpuPlan());
        await connection.SaveSceneAsync(new Scene
        {
            Id = "game",
            Name = "Game",
            Priority = 10,
            Triggers = [new SceneTrigger { Kind = SceneTriggerKinds.Manual }],
            Actions = [new SceneAction { PlanId = plan.Id }],
        });

        var activated = await connection.ActivateSceneAsync("game");
        Assert.True(activated.Active);
        Assert.Contains(plan.Id, activated.PlanIds);

        var status = await connection.GetStatusAsync();
        Assert.Equal("game", status.ActiveSceneId);

        var deactivated = await connection.DeactivateSceneAsync();
        Assert.False(deactivated.Active);

        var after = await connection.GetStatusAsync();
        Assert.Null(after.ActiveSceneId);

        var ledger = await connection.ListLedgerAsync();
        Assert.All(ledger, static entry => Assert.Equal("Reverted", entry.Status.ToString()));
    }

    [Fact]
    public async Task Power_Policy_Read_And_Apply_Roundtrip_Through_Pipe()
    {
        await using var connection = await ConnectAsync();

        var before = await connection.ReadPowerPolicyAsync();
        Assert.NotEqual(Guid.Empty, before.ActiveScheme);
        Assert.Contains(before.Items, static item => item.Item == "epp");

        var applied = await connection.ApplyPowerPolicyAsync(
        [
            new PowerPolicyChange("epp", 35, Ac: true, Dc: false),
            new PowerPolicyChange("coolingPolicy", 1, Ac: true, Dc: false),
        ]);

        Assert.True(applied.Reactivated);
        Assert.Equal(2, applied.Writes.Count);
        Assert.All(applied.Writes, static write => Assert.True(write.Success));

        var after = await connection.ReadPowerPolicyAsync();
        Assert.Equal(35, after.Items.Single(static item => item.Item == "epp").Ac);
        Assert.Equal(1, after.Items.Single(static item => item.Item == "coolingPolicy").Ac);
    }

    [Fact]
    public async Task Power_Policy_Unknown_Item_Is_Rejected_With_Stable_ErrorCode()
    {
        await using var connection = await ConnectAsync();

        var error = await Assert.ThrowsAsync<ServiceRequestException>(() =>
            connection.ApplyPowerPolicyAsync([new PowerPolicyChange("eppp", 20)]));

        Assert.Equal(ErrorCodes.PowerPolicyUnknownItem, error.Code);
    }

    /// <summary>总开关关掉必须当场回退：只改一个布尔值而不回退，用户看不到任何变化。</summary>
    [Fact]
    public async Task Scenes_Enabled_Set_Off_Deactivates_The_Active_Scene()
    {
        await using var connection = await ConnectAsync();

        var plan = await connection.SavePlanAsync(CpuPlan());
        await connection.SaveSceneAsync(new Scene
        {
            Id = "game",
            Name = "Game",
            Priority = 10,
            Triggers = [new SceneTrigger { Kind = SceneTriggerKinds.Manual }],
            Actions = [new SceneAction { PlanId = plan.Id }],
        });

        Assert.True(await connection.ActivateSceneAsync("game") is { Active: true });

        Assert.False(await connection.SetScenesEnabledAsync(false));

        var status = await connection.GetStatusAsync();
        Assert.Null(status.ActiveSceneId);
        Assert.False((await connection.GetSettingsAsync()).ScenesEnabled);
    }

    [Fact]
    public async Task Tuning_Reset_Clears_Offsets_And_Reports_Success()
    {
        await using var connection = await ConnectAsync();

        var plan = await connection.SavePlanAsync(CpuPlan());
        await connection.ApplyPlanAsync(plan.Id);

        var reset = await connection.ResetTuningAsync();

        Assert.True(reset.Success);
        var snapshot = await connection.ReadTuningAsync();
        Assert.All(snapshot.Cores, static core => Assert.Equal(0, core.Offset));

        // 清零后账本里的 CO 记录必须消失：留着会让下次回退把 0 当成用户改过的值写回去。
        Assert.DoesNotContain(await connection.ListLedgerAsync(), static entry => entry.Target.StartsWith("cpu.co.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task State_Reset_Clears_Plans_Scenes_And_Ledger()
    {
        await using var connection = await ConnectAsync();

        var plan = await connection.SavePlanAsync(CpuPlan());
        await connection.SaveSceneAsync(new Scene
        {
            Id = "game",
            Name = "Game",
            Priority = 10,
            Triggers = [new SceneTrigger { Kind = SceneTriggerKinds.Manual }],
            Actions = [new SceneAction { PlanId = plan.Id }],
        });
        await connection.ApplyPlanAsync(plan.Id);

        Assert.True(await connection.ResetStateAsync());

        Assert.Empty(await connection.ListPlansAsync());
        Assert.Empty(await connection.ListScenesAsync());
        Assert.Empty(await connection.ListLedgerAsync());

        // 设置不属于「配置与状态」，必须保留。
        Assert.False(string.IsNullOrWhiteSpace((await connection.GetSettingsAsync()).Language));
    }

    [Fact]
    public async Task Leader_Lists_Applied_State_After_Plan_Apply()
    {
        await using var connection = await ConnectAsync();

        var plan = await connection.SavePlanAsync(CpuPlan());
        await connection.ApplyPlanAsync(plan.Id);

        var plans = await connection.ListPlansAsync();
        var reloaded = Assert.Single(plans);

        Assert.Equal(PlanApplyState.Applied, reloaded.LastApply?.State);
        Assert.True(reloaded.LastApply?.PersistsAcrossReboot);
    }

    [Fact]
    public async Task Telemetry_Subscription_Streams_Events_Until_Count_Reached()
    {
        await using var connection = await ConnectAsync();

        var samples = new List<TelemetryDto>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EventReceived += envelope =>
        {
            if (envelope.Op != Events.TelemetrySample || envelope.Data is not { } data)
            {
                return;
            }

            var sample = data.Deserialize(ZentwikJson.Default.TelemetryDto);
            if (sample is null)
            {
                return;
            }

            lock (samples)
            {
                samples.Add(sample);
                if (samples.Count >= 3)
                {
                    gate.TrySetResult();
                }
            }
        };

        var ack = await connection.SubscribeTelemetryAsync(200);
        // 低于下限的请求被抬到 500ms：2Hz 已超出界面可辨范围，再快只是按倍数烧采样与 IPC 成本。
        Assert.Equal(500, ack.IntervalMs);

        await gate.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (samples)
        {
            Assert.True(samples.Count >= 3);
            Assert.All(samples, static s => Assert.InRange(s.CpuTotalPercent, 0d, 100d));
            Assert.Equal(4, samples[0].ProcessorCount);
        }
    }

    [Fact]
    public async Task Concurrent_Clients_Are_Served_Independently()
    {
        await using var first = await ConnectAsync();
        await using var second = await ConnectAsync();

        var results = await Task.WhenAll(first.GetStatusAsync(), second.GetStatusAsync());

        Assert.Equal(results[0].MachineName, results[1].MachineName);
    }

    [Fact]
    public async Task Protocol_Version_Mismatch_Is_Rejected_Without_Timeout()
    {
        await using var pipe = await ConnectRawAsync();

        var request = new RequestEnvelope { V = ProtocolInfo.Version + 1, Id = 99, Op = Ops.Ping };
        var body = JsonSerializer.SerializeToUtf8Bytes(request, ZentwikJson.Default.RequestEnvelope);
        await Frames.WriteAsync(pipe, body, CancellationToken.None);

        var reply = await Frames.ReadAsync(pipe, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        Assert.NotNull(reply);

        var response = JsonSerializer.Deserialize(reply, ZentwikJson.Default.ResponseEnvelope);
        Assert.NotNull(response);
        Assert.False(response.Ok);
        Assert.Equal(ErrorCodes.ProtocolVersionMismatch, response.Error);
        Assert.Equal(99, response.Id);
    }

    private static CpuTuningPlan CpuPlan() => new()
    {
        Id = "cpu-test",
        Name = "CPU test",
        Cores = [new CoreTuning { CoreIndex = 0, Offset = -20 }],
        CreatedAt = DateTimeOffset.Now,
        UpdatedAt = DateTimeOffset.Now,
    };

    private async Task<ServiceConnection> ConnectAsync()
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        Exception? last = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                return await ServiceConnection.ConnectAsync(_pipeName, TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException ex)
            {
                last = ex;
                await Task.Delay(100);
            }
        }

        throw new TimeoutException($"代理未在期望时间内开始监听：{last?.Message}");
    }

    private async Task<NamedPipeClientStream> ConnectRawAsync()
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var pipe = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            try
            {
                await pipe.ConnectAsync(1000);
                return pipe;
            }
            catch (TimeoutException)
            {
                await pipe.DisposeAsync();
                await Task.Delay(100);
            }
        }

        throw new TimeoutException("代理未在期望时间内开始监听。");
    }
}
