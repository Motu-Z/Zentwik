using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Zentwik.Contracts.Dto;
using Zentwik.Contracts.Legacy;
using Zentwik.Core.Diagnostics;
using Zentwik.Core.Plans;
using Zentwik.Domain.Plans;
using Zentwik.Domain.Processes;
using Zentwik.Domain.Scenes;
using Zentwik.Domain.Settings;

namespace Zentwik.Core.State;

/// <summary>
/// 旧版（main 分支）<c>%APPDATA%\Zentwik</c> 配置的一次性导入。源目录由调用方给：
/// Agent 以 LocalSystem 运行，<c>%APPDATA%</c> 指向的是系统账户，猜不出用户的目录。
/// </summary>
/// <remarks>
/// 合并策略是「按 Id 补缺」：已存在的 Id 一律跳过，不覆盖。这样重复导入是幂等的，
/// 也不会把用户在导入之后改过的方案冲掉。旧 Id 原样保留，场景/规则/掩码之间的引用才不会断。
/// </remarks>
public sealed class LegacyImport(StateStore store, DiagnosticLog log)
{
    public async Task<LegacyImportResultDto> RunAsync(string? directory, bool dryRun, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            throw new CoreException(
                "legacy.directory_missing",
                $"旧数据目录不存在：{directory ?? "(未提供)"}。请传用户目录下的 Zentwik 配置文件夹。");
        }

        var warnings = new List<string>();
        var skipped = new List<string>();

        var legacyPlans = Read<LegacyPlanFile>(Path.Combine(directory, "plans.json"), LegacyJson.Default.LegacyPlanFile, warnings);
        var legacySchedules = Read<LegacyScheduleFile>(Path.Combine(directory, "schedules.json"), LegacyJson.Default.LegacyScheduleFile, warnings);
        var legacyMasks = Read(Path.Combine(directory, "masks.json"), LegacyJson.Default.LegacyMaskEntryArray, warnings) ?? [];
        var legacyScenarios = Read<LegacyScenarioFile>(Path.Combine(directory, "scenarios.json"), LegacyJson.Default.LegacyScenarioFile, warnings);
        var legacyTuning = Read<LegacyTuningFile>(Path.Combine(directory, "tuning.json"), LegacyJson.Default.LegacyTuningFile, warnings);
        var legacySettings = Read<LegacyUiSettingsFile>(Path.Combine(directory, "ui-settings.json"), LegacyJson.Default.LegacyUiSettingsFile, warnings);

        var maskList = store.Current.Masks.ToList();
        var maskIds = new HashSet<string>(maskList.Select(static mask => mask.Id), StringComparer.Ordinal);
        var addedMasks = 0;

        void AddMask(CpuMask mask)
        {
            if (maskIds.Add(mask.Id))
            {
                maskList.Add(mask);
                addedMasks++;
            }
        }

        // ---------- 掩码 ----------
        foreach (var legacy in legacyMasks)
        {
            if (string.IsNullOrWhiteSpace(legacy.Name) || !CpuMaskRules.TryParse(legacy.Mask, out var bits) || bits == 0)
            {
                skipped.Add($"掩码「{legacy.Name}」：名称为空或位图无效。");
                continue;
            }

            AddMask(new CpuMask
            {
                Id = string.IsNullOrWhiteSpace(legacy.Id) ? DeterministicId($"mask:{legacy.Name.Trim()}") : legacy.Id,
                Name = legacy.Name.Trim(),
                Mask = CpuMaskRules.Format(bits),
                Type = CpuMaskTypes.Parse(LegacyEnums.MaskType(legacy.Type)),
            });
        }

        // ---------- 调度规则 ----------
        var rules = new Dictionary<string, SchedulingRule>(StringComparer.Ordinal);
        var ruleIdsByOwner = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        void ImportRules(IEnumerable<LegacyScheduleRule> source, string ownerKey)
        {
            var ids = ruleIdsByOwner.TryGetValue(ownerKey, out var existing) ? existing : [];

            foreach (var legacy in source)
            {
                var processName = legacy.Name?.Trim();
                if (string.IsNullOrWhiteSpace(processName))
                {
                    skipped.Add($"调度规则「{legacy.Name}」：进程名为空。");
                    continue;
                }

                var id = string.IsNullOrWhiteSpace(legacy.Id)
                    ? DeterministicId($"rule:{processName.ToLowerInvariant()}")
                    : legacy.Id;

                // 同一条规则可能同时出现在 schedules.json 与某个调度方案里：定义只建一次，
                // 但归属两边都要记，否则那份方案会因为「没有规则」被整条丢掉。
                if (!ids.Contains(id))
                {
                    ids.Add(id);
                }

                if (rules.ContainsKey(id))
                {
                    continue;
                }

                string? cpuMask = null;
                if (legacy.Target == 3 && CpuMaskRules.TryParse(legacy.TargetMask, out var bits) && bits != 0)
                {
                    cpuMask = CpuMaskRules.Format(bits);

                    // 规则带 MaskId 但掩码库已没有它：按快照补一条，别让引用悬空。
                    if (!string.IsNullOrWhiteSpace(legacy.MaskId))
                    {
                        var maskName = FirstNonEmpty(legacy.MaskName, legacy.Label, $"{cpuMask} 掩码");
                        AddMask(new CpuMask
                        {
                            Id = legacy.MaskId,
                            Name = maskName,
                            Mask = cpuMask,
                            Type = CpuMaskTypes.Parse(LegacyEnums.MaskType(legacy.BindType)),
                        });
                    }
                }

                rules[id] = new SchedulingRule
                {
                    Id = id,
                    ProcessMatch = processName,
                    CpuMask = cpuMask,
                    MaskId = string.IsNullOrWhiteSpace(legacy.MaskId) ? null : legacy.MaskId,
                    Priority = string.IsNullOrWhiteSpace(legacy.Priority) ? null : legacy.Priority,
                    Enforce = true,
                    Enabled = legacy.Enabled,
                    Path = string.IsNullOrWhiteSpace(legacy.Path) ? null : legacy.Path,
                };
            }

            ruleIdsByOwner[ownerKey] = ids;
        }

        ImportRules(legacySchedules?.Rules ?? [], "schedules.json");
        foreach (var legacyPlan in legacyPlans?.Plans ?? [])
        {
            if (legacyPlan.Kind == 1)
            {
                ImportRules(legacyPlan.ScheduleRules, legacyPlan.Id ?? legacyPlan.Name ?? "?");
            }
        }

        // ---------- 方案 ----------
        var planList = store.Current.Plans.ToList();
        var planIds = new HashSet<string>(planList.Select(static plan => plan.Id), StringComparer.Ordinal);
        var addedPlans = 0;
        var importedPlanNames = new List<string>();
        var hasTuningPlan = planList.Any(static plan => plan is CpuTuningPlan);

        void AddPlan(Plan plan)
        {
            if (planIds.Add(plan.Id))
            {
                planList.Add(plan);
                addedPlans++;
                importedPlanNames.Add(plan.Name);
            }
        }

        foreach (var legacyPlan in legacyPlans?.Plans ?? [])
        {
            var name = FirstNonEmpty(legacyPlan.Name, "未命名方案");
            var id = string.IsNullOrWhiteSpace(legacyPlan.Id) ? DeterministicId($"plan:{name}") : legacyPlan.Id;
            var now = ParseTime(legacyPlan.UpdatedAt);

            switch (legacyPlan.Kind)
            {
                case 0:
                {
                    var plan = BuildTuningPlan(id, name, now, legacyPlan.CurveOptimizer, legacyPlan.FMaxMHz);
                    if (plan is null)
                    {
                        skipped.Add($"调校方案「{name}」：没有可用的 CO 或 FMax。");
                        break;
                    }

                    AddPlan(plan);
                    hasTuningPlan = true;
                    break;
                }

                case 1:
                {
                    var ids = ruleIdsByOwner.TryGetValue(legacyPlan.Id ?? name, out var list) ? list : [];
                    if (ids.Count == 0)
                    {
                        skipped.Add($"调度方案「{name}」：没有可导入的规则。");
                        break;
                    }

                    AddPlan(new SchedulingPlan
                    {
                        Id = id,
                        Name = name,
                        UpdatedAt = now,
                        CreatedAt = now,
                        Rules = [.. ids.Select(ruleId => rules[ruleId])],
                    });
                    break;
                }

                case 2:
                    skipped.Add($"电源方案「{name}」：旧版存的是命名参数快照，新版按设置 GUID 存储，不做自动换算。");
                    break;

                default:
                    skipped.Add($"方案「{name}」：未知类型 {legacyPlan.Kind}。");
                    break;
            }
        }

        // schedules.json 里不属于任何旧方案的规则，单独成一份方案，别让它们被静默丢掉。
        var orphanRules = ruleIdsByOwner.TryGetValue("schedules.json", out var scheduleIds)
            ? scheduleIds.Where(ruleId => rules.ContainsKey(ruleId)
                                          && !(legacyPlans?.Plans ?? [])
                                              .Where(static plan => plan.Kind == 1)
                                              .SelectMany(static plan => plan.ScheduleRules)
                                              .Any(rule => string.Equals(rule.Id, ruleId, StringComparison.Ordinal)))
                .ToArray()
            : [];

        if (orphanRules.Length > 0)
        {
            AddPlan(new SchedulingPlan
            {
                Id = DeterministicId("plan:schedules.json"),
                Name = "调度规则（导入）",
                CreatedAt = DateTimeOffset.Now,
                UpdatedAt = DateTimeOffset.Now,
                Rules = [.. orphanRules.Select(ruleId => rules[ruleId])],
            });
        }

        // tuning.json 是旧版「当前生效调校」的快照。没有任何调校方案时才用它兜底。
        if (!hasTuningPlan && legacyTuning is not null)
        {
            var fallback = BuildTuningPlan(
                DeterministicId("plan:tuning.json"),
                "开机调校（导入）",
                ParseTime(legacyTuning.AppliedAt),
                legacyTuning.CurveOptimizer,
                legacyTuning.FMaxMHz);

            if (fallback is not null)
            {
                AddPlan(fallback);
            }
        }

        // ---------- 场景 ----------
        var sceneList = store.Current.Scenes.ToList();
        var sceneIds = new HashSet<string>(sceneList.Select(static scene => scene.Id), StringComparer.Ordinal);
        var addedScenes = 0;

        foreach (var legacy in legacyScenarios?.Rules ?? [])
        {
            var name = FirstNonEmpty(legacy.Argument, "场景");
            var id = string.IsNullOrWhiteSpace(legacy.Id) ? DeterministicId($"scene:{name}") : legacy.Id;
            if (sceneIds.Contains(id))
            {
                continue;
            }

            var (triggerKind, argument) = legacy.Trigger switch
            {
                0 => (SceneTriggerKinds.Process, legacy.Argument),
                1 => (SceneTriggerKinds.PowerSource, "dc"),
                2 => (SceneTriggerKinds.PowerSource, "ac"),
                3 => (SceneTriggerKinds.ProcessExited, legacy.Argument),
                _ => (SceneTriggerKinds.Manual, null),
            };

            if (triggerKind is SceneTriggerKinds.Process or SceneTriggerKinds.ProcessExited
                && string.IsNullOrWhiteSpace(argument))
            {
                skipped.Add($"场景「{name}」：进程触发缺少进程名。");
                continue;
            }

            var actions = new List<SceneAction>();

            if (!string.IsNullOrWhiteSpace(legacy.ProfileId) && planIds.Contains(legacy.ProfileId))
            {
                actions.Add(new SceneAction { PlanId = legacy.ProfileId });
            }

            // 旧场景可以只绑核不换调校：把它铺成一份只含一条规则的调度方案，场景才有东西可应用。
            if (!string.IsNullOrWhiteSpace(legacy.MaskId)
                && !string.IsNullOrWhiteSpace(legacy.Argument)
                && triggerKind is SceneTriggerKinds.Process)
            {
                var mask = maskList.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, legacy.MaskId, StringComparison.Ordinal));

                if (mask is not null)
                {
                    var schedulingId = DeterministicId($"plan:scene:{id}");
                    if (planIds.Add(schedulingId))
                    {
                        planList.Add(new SchedulingPlan
                        {
                            Id = schedulingId,
                            Name = $"场景「{name}」绑核",
                            CreatedAt = DateTimeOffset.Now,
                            UpdatedAt = DateTimeOffset.Now,
                            Rules =
                            [
                                new SchedulingRule
                                {
                                    Id = DeterministicId($"rule:scene:{id}"),
                                    ProcessMatch = legacy.Argument!,
                                    CpuMask = mask.Mask,
                                    MaskId = mask.Id,
                                    Enforce = true,
                                    Enabled = true,
                                },
                            ],
                        });
                        addedPlans++;
                    }

                    actions.Add(new SceneAction { PlanId = schedulingId });
                }
            }

            if (!string.IsNullOrWhiteSpace(legacy.PowerSchemeId))
            {
                warnings.Add($"场景「{name}」的电源方案切换未导入：新版由用户显式切换方案（power.scheme.activate），场景不自动改系统方案。");
            }

            if (actions.Count == 0)
            {
                skipped.Add($"场景「{name}」：引用的调校与掩码都不可用，未导入。");
                continue;
            }

            sceneIds.Add(id);
            sceneList.Add(new Scene
            {
                Id = id,
                Name = name,
                Priority = legacy.Priority,
                Enabled = legacy.Enabled && (legacyScenarios?.Enabled ?? true),
                Triggers = [new SceneTrigger { Kind = triggerKind, Argument = argument }],
                Actions = actions,
                RestoreOnExit = true,
            });
            addedScenes++;
        }

        // ---------- 设置 ----------
        var settings = store.Current.Settings;
        var settingsChanged = false;
        if (legacySettings is not null)
        {
            var merged = settings with
            {
                AutoApplyTuning = legacySettings.AutoApplyTuning,
                SmartAntiBrick = legacySettings.SmartAntiBrick,
                SmartHibernateAware = legacySettings.SmartHibernateAware,
                WatchProcesses = legacySettings.WatchProcesses,
                Startup = LegacyEnums.Startup(legacySettings.Startup),
                CloseBehavior = LegacyEnums.CloseBehavior(legacySettings.CloseBehavior),
                ToastDurationSeconds = Math.Clamp(
                    legacySettings.ToastDurationSeconds,
                    UserSettingsRules.MinToastSeconds,
                    UserSettingsRules.MaxToastSeconds),
                ErrorBubble = legacySettings.ErrorBubble,
                NotifyOnTraySuccess = legacySettings.NotifyOnTraySuccess,
                ShowHintText = legacySettings.ShowHintText,
            };

            settingsChanged = merged != settings;
            settings = merged;
        }

        if (!dryRun)
        {
            await store.UpdateAsync(
                document => document with
                {
                    Plans = planList.ToArray(),
                    Scenes = sceneList.ToArray(),
                    Masks = maskList.ToArray(),
                    Settings = settings,
                },
                ct).ConfigureAwait(false);

            log.Info(
                $"旧版数据导入：方案 +{addedPlans}，场景 +{addedScenes}，掩码 +{addedMasks}"
                + (settingsChanged ? "，设置已更新" : string.Empty)
                + $"，源目录 {directory}。");
        }

        return new LegacyImportResultDto(
            dryRun,
            directory,
            addedPlans,
            addedScenes,
            addedMasks,
            settingsChanged,
            importedPlanNames,
            (legacyScenarios?.Rules ?? []).Count,
            skipped,
            warnings);
    }

    private static CpuTuningPlan? BuildTuningPlan(string id, string name, DateTimeOffset time, int[]? curveOptimizer, long fMaxMhz)
    {
        var cores = new List<CoreTuning>();
        var values = curveOptimizer ?? [];

        for (var index = 0; index < values.Length; index++)
        {
            var value = values[index];

            // 旧版用 int.MinValue 表示「该核不动」，与显式 auto 同义。
            if (value == int.MinValue)
            {
                cores.Add(new CoreTuning { CoreIndex = index, Auto = true });
                continue;
            }

            cores.Add(new CoreTuning { CoreIndex = index, Offset = value });
        }

        var fMax = fMaxMhz is > 0 and <= int.MaxValue ? (int)fMaxMhz : (int?)null;
        if (cores.Count == 0 && fMax is null)
        {
            return null;
        }

        return new CpuTuningPlan
        {
            Id = id,
            Name = name,
            CreatedAt = time,
            UpdatedAt = time,
            Cores = cores,
            FMaxLimitMhz = fMax,
        };
    }

    private static T? Read<T>(string path, JsonTypeInfo<T> typeInfo, List<string> warnings)
        where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), typeInfo);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            warnings.Add($"{Path.GetFileName(path)} 读取失败：{ex.Message}");
            return null;
        }
    }

    private static DateTimeOffset ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value
            : DateTimeOffset.Now;

    private static string FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(static candidate => !string.IsNullOrWhiteSpace(candidate))?.Trim()
        ?? "未命名";

    /// <summary>由内容派生的稳定 Id：重复导入落到同一条上，不会一次多一份。</summary>
    private static string DeterministicId(string seed) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..32];
}
