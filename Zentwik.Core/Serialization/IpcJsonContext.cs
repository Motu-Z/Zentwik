using System.Collections.Generic;
using System.Text.Json.Serialization;
using Zentwik.Core.Ipc;
using Zentwik.Core.Services;

namespace Zentwik.Core.Serialization
{
    /// <summary>管道协议的 JSON 源生成上下文。所有 IPC 序列化调用点必须显式传本上下文的 <c>Default.PipeRequest</c> / <c>Default.PipeResponse</c>，没有例外。</summary>
    [JsonSourceGenerationOptions(
        WriteIndented = false,
        GenerationMode = JsonSourceGenerationMode.Default)]
    [JsonSerializable(typeof(PipeRequest))]
    [JsonSerializable(typeof(PipeResponse))]
    [JsonSerializable(typeof(SmuStatusPayload))]
    [JsonSerializable(typeof(CapabilitySnapshotPayload))]
    [JsonSerializable(typeof(TuningSnapshotPayload))]
    [JsonSerializable(typeof(IntelTuningPayload))]
    [JsonSerializable(typeof(ApplyIntelTuningPayload))]
    [JsonSerializable(typeof(PowerLimitRequest))]
    [JsonSerializable(typeof(IntelTuningBlock))]
    [JsonSerializable(typeof(PowerLimitSnapshot))]
    [JsonSerializable(typeof(PowerLimitResult))]
    [JsonSerializable(typeof(PlanQueryPayload))]
    [JsonSerializable(typeof(SavePlanPayload))]
    [JsonSerializable(typeof(PlanRefPayload))]
    [JsonSerializable(typeof(RenamePlanPayload))]
    [JsonSerializable(typeof(PlanListPayload))]
    [JsonSerializable(typeof(ActivePlansPayload))]
    [JsonSerializable(typeof(SaveScheduleRulePayload))]
    [JsonSerializable(typeof(ScheduleRulePayload))]
    [JsonSerializable(typeof(List<ScheduleRulePayload>))]
    [JsonSerializable(typeof(ScenarioRulePayload))]
    [JsonSerializable(typeof(List<ScenarioRulePayload>))]
    [JsonSerializable(typeof(ProcessEntryPayload))]
    [JsonSerializable(typeof(List<ProcessEntryPayload>))]
    [JsonSerializable(typeof(MaskListPayload))]
    [JsonSerializable(typeof(MaskUsagePayload))]
    [JsonSerializable(typeof(SaveMaskPayload))]
    [JsonSerializable(typeof(CpuTopologyPayload))]
    [JsonSerializable(typeof(ScenarioStatePayload))]
    [JsonSerializable(typeof(ApplyPowerPolicyPayload))]
    [JsonSerializable(typeof(PowerPolicySnapshot))]
    [JsonSerializable(typeof(PowerSchemeListPayload))]
    [JsonSerializable(typeof(CreatePowerSchemePayload))]
    [JsonSerializable(typeof(RenamePowerSchemePayload))]
    [JsonSerializable(typeof(UiSettingsPayload))]
    [JsonSerializable(typeof(BootGuardStatusPayload))]
    public sealed partial class IpcJsonContext : JsonSerializerContext
    {
    }
}
