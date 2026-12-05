using Zentwik.Core;
using Zentwik.Core.Plans;
using Zentwik.Core.State;
using Zentwik.Core.Scenes;
using Zentwik.Core.Power;
using Zentwik.Core.Processes;
using System.Text.Json;
using Xunit;
using Zentwik.Contracts.Json;
using Zentwik.Core.Diagnostics;
using Zentwik.Contracts.Model;

namespace Zentwik.Core.Tests;

public sealed class StateMigrationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"zentwik-state-{Guid.NewGuid():N}");

    [Fact]
    public async Task Legacy_Millivolt_Field_Loads_As_Offset()
    {
        Directory.CreateDirectory(_directory);

        var document = new StateDocument
        {
            Plans =
            [
                new CpuTuningPlan
                {
                    Id = "cpu",
                    Name = "CPU",
                    Revision = 1,
                    Cores = [new CoreTuning { CoreIndex = 0, Offset = -25 }],
                },
            ],
        };

        var json = JsonSerializer.Serialize(document, ZentwikJson.Default.StateDocument);
        Assert.Contains("\"offset\":-25", json, StringComparison.Ordinal);
        json = json.Replace("\"offset\":-25", "\"voltageOffsetMillivolts\":-25", StringComparison.Ordinal);

        await File.WriteAllTextAsync(Path.Combine(_directory, "state.json"), json);

        using var log = new DiagnosticLog(_directory, echoToConsole: false);
        var store = new StateStore(_directory, log);
        await store.LoadAsync();

        var plan = Assert.IsType<CpuTuningPlan>(Assert.Single(store.Current.Plans));
        Assert.Equal(-25, Assert.Single(plan.Cores).Offset);

        // 迁移后磁盘上不该再留旧字段：不做回写的话同一份旧格式会一直躺着。
        var rewritten = await File.ReadAllTextAsync(Path.Combine(_directory, "state.json"));
        Assert.DoesNotContain("voltageOffsetMillivolts", rewritten, StringComparison.Ordinal);
        Assert.Contains("\"offset\":-25", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Legacy_Intel_Offset_Migrates_Into_Intel_Config()
    {
        Directory.CreateDirectory(_directory);

        // 旧版只有单值 Intel 电压偏移，新版是三平面配置；升级时不能把旧值丢掉。
        const string json = """
            {
              "schemaVersion": 1,
              "plans": [
                {
                  "planType": "cpuTuning",
                  "kind": 0,
                  "id": "cpu",
                  "name": "CPU",
                  "intelVoltageOffsetMillivolts": -80,
                  "cores": [ { "coreIndex": 0, "auto": false, "voltageOffsetMillivolts": -25 } ]
                }
              ]
            }
            """;

        await File.WriteAllTextAsync(Path.Combine(_directory, "state.json"), json);

        using var log = new DiagnosticLog(_directory, echoToConsole: false);
        var store = new StateStore(_directory, log);
        await store.LoadAsync();

        var plan = Assert.IsType<CpuTuningPlan>(Assert.Single(store.Current.Plans));
        Assert.Equal(-80, plan.Intel?.CoreMilliVolts);
        Assert.Null(plan.IntelVoltageOffsetMillivolts);
        Assert.Equal(-25, Assert.Single(plan.Cores).Offset);
        Assert.Equal("已升级", store.LoadState);

        var rewritten = await File.ReadAllTextAsync(Path.Combine(_directory, "state.json"));
        Assert.DoesNotContain("intelVoltageOffsetMillivolts", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("voltageOffsetMillivolts", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("\"kind\"", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("\"auto\"", rewritten, StringComparison.Ordinal);
        Assert.Contains("\"coreMilliVolts\":-80", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Current_Format_Is_Not_Rewritten_On_Every_Load()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "state.json");
        await File.WriteAllTextAsync(path, """{ "schemaVersion": 1 }""");

        using var log = new DiagnosticLog(_directory, echoToConsole: false);
        await new StateStore(_directory, log).LoadAsync();
        var first = await File.ReadAllTextAsync(path);

        var second = new StateStore(_directory, log);
        await second.LoadAsync();

        // 迁移必须幂等：已经是新结构的文件再加载一次不能反复写盘。
        Assert.Equal("已加载", second.LoadState);
        Assert.Equal(first, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public void Serialized_Plan_Omits_Redundant_Fields()
    {
        CpuTuningPlan plan = new()
        {
            Id = "cpu",
            Name = "CPU",
            Cores = [new CoreTuning { CoreIndex = 0, Offset = -20 }],
        };

        var json = JsonSerializer.Serialize<Plan>(plan, ZentwikJson.Default.Plan);

        // planType 已经表达类型；auto:false 是默认值。
        Assert.Contains("\"planType\":\"cpuTuning\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"kind\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"auto\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_Interval_Settings_Fall_Back_To_Defaults()
    {
        Directory.CreateDirectory(_directory);

        // 旧状态文件没有这两个字段：STJ 填 0，加载时要回落默认值，不能当成用户把间隔调成 0。
        const string json = """
            {
              "schemaVersion": 1,
              "settings": { "language": "zh-CN", "theme": "dark", "accent": "blue", "uiScale": 1 }
            }
            """;

        await File.WriteAllTextAsync(Path.Combine(_directory, "state.json"), json);

        using var log = new DiagnosticLog(_directory, echoToConsole: false);
        var store = new StateStore(_directory, log);
        await store.LoadAsync();

        Assert.Equal(UserSettingsRules.DefaultMonitorIntervalMs, store.Current.Settings.MonitorIntervalMs);
        Assert.Equal(UserSettingsRules.DefaultSensorIntervalMs, store.Current.Settings.SensorIntervalMs);
    }

    [Fact]
    public async Task Legacy_Scene_PlanRevision_Is_Ignored()
    {
        Directory.CreateDirectory(_directory);

        const string json = """
            {
              "schemaVersion": 1,
              "scenes": [
                {
                  "id": "game",
                  "name": "Game",
                  "priority": 10,
                  "enabled": true,
                  "actions": [ { "planId": "cpu", "planRevision": 7 } ],
                  "triggers": [ { "kind": "manual" } ]
                }
              ]
            }
            """;

        await File.WriteAllTextAsync(Path.Combine(_directory, "state.json"), json);

        using var log = new DiagnosticLog(_directory, echoToConsole: false);
        var store = new StateStore(_directory, log);
        await store.LoadAsync();

        var scene = Assert.Single(store.Current.Scenes);
        Assert.Equal("cpu", Assert.Single(scene.Actions).PlanId);
        Assert.Empty(store.Current.Plans);
        Assert.Empty(store.Current.Ledger);
    }

    [Fact]
    public async Task Corrupt_State_Is_Backed_Up_Before_Being_Overwritten()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "state.json");
        await File.WriteAllTextAsync(path, "{ not json");

        using var log = new DiagnosticLog(_directory, echoToConsole: false);
        var store = new StateStore(_directory, log);
        await store.LoadAsync();

        Assert.Empty(store.Current.Plans);
        Assert.True(File.Exists(path + ".corrupt"));
        Assert.Equal("{ not json", await File.ReadAllTextAsync(path + ".corrupt"));
    }

    [Fact]
    public void Offset_Round_Trips_Through_Json()
    {
        CpuTuningPlan plan = new()
        {
            Id = "cpu",
            Name = "CPU",
            Cores = [new CoreTuning { CoreIndex = 0, Offset = -20 }],
        };

        var json = JsonSerializer.Serialize<Plan>(plan, ZentwikJson.Default.Plan);
        var back = Assert.IsType<CpuTuningPlan>(JsonSerializer.Deserialize(json, ZentwikJson.Default.Plan));

        Assert.Equal(-20, Assert.Single(back.Cores).Offset);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
