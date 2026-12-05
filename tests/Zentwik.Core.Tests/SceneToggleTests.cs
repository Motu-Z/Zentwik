using Xunit;
using Zentwik.Contracts.Model;
using Zentwik.Core.Diagnostics;
using Zentwik.Core.Plans;
using Zentwik.Core.Scenes;
using Zentwik.Core.State;
using Zentwik.Platform;
using Zentwik.Platform.Fakes;

namespace Zentwik.Core.Tests;

/// <summary>
/// 场景总开关与「进入 / 退出」双态。
/// 开关关掉必须当场回退，否则机器会停在场景压上去的那套值上，用户关掉开关却看不到任何变化。
/// 退出方案必须排在回退之后：反过来的话它写下的值会被紧接着的回退覆盖。
/// </summary>
public sealed class SceneToggleTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-scene-toggle-{Guid.NewGuid():N}");
    private DiagnosticLog _log = null!;
    private StateStore _store = null!;
    private FakeCpuTuningProvider _tuning = null!;
    private FakePowerStatus _powerStatus = null!;
    private PlanService _plans = null!;
    private SceneEngine _scenes = null!;

    public async Task InitializeAsync()
    {
        _log = new DiagnosticLog(_directory, echoToConsole: false);
        _store = new StateStore(_directory, _log);
        await _store.LoadAsync();

        _tuning = new FakeCpuTuningProvider(4);
        _powerStatus = new FakePowerStatus(onAc: true);
        _plans = new PlanService(_store, _tuning, new FakePowerPolicyService(), new FakeProcessScheduler(), _log);
        _scenes = new SceneEngine(_store, _plans, new FakeProcessScheduler(), _powerStatus, _log);

        await SeedPlansAsync();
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
    public async Task Global_Switch_Off_Stops_Auto_Evaluation()
    {
        await SeedSceneAsync("ac", enterPlan: "enter", exitPlans: []);
        await SetScenesEnabledAsync(false);

        await _scenes.EvaluateAsync();

        Assert.Null(_scenes.ActiveSceneId);
        Assert.False(_scenes.HasAutoScenes);
    }

    [Fact]
    public async Task Global_Switch_Off_Reverts_The_Active_Scene()
    {
        await SeedSceneAsync("ac", enterPlan: "enter", exitPlans: []);
        await _scenes.EvaluateAsync();
        Assert.Equal("ac", _scenes.ActiveSceneId);
        Assert.Equal(-25, ReadOffset(0));

        await SetScenesEnabledAsync(false);
        await _scenes.EvaluateAsync();

        Assert.Null(_scenes.ActiveSceneId);

        // 回退到场景写入前的基线，不是留在场景压上去的值上。
        Assert.Equal(0, ReadOffset(0));
    }

    [Fact]
    public async Task Global_Switch_Off_Rejects_Manual_Activation()
    {
        await SeedSceneAsync("ac", enterPlan: "enter", exitPlans: []);
        await SetScenesEnabledAsync(false);

        var activation = await _scenes.ActivateAsync("ac");

        Assert.False(activation.Active);
        Assert.Contains("总开关", activation.Outcome, StringComparison.Ordinal);
        Assert.Null(_scenes.ActiveSceneId);
    }

    [Fact]
    public async Task Global_Switch_On_Resumes_Auto_Evaluation()
    {
        await SeedSceneAsync("ac", enterPlan: "enter", exitPlans: []);
        await SetScenesEnabledAsync(false);
        await _scenes.EvaluateAsync();
        Assert.Null(_scenes.ActiveSceneId);

        await SetScenesEnabledAsync(true);
        await _scenes.EvaluateAsync();

        Assert.Equal("ac", _scenes.ActiveSceneId);
        Assert.Equal(-25, ReadOffset(0));
    }

    /// <summary>退出方案写在回退之后：先回到基线，再落退出态。</summary>
    [Fact]
    public async Task Exit_Plan_Is_Applied_After_The_Scene_Writes_Are_Reverted()
    {
        await SeedSceneAsync("ac", enterPlan: "enter", exitPlans: ["exit"]);
        await _scenes.EvaluateAsync();
        Assert.Equal(-25, ReadOffset(0));

        var deactivated = await _scenes.DeactivateAsync();

        Assert.NotNull(deactivated);
        Assert.Equal(-10, ReadOffset(0));
        Assert.Contains("退出方案", deactivated!.Outcome, StringComparison.Ordinal);

        // 退出方案的写入带独立来源，与进入态的写入互不覆盖。
        var entry = Assert.Single(_plans.Entries);
        Assert.Equal("scene-exit:ac", entry.Source);
        Assert.Equal("cpu.co.0", entry.Target);
    }

    /// <summary>退出方案只落一次：再停用时没有活动场景，不应该重复写。</summary>
    [Fact]
    public async Task Exit_Plan_Is_Not_Reapplied_When_Nothing_Is_Active()
    {
        await SeedSceneAsync("ac", enterPlan: "enter", exitPlans: ["exit"]);
        await _scenes.EvaluateAsync();
        await _scenes.DeactivateAsync();

        var again = await _scenes.DeactivateAsync();

        Assert.Null(again);
        Assert.Equal(-10, ReadOffset(0));
    }

    /// <summary>没有退出方案时行为与旧版一致：只回退，不多写。</summary>
    [Fact]
    public async Task Scene_Without_Exit_Plan_Only_Reverts()
    {
        await SeedSceneAsync("ac", enterPlan: "enter", exitPlans: []);
        await _scenes.EvaluateAsync();

        var deactivated = await _scenes.DeactivateAsync();

        Assert.Equal(0, ReadOffset(0));
        Assert.DoesNotContain("退出方案", deactivated!.Outcome, StringComparison.Ordinal);
    }

    /// <summary>RestoreOnExit=false 时保留写入，但退出方案仍然要应用 —— 两件事互相独立。</summary>
    [Fact]
    public async Task Scene_With_RestoreOnExit_False_Still_Applies_Exit_Plan()
    {
        await SeedSceneAsync("ac", enterPlan: "enter", exitPlans: ["exit"], restoreOnExit: false);
        await _scenes.EvaluateAsync();

        await _scenes.DeactivateAsync();

        // 进入态的 -25 被保留，随后退出方案把它压到 -10：最终值仍是退出态。
        Assert.Equal(-10, ReadOffset(0));
    }

    /// <summary>
    /// 手动场景不是自动候选，但它是用户明确点的：配了任意一个自动场景之后，
    /// 自动评估不得把它当成「无匹配」退掉。
    /// </summary>
    [Fact]
    public async Task Manually_Activated_Scene_Survives_Auto_Evaluation()
    {
        await SeedSceneAsync("manual", enterPlan: "enter", exitPlans: []);
        await SeedSceneAsync("auto", enterPlan: "enter", exitPlans: []);

        // 把手动场景的触发器清空，让它只可能被手动激活。
        await _store.UpdateAsync(document => document with
        {
            Scenes = document.Scenes
                .Select(scene => scene.Id == "manual" ? scene with { Triggers = [] } : scene)
                .ToArray(),
        });

        Assert.True((await _scenes.ActivateAsync("manual")).Active);
        Assert.Equal(-25, ReadOffset(0));

        // 自动场景这一拍不成立（电源触发 ac 成立，所以先把它停用）。
        await _store.UpdateAsync(document => document with
        {
            Scenes = document.Scenes
                .Select(scene => scene.Id == "auto" ? scene with { Enabled = false } : scene)
                .ToArray(),
        });

        await _scenes.EvaluateAsync();

        Assert.Equal("manual", _scenes.ActiveSceneId);
        Assert.Equal(-25, ReadOffset(0));
    }

    /// <summary>自动场景命中时仍然接管：手动场景只是不被「无匹配」退掉，不是永不被覆盖。</summary>
    [Fact]
    public async Task Auto_Scene_Still_Takes_Over_From_A_Manual_Scene()
    {
        await SeedSceneAsync("manual", enterPlan: "enter", exitPlans: []);
        await SeedSceneAsync("auto", enterPlan: "enter", exitPlans: []);

        await _store.UpdateAsync(document => document with
        {
            Scenes = document.Scenes
                .Select(scene => scene.Id == "manual" ? scene with { Triggers = [] } : scene)
                .ToArray(),
        });

        Assert.True((await _scenes.ActivateAsync("manual")).Active);

        await _scenes.EvaluateAsync();

        Assert.Equal("auto", _scenes.ActiveSceneId);
    }

    private int ReadOffset(int core)
    {
        Assert.True(_tuning.TryReadOffsets(out var offsets, out _));
        return offsets.Single(offset => offset.Core == core).Offset;
    }

    private Task SetScenesEnabledAsync(bool enabled) =>
        _store.UpdateSettingsAsync(_store.Current.Settings with { ScenesEnabled = enabled });

    private async Task SeedPlansAsync()
    {
        var now = DateTimeOffset.Now;
        await _store.UpdateAsync(document => document with
        {
            Plans =
            [
                new CpuTuningPlan
                {
                    Id = "enter",
                    Name = "进入",
                    Revision = 1,
                    Cores = [new CoreTuning { CoreIndex = 0, Offset = -25 }],
                    CreatedAt = now,
                    UpdatedAt = now,
                },
                new CpuTuningPlan
                {
                    Id = "exit",
                    Name = "退出",
                    Revision = 1,
                    Cores = [new CoreTuning { CoreIndex = 0, Offset = -10 }],
                    CreatedAt = now,
                    UpdatedAt = now,
                },
            ],
        });
    }

    private Task SeedSceneAsync(
        string id,
        string enterPlan,
        IReadOnlyList<string> exitPlans,
        bool restoreOnExit = true) =>
        _store.UpdateAsync(document => document with
        {
            Scenes =
            [
                .. document.Scenes,
                new Scene
                {
                    Id = id,
                    Name = id,
                    Priority = 10,
                    RestoreOnExit = restoreOnExit,
                    Triggers = [new SceneTrigger { Kind = SceneTriggerKinds.PowerSource, Argument = "ac" }],
                    Actions = [new SceneAction { PlanId = enterPlan }],
                    ExitActions = [.. exitPlans.Select(static planId => new SceneAction { PlanId = planId })],
                },
            ],
        });
}
