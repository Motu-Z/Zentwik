using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using System.Security.Principal;
using Xunit;
using Zentwik.Service;
using Zentwik.Service.Security;
using Zentwik.Contracts.Protocol;
using Zentwik.Core.Capabilities;
using Zentwik.Core.Diagnostics;
using Zentwik.Contracts.Model;
using Zentwik.Core.Telemetry;
using Zentwik.Platform;
using Zentwik.Platform.Fakes;

namespace Zentwik.Contracts.Tests;

public sealed class ServiceLifecycleTests
{
    [Fact]
    public async Task Stopping_Agent_Reverts_Active_Scene()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"zentwik-lifecycle-{Guid.NewGuid():N}");
        var pipeName = $"zentwik-lifecycle-{Guid.NewGuid():N}";

        using var log = new DiagnosticLog(directory, echoToConsole: false);
        var store = new StateStore(directory, log);
        await store.LoadAsync();

        var ownerSid = WindowsIdentity.GetCurrent().User!.Value;
        await store.UpdateAsync(document => document with
        {
            OwnerSid = ownerSid,
            Plans =
            [
                new CpuTuningPlan
                {
                    Id = "cpu",
                    Name = "CPU",
                    Revision = 1,
                    Cores = [new CoreTuning { CoreIndex = 0, Offset = -25 }],
                    CreatedAt = DateTimeOffset.Now,
                    UpdatedAt = DateTimeOffset.Now,
                },
            ],
            Scenes =
            [
                new Scene
                {
                    Id = "manual",
                    Name = "Manual",
                    Priority = 1,
                    Triggers = [new SceneTrigger { Kind = SceneTriggerKinds.Manual }],
                    Actions = [new SceneAction { PlanId = "cpu" }],
                },
            ],
        });

        var options = new ServiceOptions
        {
            PipeName = pipeName,
            DataDirectory = directory,
            ServiceName = "ZentwikTest",
            Mode = ServiceMode.Run,
            UseFake = true,
            EchoLog = false,
        };

        var system = new TestSystemInfo();
        var tuning = new FakeCpuTuningProvider(4);
        var power = new FakePowerPolicyService();
        var scheduler = new FakeProcessScheduler();
        var capabilities = new CapabilityService([]);
        var plans = new PlanService(store, tuning, power, scheduler, log);
        var scenes = new SceneEngine(store, plans, scheduler, new FakePowerStatus(), log);
        var runtime = new ServiceRuntime("test", false, true, DateTimeOffset.Now);
        var doctor = new DoctorService(store, capabilities, log, runtime, system, () => scenes.ActiveSceneId);
        var server = new ServiceServer(
            options,
            store,
            new TelemetryHub(new FakeTelemetrySource(4)),
            capabilities,
            system,
            log,
            plans,
            scenes,
            doctor,
            tuning,
            new FakeIntelTuningProvider(),
            new CallerPolicy(ownerSid, RequireInteractiveSession: true, IntegrityLevel.Medium),
            powerPolicySource: power);

        using var cts = new CancellationTokenSource();
        var serverTask = server.RunAsync(cts.Token);

        try
        {
            await using (var connection = await ServiceConnection.ConnectAsync(pipeName, TimeSpan.FromSeconds(5)))
            {
                var activation = await connection.ActivateSceneAsync("manual");
                Assert.True(activation.Active);
            }

            Assert.Equal(-25, ReadOffset(tuning));

            await cts.CancelAsync();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(0, ReadOffset(tuning));
        }
        finally
        {
            if (!cts.IsCancellationRequested)
            {
                await cts.CancelAsync();
            }

            log.Dispose();

            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static int ReadOffset(ICpuTuningProvider tuning) =>
        tuning.TryReadOffsets(out var offsets, out _) ? offsets[0].Offset : int.MinValue;
}
